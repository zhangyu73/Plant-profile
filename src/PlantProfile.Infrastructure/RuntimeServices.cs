using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

public sealed class NullPlcDriver : IPlcDriver
{
    public string Protocol => "none";
    public Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<PlcReadResult> ReadAsync(Device device, IReadOnlyCollection<PointDefinition> points, CancellationToken cancellationToken) => Task.FromResult(new PlcReadResult(new Dictionary<string, object?>(), QualityCode.NotConnected, "No protocol driver is enabled."));
}

public sealed class DiagnosticHub
{
    private readonly ConcurrentDictionary<Guid, Channel<DiagnosticEvent>> _clients = new();
    public ChannelReader<DiagnosticEvent> Subscribe(out Guid id) { id = Guid.NewGuid(); var channel = Channel.CreateBounded<DiagnosticEvent>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest }); _clients[id] = channel; return channel.Reader; }
    public void Unsubscribe(Guid id) { if (_clients.TryRemove(id, out var channel)) channel.Writer.TryComplete(); }
    public void Publish(DiagnosticEvent item) { foreach (var channel in _clients.Values) channel.Writer.TryWrite(item); }
}

public sealed class CollectorCoordinator : ICollectorCoordinator, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, CollectorStatus> _statuses = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _loops = new();
    private readonly ConcurrentDictionary<string, IReadOnlyCollection<TelemetrySample>> _latest = new();
    private readonly ConcurrentDictionary<string, long> _sequences = new();
    private readonly IConfigurationStore _store;
    private readonly DiagnosticHub _diagnostics;
    private readonly IReadOnlyDictionary<string, IPlcDriver> _drivers;
    private readonly ILogger<CollectorCoordinator> _logger;
    private readonly IMqttOutboxRuntime _outbox;

    public CollectorCoordinator(IConfigurationStore store, DiagnosticHub diagnostics, IMqttOutboxRuntime outbox, IEnumerable<IPlcDriver> drivers, ILogger<CollectorCoordinator> logger)
    {
        _store = store; _diagnostics = diagnostics; _outbox = outbox; _logger = logger;
        _drivers = drivers.ToDictionary(x => x.Protocol, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<CollectorStatus> GetStatuses() => _statuses.Values.OrderBy(x => x.DeviceId).ToArray();
    public IReadOnlyCollection<TelemetrySample> GetLatest(string deviceId) => _latest.TryGetValue(deviceId, out var samples) ? samples : Array.Empty<TelemetrySample>();

    public async Task<CollectorStatus> StartAsync(string deviceId, CancellationToken cancellationToken)
    {
        var device = await _store.GetDeviceAsync(deviceId, cancellationToken) ?? throw new KeyNotFoundException("Device not found.");
        if (!_drivers.TryGetValue(device.Protocol, out var driver)) throw new InvalidOperationException($"Protocol '{device.Protocol}' is not supported. Available: {string.Join(", ", _drivers.Keys)}.");
        if (!await driver.CheckConnectionAsync(device, cancellationToken)) throw new InvalidOperationException($"Cannot connect to {device.Host}:{device.Port} using {device.Protocol}.");
        await StopInternalAsync(deviceId);
        var points = await _store.ListPointsAsync(deviceId, cancellationToken);
        var loopToken = new CancellationTokenSource();
        _loops[deviceId] = loopToken;
        var status = new CollectorStatus(device.Id, "running", DateTime.UtcNow, null, 0, null);
        _statuses[deviceId] = status;
        _diagnostics.Publish(new DiagnosticEvent("Information", "collector.started", $"Collector started for {device.Code} using {driver.Protocol}.", DateTime.UtcNow, device.Id));
        _ = Task.Run(() => CollectLoopAsync(device, points, driver, loopToken), CancellationToken.None);
        return status;
    }

    public async Task<CollectorStatus> StopAsync(string deviceId, CancellationToken cancellationToken)
    {
        await StopInternalAsync(deviceId);
        var status = new CollectorStatus(deviceId, "stopped", null, null, 0, null);
        _statuses[deviceId] = status;
        _diagnostics.Publish(new DiagnosticEvent("Information", "collector.stopped", "Collector stopped.", DateTime.UtcNow, deviceId));
        return status;
    }

    private async Task CollectLoopAsync(Device device, IReadOnlyList<PointDefinition> points, IPlcDriver driver, CancellationTokenSource source)
    {
        try
        {
            var interval = TimeSpan.FromMilliseconds(Math.Clamp(points.Where(x => x.Enabled).Select(x => x.ScanIntervalMs).DefaultIfEmpty(1000).Min(), 100, 60000));
            while (!source.IsCancellationRequested)
            {
                var result = await driver.ReadAsync(device, points, source.Token);
                var now = DateTime.UtcNow;
                if (result.Quality == QualityCode.Good)
                {
                    var samples = points.Where(x => x.Enabled).Select(point => new TelemetrySample(device.Id, device.Code, point.Code, point.Address, point.DataType, now, result.Values.TryGetValue(point.Code, out var value) ? value : null, QualityCode.Good, point.Unit, _sequences.AddOrUpdate(device.Id, 1, (_, current) => current + 1))).ToArray();
                    _latest[device.Id] = samples;
                    _outbox.Enqueue(samples);
                    _statuses[device.Id] = new CollectorStatus(device.Id, "running", _statuses[device.Id].StartedAtUtc, now, _statuses[device.Id].SamplesRead + samples.Length, null);
                    _diagnostics.Publish(new DiagnosticEvent("Debug", "collector.read", $"Read {samples.Length} points from {device.Code}.", now, device.Id));
                }
                else
                {
                    _statuses[device.Id] = new CollectorStatus(device.Id, "faulted", _statuses[device.Id].StartedAtUtc, _statuses[device.Id].LastSampleAtUtc, _statuses[device.Id].SamplesRead, result.Error);
                    _diagnostics.Publish(new DiagnosticEvent("Warning", "collector.read_failed", result.Error ?? "PLC read failed.", now, device.Id));
                }
                await Task.Delay(interval, source.Token);
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Collector loop failed for {DeviceId}", device.Id);
            _statuses[device.Id] = new CollectorStatus(device.Id, "faulted", _statuses[device.Id].StartedAtUtc, _statuses[device.Id].LastSampleAtUtc, _statuses[device.Id].SamplesRead, ex.Message);
        }
        finally { _loops.TryRemove(device.Id, out _); source.Dispose(); }
    }

    private Task StopInternalAsync(string deviceId)
    {
        if (_loops.TryRemove(deviceId, out var source)) source.Cancel();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pair in _loops) pair.Value.Cancel();
        await Task.CompletedTask;
    }
}


public sealed class MqttOutboxRuntime : IMqttOutboxRuntime
{
    private readonly ConcurrentDictionary<string, OutboxMessage> _messages = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _configLock = new();
    private MqttConfig _config = new("local-simulated", 1883, "edge-local-console", "sme/edge/local/telemetry", false, false, 1, false, 64, 5, true, null, false, Array.Empty<string>());
    private string? _password;
    private DateTime? _lastPublishedAtUtc;
    private string? _lastError;

    public MqttConfig GetConfig()
    {
        lock (_configLock) return _config with { PasswordConfigured = !string.IsNullOrEmpty(_password) };
    }

    public MqttConfig SaveConfig(MqttConfigUpdate config)
    {
        var allowedHosts = NormalizeAllowedHosts(config.AllowedBrokerHosts);
        lock (_configLock)
        {
            if (config.ClearPassword) _password = null;
            else if (!string.IsNullOrEmpty(config.Password)) _password = config.Password;

            _config = new MqttConfig(
                string.IsNullOrWhiteSpace(config.BrokerHost) ? "local-simulated" : config.BrokerHost.Trim(),
                config.Port <= 0 ? 1883 : config.Port,
                string.IsNullOrWhiteSpace(config.ClientId) ? "edge-local-console" : config.ClientId.Trim(),
                string.IsNullOrWhiteSpace(config.TopicPrefix) ? "sme/edge/local/telemetry" : config.TopicPrefix.Trim(),
                config.Enabled,
                config.Tls,
                Math.Clamp(config.Qos, 0, 2),
                config.Retain,
                Math.Clamp(config.BatchSize, 1, 1000),
                Math.Clamp(config.FlushIntervalSeconds, 1, 3600),
                config.OutboxEnabled,
                string.IsNullOrWhiteSpace(config.Username) ? null : config.Username.Trim(),
                !string.IsNullOrEmpty(_password),
                allowedHosts);
            _lastError = null;
            return _config;
        }
    }

    public MqttStatus GetStatus()
    {
        var config = GetConfig();
        var state = config.Enabled ? "configured" : "disabled";
        if (config.Enabled && string.Equals(config.BrokerHost, "local-simulated", StringComparison.OrdinalIgnoreCase)) state = "local-simulated";
        return new MqttStatus(state, $"{config.BrokerHost}:{config.Port}", GetSummary().Pending, _lastError, config.Enabled, config.Tls, config.Qos, _lastPublishedAtUtc);
    }

    public async Task<MqttConnectionTestResult> TestConnectionAsync(MqttConfigUpdate request, CancellationToken cancellationToken)
    {
        var config = ToConfig(request, !string.IsNullOrEmpty(request.Password));
        var watch = Stopwatch.StartNew();
        if (string.Equals(config.BrokerHost, "local-simulated", StringComparison.OrdinalIgnoreCase))
        {
            watch.Stop();
            return new MqttConnectionTestResult(true, watch.ElapsedMilliseconds, "local-simulated", "本地模拟模式：不连接外部 Broker，仅验证 Outbox 链路。");
        }

        if (!IsBrokerAllowed(config))
        {
            watch.Stop();
            return new MqttConnectionTestResult(false, watch.ElapsedMilliseconds, "mqtt-blocked", "外部 Broker 未在 allowedBrokerHosts 白名单中，已阻断连接测试。");
        }

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(config.BrokerHost, config.Port, cancellationToken);
            watch.Stop();
            return new MqttConnectionTestResult(client.Connected, watch.ElapsedMilliseconds, client.Connected ? "tcp-connected" : "tcp-failed", client.Connected ? null : "TCP connection failed.");
        }
        catch (Exception ex)
        {
            watch.Stop();
            return new MqttConnectionTestResult(false, watch.ElapsedMilliseconds, "tcp-failed", ex.Message);
        }
    }

    public void Enqueue(IReadOnlyCollection<TelemetrySample> samples)
    {
        if (!GetConfig().OutboxEnabled) return;
        foreach (var sample in samples)
        {
            var key = $"{sample.DeviceCode}/{sample.PointCode}/{sample.EventTimeUtc:O}/{sample.Sequence}";
            var message = new OutboxMessage(Guid.NewGuid().ToString("N"), key, sample.DeviceCode, sample.PointCode, sample.EventTimeUtc, sample.Value, sample.Quality, "pending", 0, DateTime.UtcNow);
            _messages.TryAdd(key, message);
        }
    }

    public IReadOnlyList<OutboxMessage> ListMessages(string? state = null)
    {
        var query = _messages.Values.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(state)) query = query.Where(x => string.Equals(x.State, state, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(x => x.CreatedAtUtc).Take(500).ToArray();
    }

    public OutboxSummary GetSummary()
    {
        var values = _messages.Values;
        return new OutboxSummary(
            values.LongCount(x => x.State == "pending"),
            values.LongCount(x => x.State == "retry"),
            values.LongCount(x => x.State == "dead"),
            values.LongCount(x => x.State == "published"),
            values.LongCount());
    }

    public OutboxFlushResult Flush(int? maxBatch = null)
    {
        var config = GetConfig();
        var batchSize = Math.Clamp(maxBatch ?? config.BatchSize, 1, 1000);
        var candidates = _messages.Values.Where(x => x.State is "pending" or "retry").OrderBy(x => x.CreatedAtUtc).Take(batchSize).ToArray();
        if (candidates.Length == 0) return new OutboxFlushResult(0, 0, 0, GetStatus().State);

        if (!config.Enabled)
        {
            _lastError = "MQTT 未启用，Outbox 已保留待发消息。";
            return new OutboxFlushResult(candidates.Length, 0, candidates.Length, "disabled", _lastError);
        }

        if (string.Equals(config.BrokerHost, "local-simulated", StringComparison.OrdinalIgnoreCase))
        {
            var simulated = MarkPublished(candidates);
            return new OutboxFlushResult(candidates.Length, simulated, 0, "local-simulated");
        }

        if (!IsBrokerAllowed(config))
        {
            _lastError = "真实 MQTT 发布当前仅允许本机 Broker 联调；外部 Broker 需要明确配置认证与证书策略后启用。";
            return new OutboxFlushResult(candidates.Length, 0, candidates.Length, "mqtt-blocked", _lastError);
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var password = GetPassword();
            var published = PublishBatchAsync(config, password, candidates, cts.Token).GetAwaiter().GetResult();
            _lastPublishedAtUtc = DateTime.UtcNow;
            _lastError = null;
            return new OutboxFlushResult(candidates.Length, published, candidates.Length - published, published == candidates.Length ? "mqtt-published" : "mqtt-partial");
        }
        catch (Exception ex)
        {
            var failed = MarkFailed(candidates, ex.Message);
            _lastError = ex.Message;
            return new OutboxFlushResult(candidates.Length, 0, failed, "mqtt-failed", ex.Message);
        }
    }

    private int MarkPublished(IReadOnlyCollection<OutboxMessage> items)
    {
        var published = 0;
        foreach (var item in items)
        {
            _messages[item.IdempotencyKey] = item with { State = "published", UpdatedAtUtc = DateTime.UtcNow, Error = null };
            published++;
        }
        _lastPublishedAtUtc = DateTime.UtcNow;
        _lastError = null;
        return published;
    }

    private int MarkFailed(IReadOnlyCollection<OutboxMessage> items, string error)
    {
        var failed = 0;
        foreach (var item in items)
        {
            var retry = item.RetryCount + 1;
            _messages[item.IdempotencyKey] = item with
            {
                State = retry >= 3 ? "dead" : "retry",
                RetryCount = retry,
                UpdatedAtUtc = DateTime.UtcNow,
                Error = error
            };
            failed++;
        }
        return failed;
    }

    private string? GetPassword()
    {
        lock (_configLock) return _password;
    }

    private static bool IsBrokerAllowed(MqttConfig config)
    {
        if (IsLocalBroker(config.BrokerHost)) return true;
        return (config.AllowedBrokerHosts ?? Array.Empty<string>()).Any(x => string.Equals(x, config.BrokerHost, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLocalBroker(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static IReadOnlyList<string> NormalizeAllowedHosts(IReadOnlyList<string>? hosts) =>
        (hosts ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static MqttConfig ToConfig(MqttConfigUpdate config, bool passwordConfigured) => new(
        string.IsNullOrWhiteSpace(config.BrokerHost) ? "local-simulated" : config.BrokerHost.Trim(),
        config.Port <= 0 ? 1883 : config.Port,
        string.IsNullOrWhiteSpace(config.ClientId) ? "edge-local-console" : config.ClientId.Trim(),
        string.IsNullOrWhiteSpace(config.TopicPrefix) ? "sme/edge/local/telemetry" : config.TopicPrefix.Trim(),
        config.Enabled,
        config.Tls,
        Math.Clamp(config.Qos, 0, 2),
        config.Retain,
        Math.Clamp(config.BatchSize, 1, 1000),
        Math.Clamp(config.FlushIntervalSeconds, 1, 3600),
        config.OutboxEnabled,
        string.IsNullOrWhiteSpace(config.Username) ? null : config.Username.Trim(),
        passwordConfigured,
        NormalizeAllowedHosts(config.AllowedBrokerHosts));

    private async Task<int> PublishBatchAsync(MqttConfig config, string? password, IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(config.BrokerHost, config.Port, cancellationToken);
        await using var stream = await OpenMqttStreamAsync(config, tcp, cancellationToken);

        await WriteConnectAsync(stream, config, password, cancellationToken);
        await ReadConnAckAsync(stream, cancellationToken);

        var packetId = 1;
        var published = 0;
        foreach (var message in messages)
        {
            var topic = BuildTopic(config, message);
            var payload = BuildPayload(message);
            var qos = Math.Clamp(config.Qos, 0, 1);
            var currentPacketId = qos == 0 ? 0 : packetId++;
            await WritePublishAsync(stream, topic, payload, qos, config.Retain, currentPacketId, cancellationToken);
            if (qos == 1) await ReadPubAckAsync(stream, currentPacketId, cancellationToken);
            _messages[message.IdempotencyKey] = message with { State = "published", UpdatedAtUtc = DateTime.UtcNow, Error = null };
            published++;
        }

        await stream.WriteAsync(new byte[] { 0xE0, 0x00 }, cancellationToken);
        return published;
    }

    private static async Task<Stream> OpenMqttStreamAsync(MqttConfig config, TcpClient tcp, CancellationToken cancellationToken)
    {
        var network = tcp.GetStream();
        if (!config.Tls) return network;
        var ssl = new SslStream(network, false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = config.BrokerHost,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, cancellationToken);
        return ssl;
    }

    private static async Task WriteConnectAsync(Stream stream, MqttConfig config, string? password, CancellationToken cancellationToken)
    {
        var username = config.Username;
        var hasUsername = !string.IsNullOrWhiteSpace(username);
        var hasPassword = hasUsername && !string.IsNullOrEmpty(password);
        if (!hasUsername && !string.IsNullOrEmpty(password)) throw new InvalidOperationException("MQTT username is required when password is configured.");

        using var body = new MemoryStream();
        WriteUtf8(body, "MQTT");
        body.WriteByte(0x04);
        var flags = 0x02;
        if (hasUsername) flags |= 0x80;
        if (hasPassword) flags |= 0x40;
        body.WriteByte((byte)flags);
        body.WriteByte(0x00);
        body.WriteByte(0x3C);
        WriteUtf8(body, string.IsNullOrWhiteSpace(config.ClientId) ? "edge-local-console" : config.ClientId);
        if (hasUsername) WriteUtf8(body, username!);
        if (hasPassword) WriteUtf8(body, password!);
        await WritePacketAsync(stream, 0x10, body.ToArray(), cancellationToken);
    }

    private static async Task ReadConnAckAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = await ReadFixedHeaderAsync(stream, cancellationToken);
        if (header.PacketType != 0x20 || header.RemainingLength != 2) throw new InvalidOperationException("Invalid MQTT CONNACK packet.");
        var payload = await ReadExactlyAsync(stream, 2, cancellationToken);
        if (payload[1] != 0) throw new InvalidOperationException($"MQTT broker refused connection. ReturnCode={payload[1]}.");
    }

    private static async Task WritePublishAsync(Stream stream, string topic, byte[] payload, int qos, bool retain, int packetId, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        WriteUtf8(body, topic);
        if (qos == 1)
        {
            body.WriteByte((byte)(packetId >> 8));
            body.WriteByte((byte)(packetId & 0xFF));
        }
        body.Write(payload, 0, payload.Length);
        var fixedHeader = (byte)(0x30 | (qos << 1) | (retain ? 0x01 : 0x00));
        await WritePacketAsync(stream, fixedHeader, body.ToArray(), cancellationToken);
    }

    private static async Task ReadPubAckAsync(Stream stream, int expectedPacketId, CancellationToken cancellationToken)
    {
        var header = await ReadFixedHeaderAsync(stream, cancellationToken);
        if (header.PacketType != 0x40 || header.RemainingLength != 2) throw new InvalidOperationException("Invalid MQTT PUBACK packet.");
        var payload = await ReadExactlyAsync(stream, 2, cancellationToken);
        var packetId = (payload[0] << 8) | payload[1];
        if (packetId != expectedPacketId) throw new InvalidOperationException($"MQTT PUBACK packet id mismatch. Expected={expectedPacketId}, Actual={packetId}.");
    }

    private static async Task WritePacketAsync(Stream stream, byte fixedHeader, byte[] body, CancellationToken cancellationToken)
    {
        using var packet = new MemoryStream();
        packet.WriteByte(fixedHeader);
        WriteRemainingLength(packet, body.Length);
        packet.Write(body, 0, body.Length);
        await stream.WriteAsync(packet.ToArray(), cancellationToken);
    }

    private static async Task<(byte PacketType, int RemainingLength)> ReadFixedHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var first = await ReadExactlyAsync(stream, 1, cancellationToken);
        var multiplier = 1;
        var value = 0;
        byte encoded;
        do
        {
            encoded = (await ReadExactlyAsync(stream, 1, cancellationToken))[0];
            value += (encoded & 127) * multiplier;
            multiplier *= 128;
            if (multiplier > 128 * 128 * 128) throw new InvalidOperationException("Malformed MQTT remaining length.");
        } while ((encoded & 128) != 0);
        return ((byte)(first[0] & 0xF0), value);
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), cancellationToken);
            if (read == 0) throw new IOException("MQTT stream closed unexpectedly.");
            offset += read;
        }
        return buffer;
    }

    private static void WriteUtf8(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.WriteByte((byte)(bytes.Length >> 8));
        stream.WriteByte((byte)(bytes.Length & 0xFF));
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteRemainingLength(Stream stream, int value)
    {
        do
        {
            var encoded = value % 128;
            value /= 128;
            if (value > 0) encoded |= 128;
            stream.WriteByte((byte)encoded);
        } while (value > 0);
    }

    private static string BuildTopic(MqttConfig config, OutboxMessage message)
    {
        var prefix = (config.TopicPrefix ?? "sme/edge/local/telemetry").Trim().TrimEnd('/');
        return $"{prefix}/{message.DeviceCode}";
    }

    private static byte[] BuildPayload(OutboxMessage message)
    {
        var payload = new
        {
            idempotencyKey = message.IdempotencyKey,
            deviceCode = message.DeviceCode,
            pointCode = message.PointCode,
            eventTimeUtc = message.EventTimeUtc,
            value = message.Value,
            quality = message.Quality.ToString(),
            sequence = message.IdempotencyKey.Split('/').LastOrDefault()
        };
        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }
}
public sealed class CollectorWorker : BackgroundService
{
    private readonly DiagnosticHub _diagnostics; private readonly ILogger<CollectorWorker> _logger;
    public CollectorWorker(DiagnosticHub diagnostics, ILogger<CollectorWorker> logger) { _diagnostics = diagnostics; _logger = logger; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _diagnostics.Publish(new DiagnosticEvent("Information", "agent.started", "Edge Collector Agent started.", DateTime.UtcNow));
        while (!stoppingToken.IsCancellationRequested) { _logger.LogInformation("Agent heartbeat {TimestampUtc}", DateTime.UtcNow); _diagnostics.Publish(new DiagnosticEvent("Debug", "agent.heartbeat", "Agent heartbeat.", DateTime.UtcNow)); await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
    }
}