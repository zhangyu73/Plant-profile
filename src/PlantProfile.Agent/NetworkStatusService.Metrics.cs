using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlantProfile.Agent;

public sealed partial class NetworkStatusService
{
    private static readonly string[] PingPaths = { "/sbin/ping", "/usr/bin/ping", "ping" };
    private static readonly string[] SystemProfilerPaths = { "/usr/sbin/system_profiler", "/usr/bin/system_profiler", "system_profiler" };

    private const string MetricsInternetTarget = "223.5.5.5";
    private const int MetricsPingCount = 3;
    private const int MetricsPingProcessTimeoutMs = 1300;
    private const int MetricsPingWaitTimeoutMs = 1550;
    private const int MetricsPingCacheSeconds = 3;
    private const int MetricsWifiCacheSeconds = 25;
    private const int MetricsRouterCacheSeconds = 8;

    private sealed class MetricsCounterSnapshot
    {
        public long RxBytes { get; init; }
        public long TxBytes { get; init; }
        public DateTime AtUtc { get; init; }
    }

    private sealed record MetricsInterface(
        string Name, string Description, string Type, string Status, string Mac,
        string[] Ipv4, string[] Ipv6, int PrefixLength, string SubnetMask, int Mtu,
        long RxBytes, long TxBytes, long RxPackets, long TxPackets,
        long RxErrors, long TxErrors, long RxDrops, long TxDrops,
        double RxBytesPerSec, double TxBytesPerSec, double? LinkSpeedMbps,
        double? UtilizationPercent, long? SampleIntervalMs);

    private sealed record MetricsPingProbe(
        string Target, bool Reachable, double? MinMs, double? AvgMs, double? MaxMs,
        double? JitterMs, double LossPercent, int Samples, int Transmitted, int Received, string Error);

    private sealed record MetricsPingBundle(MetricsPingProbe Gateway, MetricsPingProbe Internet, List<string> Warnings);

    private sealed record MetricsPingCache(DateTime AtUtc, MetricsPingBundle Bundle);

    private sealed record MetricsWifiInfo(
        string InterfaceName, string Ssid, double? RssiDbm, double? NoiseDbm, double? SnrDb,
        string Channel, int? ChannelWidthMhz, string Band, string PhyMode, double? TxRateMbps,
        string Source, DateTime CollectedAtUtc);

    private sealed record MetricsWifiResult(MetricsWifiInfo? Info, string Reason, DateTime AtUtc);

    private sealed record MetricsRouterCache(DateTime AtUtc, RouterFetchResult Result);

    private readonly object _metricsGate = new();
    private readonly Dictionary<string, MetricsCounterSnapshot> _metricsCounterSnapshots = new(StringComparer.Ordinal);
    private readonly object _metricsPingGate = new();
    private MetricsPingCache? _metricsPingCache;
    private Task<MetricsPingBundle>? _metricsPingTask;
    private readonly object _metricsWifiGate = new();
    private MetricsWifiResult? _metricsWifiCache;
    private DateTime _metricsWifiAttemptedAtUtc = DateTime.MinValue;
    private Task? _metricsWifiTask;
    private readonly object _metricsRouterGate = new();
    private MetricsRouterCache? _metricsRouterCache;
    private Task? _metricsRouterTask;

    public async Task<object> CollectMetricsAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var warnings = new List<string>();
        try
        {
            return await CollectMetricsCoreAsync(warnings, stopwatch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Insert(0, "指标采集异常：" + ex.GetType().Name + ": " + ex.Message);
            return BuildMetricsFallback(warnings, stopwatch);
        }
    }

    private async Task<object> CollectMetricsCoreAsync(List<string> warnings, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        // Wi-Fi 信息（system_profiler 较慢）和路由器状态（网络请求较慢）独立后台缓存，绝不阻塞接口。
        EnsureMetricsWifiRefresh();
        EnsureMetricsRouterRefresh();

        var isUnix = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string gatewayIp;
        string gatewayIface;
        if (isUnix)
        {
            (gatewayIp, gatewayIface) = ProbeGateway(warnings);
        }
        else
        {
            gatewayIp = "";
            gatewayIface = "";
            warnings.Add("当前平台非 Unix，无法解析默认网关，网关探测跳过。");
        }
        if (string.IsNullOrWhiteSpace(gatewayIp)) warnings.Add("未能解析默认网关。");

        // 先触发延迟探测（并行），再采集接口与连接，充分利用同一时间窗口。
        var pingTask = GetMetricsPingBundleAsync(gatewayIp);
        var interfaces = ProbeMetricsInterfaces(now, warnings);
        var connections = ProbeMetricsConnections(warnings);

        MetricsPingBundle? pingBundle = null;
        try
        {
            pingBundle = await pingTask.WaitAsync(TimeSpan.FromMilliseconds(MetricsPingWaitTimeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            warnings.Add("延迟探测超过 " + MetricsPingWaitTimeoutMs + "ms 未返回，本轮延迟与丢包为空。");
        }
        catch (OperationCanceledException)
        {
            warnings.Add("延迟探测已取消。");
        }
        catch (Exception ex)
        {
            warnings.Add("延迟探测异常：" + ex.GetType().Name + ": " + ex.Message);
        }
        if (pingBundle is not null)
        {
            foreach (var warning in pingBundle.Warnings)
            {
                if (!warnings.Contains(warning, StringComparer.Ordinal)) warnings.Add(warning);
            }
        }

        var gatewayProbe = pingBundle?.Gateway ?? EmptyMetricsPing(gatewayIp, "延迟探测未返回");
        var internetProbe = pingBundle?.Internet ?? EmptyMetricsPing(MetricsInternetTarget, "延迟探测未返回");

        var active = !string.IsNullOrWhiteSpace(gatewayIface)
            ? interfaces.FirstOrDefault(i => string.Equals(i.Name, gatewayIface, StringComparison.OrdinalIgnoreCase))
            : null;
        active ??= interfaces.FirstOrDefault(i => i.Status == "up" && i.Ipv4.Length > 0) ?? interfaces.FirstOrDefault(i => i.Ipv4.Length > 0);

        object? activeInterfaceDto = null;
        if (active is not null)
        {
            activeInterfaceDto = new
            {
                name = active.Name,
                description = active.Description,
                type = active.Type,
                status = active.Status,
                ipv4 = active.Ipv4.FirstOrDefault() ?? "",
                ipv4Addresses = active.Ipv4,
                ipv6Addresses = active.Ipv6,
                prefixLength = active.PrefixLength,
                subnetMask = active.SubnetMask,
                mac = active.Mac,
                mtu = active.Mtu,
                linkSpeedMbps = active.LinkSpeedMbps,
                rxBytesPerSec = Math.Round(active.RxBytesPerSec, 1),
                txBytesPerSec = Math.Round(active.TxBytesPerSec, 1),
                rxBytes = active.RxBytes,
                txBytes = active.TxBytes,
                rxPackets = active.RxPackets,
                txPackets = active.TxPackets,
                rxErrors = active.RxErrors,
                txErrors = active.TxErrors,
                rxDrops = active.RxDrops,
                txDrops = active.TxDrops,
                utilizationPercent = active.UtilizationPercent,
                sampleIntervalMs = active.SampleIntervalMs
            };
        }

        var interfaceDtos = interfaces.Select(i => new
        {
            name = i.Name,
            description = i.Description,
            type = i.Type,
            status = i.Status,
            isActive = active is not null && string.Equals(i.Name, active.Name, StringComparison.OrdinalIgnoreCase),
            ipv4 = i.Ipv4.FirstOrDefault() ?? "",
            ipv4Addresses = i.Ipv4,
            ipv6Addresses = i.Ipv6,
            prefixLength = i.PrefixLength,
            subnetMask = i.SubnetMask,
            mac = i.Mac,
            mtu = i.Mtu,
            linkSpeedMbps = i.LinkSpeedMbps,
            rxBytesPerSec = Math.Round(i.RxBytesPerSec, 1),
            txBytesPerSec = Math.Round(i.TxBytesPerSec, 1),
            rxBytes = i.RxBytes,
            txBytes = i.TxBytes,
            rxPackets = i.RxPackets,
            txPackets = i.TxPackets,
            rxErrors = i.RxErrors,
            txErrors = i.TxErrors,
            rxDrops = i.RxDrops,
            txDrops = i.TxDrops,
            utilizationPercent = i.UtilizationPercent,
            sampleIntervalMs = i.SampleIntervalMs
        }).ToList();

        var traffic = new
        {
            rxBytesPerSec = Math.Round(active?.RxBytesPerSec ?? 0d, 1),
            txBytesPerSec = Math.Round(active?.TxBytesPerSec ?? 0d, 1),
            rxBitsPerSec = Math.Round((active?.RxBytesPerSec ?? 0d) * 8d, 0),
            txBitsPerSec = Math.Round((active?.TxBytesPerSec ?? 0d) * 8d, 0),
            rxBytes = active?.RxBytes ?? 0L,
            txBytes = active?.TxBytes ?? 0L,
            rxPackets = active?.RxPackets ?? 0L,
            txPackets = active?.TxPackets ?? 0L,
            rxErrors = active?.RxErrors ?? 0L,
            txErrors = active?.TxErrors ?? 0L,
            rxDrops = active?.RxDrops ?? 0L,
            txDrops = active?.TxDrops ?? 0L,
            utilizationPercent = active?.UtilizationPercent,
            linkSpeedMbps = active?.LinkSpeedMbps,
            sampleIntervalMs = active?.SampleIntervalMs
        };

        // Wi-Fi 缓存结果（不等待后台采集）。
        MetricsWifiResult? wifiResult;
        lock (_metricsWifiGate)
        {
            wifiResult = _metricsWifiCache;
        }
        object? wifiDto = null;
        string wifiReason;
        if (wifiResult?.Info is not null)
        {
            var info = wifiResult.Info;
            wifiDto = new
            {
                interfaceName = info.InterfaceName,
                ssid = info.Ssid,
                rssiDbm = info.RssiDbm,
                noiseDbm = info.NoiseDbm,
                snrDb = info.SnrDb,
                channel = info.Channel,
                channelWidthMhz = info.ChannelWidthMhz,
                band = info.Band,
                phyMode = info.PhyMode,
                txRateMbps = info.TxRateMbps,
                source = info.Source,
                collectedAtUtc = info.CollectedAtUtc.ToString("o", CultureInfo.InvariantCulture)
            };
            wifiReason = "";
        }
        else if (wifiResult is not null)
        {
            wifiReason = wifiResult.Reason;
        }
        else
        {
            wifiReason = "Wi‑Fi 信息正在后台采集（system_profiler 首次约需 2 秒，请稍后刷新）。";
        }

        // 路由器缓存结果（不等待后台采集）。
        MetricsRouterCache? routerCache;
        lock (_metricsRouterGate)
        {
            routerCache = _metricsRouterCache;
        }
        object routerDto;
        if (routerCache is not null)
        {
            var result = routerCache.Result;
            var snapshot = result.Connected ? result.Snapshot : null;
            var connected = result.Connected && snapshot is not null;
            routerDto = new
            {
                configured = result.Configured,
                connected,
                pending = false,
                model = snapshot?.Model ?? "",
                friendlyName = snapshot?.FriendlyName ?? "",
                wanConnectionType = snapshot?.WanConnectionType ?? "",
                wanAccessType = snapshot?.WanAccessType ?? "",
                onlineCount = snapshot?.OnlineDevices.Count ?? 0,
                offlineCount = snapshot?.OfflineCount ?? 0,
                totalCount = snapshot?.TotalCount ?? 0,
                collectedAtUtc = snapshot is not null ? snapshot.FetchedAtUtc.ToString("o", CultureInfo.InvariantCulture) : "",
                warning = result.Warning ?? ""
            };
            if (result.Configured && !connected)
            {
                var routerWarning = "华为路由器只读采集暂不可用：" + (string.IsNullOrWhiteSpace(result.Warning) ? "未知原因" : result.Warning);
                if (!warnings.Contains(routerWarning, StringComparer.Ordinal)) warnings.Add(routerWarning);
            }
        }
        else
        {
            routerDto = new
            {
                configured = _router.Configured,
                connected = false,
                pending = true,
                model = "",
                friendlyName = "",
                wanConnectionType = "",
                wanAccessType = "",
                onlineCount = 0,
                offlineCount = 0,
                totalCount = 0,
                collectedAtUtc = "",
                warning = ""
            };
        }

        stopwatch.Stop();

        return new
        {
            collectedAtUtc = now.ToString("o", CultureInfo.InvariantCulture),
            durationMs = stopwatch.ElapsedMilliseconds,
            activeInterface = activeInterfaceDto,
            interfaces = interfaceDtos,
            traffic,
            gateway = ToMetricsPingDto(gatewayProbe),
            internet = ToMetricsPingDto(internetProbe),
            connections,
            wifi = wifiDto,
            wifiReason,
            router = routerDto,
            warnings = warnings.Distinct().ToList()
        };
    }

    private object BuildMetricsFallback(List<string> warnings, Stopwatch stopwatch)
    {
        stopwatch.Stop();
        var gatewayIp = "";
        try { (gatewayIp, _) = ProbeGateway(new List<string>()); } catch { }
        return new
        {
            collectedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            durationMs = stopwatch.ElapsedMilliseconds,
            activeInterface = (object?)null,
            interfaces = Array.Empty<object>(),
            traffic = new
            {
                rxBytesPerSec = 0d,
                txBytesPerSec = 0d,
                rxBitsPerSec = 0d,
                txBitsPerSec = 0d,
                rxBytes = 0L,
                txBytes = 0L,
                rxPackets = 0L,
                txPackets = 0L,
                rxErrors = 0L,
                txErrors = 0L,
                rxDrops = 0L,
                txDrops = 0L,
                utilizationPercent = (double?)null,
                linkSpeedMbps = (double?)null,
                sampleIntervalMs = (long?)null
            },
            gateway = ToMetricsPingDto(EmptyMetricsPing(gatewayIp, "采集异常")),
            internet = ToMetricsPingDto(EmptyMetricsPing(MetricsInternetTarget, "采集异常")),
            connections = new
            {
                established = 0,
                listen = 0,
                timeWait = 0,
                other = 0,
                total = 0,
                active = 0,
                topProcesses = Array.Empty<object>()
            },
            wifi = (object?)null,
            wifiReason = "指标采集异常，Wi‑Fi 信息不可用。",
            router = new
            {
                configured = _router.Configured,
                connected = false,
                pending = false,
                model = "",
                friendlyName = "",
                wanConnectionType = "",
                wanAccessType = "",
                onlineCount = 0,
                offlineCount = 0,
                totalCount = 0,
                collectedAtUtc = "",
                warning = ""
            },
            warnings = warnings.Distinct().ToList()
        };
    }

    private static object ToMetricsPingDto(MetricsPingProbe probe) => new
    {
        target = probe.Target,
        reachable = probe.Reachable,
        minMs = probe.MinMs,
        avgMs = probe.AvgMs,
        maxMs = probe.MaxMs,
        jitterMs = probe.JitterMs,
        lossPercent = probe.LossPercent,
        samples = probe.Samples,
        transmitted = probe.Transmitted,
        received = probe.Received,
        error = probe.Error
    };

    private static MetricsPingProbe EmptyMetricsPing(string target, string error) =>
        new(target ?? "", false, null, null, null, null, 100d, 0, 0, 0, error);

    private List<MetricsInterface> ProbeMetricsInterfaces(DateTime now, List<string> warnings)
    {
        var result = new List<MetricsInterface>();
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex)
        {
            warnings.Add("枚举网络接口失败：" + ex.Message);
            return result;
        }

        lock (_metricsGate)
        {
            var nextSnapshots = new Dictionary<string, MetricsCounterSnapshot>(StringComparer.Ordinal);
            foreach (var ni in nics)
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var props = ni.GetIPProperties();
                    var ipv4 = new List<string>();
                    var ipv6 = new List<string>();
                    var prefixLength = 0;
                    var subnetMask = "";
                    foreach (var unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            ipv4.Add(unicast.Address.ToString());
                            if (prefixLength == 0)
                            {
                                prefixLength = unicast.PrefixLength;
                                subnetMask = PrefixToMask(unicast.PrefixLength);
                            }
                        }
                        else if (unicast.Address.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            ipv6.Add(unicast.Address.ToString());
                        }
                    }

                    var mtu = 0;
                    try { mtu = props.GetIPv4Properties()?.Mtu ?? 0; } catch { }

                    long rxBytes = 0, txBytes = 0, rxPackets = 0, txPackets = 0, rxErrors = 0, txErrors = 0, rxDrops = 0, txDrops = 0;
                    try
                    {
                        var stats = ni.GetIPv4Statistics();
                        rxBytes = stats.BytesReceived;
                        txBytes = stats.BytesSent;
                        rxPackets = stats.UnicastPacketsReceived + stats.NonUnicastPacketsReceived;
                        txPackets = stats.UnicastPacketsSent + stats.NonUnicastPacketsSent;
                        rxErrors = stats.IncomingPacketsWithErrors;
                        txErrors = stats.OutgoingPacketsWithErrors;
                        try { rxDrops = stats.IncomingPacketsDiscarded; } catch { }
                        try { txDrops = stats.OutgoingPacketsDiscarded; } catch { }
                    }
                    catch { }

                    var key = ni.Name + "|" + ni.Id;
                    double rxBytesPerSec = 0d;
                    double txBytesPerSec = 0d;
                    long? sampleIntervalMs = null;
                    if (_metricsCounterSnapshots.TryGetValue(key, out var prev))
                    {
                        var seconds = (now - prev.AtUtc).TotalSeconds;
                        sampleIntervalMs = (long)Math.Max(0, Math.Round(seconds * 1000d));
                        if (seconds >= 0.2)
                        {
                            if (rxBytes >= prev.RxBytes) rxBytesPerSec = (rxBytes - prev.RxBytes) / seconds;
                            if (txBytes >= prev.TxBytes) txBytesPerSec = (txBytes - prev.TxBytes) / seconds;
                        }
                    }
                    nextSnapshots[key] = new MetricsCounterSnapshot { RxBytes = rxBytes, TxBytes = txBytes, AtUtc = now };

                    var speedMbps = ni.Speed > 0 ? Math.Round(ni.Speed / 1_000_000d, 1) : 0d;
                    double? linkSpeedMbps = speedMbps > 0 ? speedMbps : null;
                    double? utilizationPercent = null;
                    if (linkSpeedMbps.HasValue && linkSpeedMbps.Value > 0)
                    {
                        var bitsPerSec = Math.Max(rxBytesPerSec, txBytesPerSec) * 8d;
                        utilizationPercent = Math.Round(bitsPerSec / (linkSpeedMbps.Value * 1_000_000d) * 100d, 3);
                    }

                    result.Add(new MetricsInterface(
                        ni.Name,
                        ni.Description ?? "",
                        MetricsInterfaceType(ni.NetworkInterfaceType),
                        ni.OperationalStatus == OperationalStatus.Up ? "up" : "down",
                        FormatMac(ni.GetPhysicalAddress()),
                        ipv4.ToArray(), ipv6.ToArray(), prefixLength, subnetMask, mtu,
                        rxBytes, txBytes, rxPackets, txPackets, rxErrors, txErrors, rxDrops, txDrops,
                        Math.Max(0d, rxBytesPerSec), Math.Max(0d, txBytesPerSec),
                        linkSpeedMbps, utilizationPercent, sampleIntervalMs));
                }
                catch (Exception ex)
                {
                    warnings.Add("接口 " + ni.Name + " 指标采集失败：" + ex.Message);
                }
            }

            _metricsCounterSnapshots.Clear();
            foreach (var pair in nextSnapshots) _metricsCounterSnapshots[pair.Key] = pair.Value;
        }

        return result;
    }

    private static string MetricsInterfaceType(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Wireless80211 => "WiFi",
        NetworkInterfaceType.Ethernet => "Ethernet",
        NetworkInterfaceType.GigabitEthernet => "Ethernet",
        NetworkInterfaceType.FastEthernetT => "Ethernet",
        NetworkInterfaceType.FastEthernetFx => "Ethernet",
        NetworkInterfaceType.Tunnel => "Tunnel",
        NetworkInterfaceType.Loopback => "Loopback",
        _ => "Other"
    };

    private object ProbeMetricsConnections(List<string> warnings)
    {
        var records = new List<TcpRecord>();
        var isUnix = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        if (isUnix)
        {
            var lsof = RunProcess("lsof", LsofPaths, new[] { "-nP", "-iTCP", "-FpcPnT" }, 3000, warnings);
            records = ParseLsof(lsof.StdOut);
            if (records.Count == 0 && (lsof.TimedOut || lsof.Error is not null || lsof.ExitCode != 0))
            {
                warnings.Add("lsof 未返回可用 TCP 连接，已降级使用 netstat 解析。");
                var netArgs = OperatingSystem.IsMacOS() ? new[] { "-an", "-p", "tcp" } : new[] { "-an", "-t" };
                var netstat = RunProcess("netstat", NetstatPaths, netArgs, 3000, warnings);
                records = ParseNetstat(netstat.StdOut);
            }
        }
        else
        {
            warnings.Add("当前平台非 Unix，TCP 连接概况仅返回空集合。");
        }

        var seenRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueRecords = new List<TcpRecord>();
        foreach (var r in records)
        {
            var key = r.Pid + "|" + r.Process + "|" + r.Local + "|" + r.Remote + "|" + r.State;
            if (seenRecords.Add(key)) uniqueRecords.Add(r);
        }
        records = uniqueRecords;

        var established = records.Count(r => string.Equals(r.State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase));
        var listen = records.Count(r => string.Equals(r.State, "LISTEN", StringComparison.OrdinalIgnoreCase));
        var timeWait = records.Count(r => string.Equals(r.State, "TIME_WAIT", StringComparison.OrdinalIgnoreCase));
        var total = records.Count;
        var other = Math.Max(0, total - established - listen - timeWait);
        var active = records.Count(r =>
            !string.Equals(r.State, "LISTEN", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(r.State, "TIME_WAIT", StringComparison.OrdinalIgnoreCase));

        var topProcesses = records
            .GroupBy(r => new { r.Process, r.Pid })
            .Select(g => new { process = g.Key.Process, pid = g.Key.Pid, count = g.Count() })
            .OrderByDescending(x => x.count)
            .ThenBy(x => x.process, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.pid)
            .Take(5)
            .ToList();

        return new
        {
            established,
            listen,
            timeWait,
            other,
            total,
            active,
            activeConnections = active,
            topProcesses
        };
    }

    private Task<MetricsPingBundle> GetMetricsPingBundleAsync(string gatewayTarget)
    {
        lock (_metricsPingGate)
        {
            var now = DateTime.UtcNow;
            if (_metricsPingCache is not null && (now - _metricsPingCache.AtUtc).TotalSeconds < MetricsPingCacheSeconds)
            {
                return Task.FromResult(_metricsPingCache.Bundle);
            }
            if (_metricsPingTask is null || _metricsPingTask.IsCompleted)
            {
                var target = gatewayTarget ?? "";
                _metricsPingTask = Task.Run(async () =>
                {
                    var bundle = await ProbeMetricsPingsAsync(target).ConfigureAwait(false);
                    lock (_metricsPingGate)
                    {
                        _metricsPingCache = new MetricsPingCache(DateTime.UtcNow, bundle);
                    }
                    return bundle;
                });
            }
            return _metricsPingTask;
        }
    }

    private static async Task<MetricsPingBundle> ProbeMetricsPingsAsync(string gatewayTarget)
    {
        var warnings = new List<string>();
        var gatewayTask = Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(gatewayTarget))
            {
                return EmptyMetricsPing("", "未解析到默认网关");
            }
            return RunMetricsPing(gatewayTarget, "网关", warnings);
        });
        var internetTask = Task.Run(() => RunMetricsPing(MetricsInternetTarget, "外网", warnings));
        await Task.WhenAll(gatewayTask, internetTask).ConfigureAwait(false);
        List<string> warningCopy;
        lock (warnings) { warningCopy = warnings.Distinct().ToList(); }
        return new MetricsPingBundle(gatewayTask.Result, internetTask.Result, warningCopy);
    }

    private static MetricsPingProbe RunMetricsPing(string target, string label, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(target) || !IPAddress.TryParse(target, out _))
        {
            var invalid = label + " 探测目标无效：" + (target ?? "");
            lock (warnings) { if (!warnings.Contains(invalid, StringComparer.Ordinal)) warnings.Add(invalid); }
            return new MetricsPingProbe(target ?? "", false, null, null, null, null, 100d, 0, 0, 0, "目标地址无效");
        }

        var file = PingPaths.FirstOrDefault(c => c.Contains('/') ? File.Exists(c) : true);
        if (file is null)
        {
            var missing = label + " ping 命令不存在，跳过延迟探测。";
            lock (warnings) { if (!warnings.Contains(missing, StringComparer.Ordinal)) warnings.Add(missing); }
            return new MetricsPingProbe(target, false, null, null, null, null, 100d, 0, 0, 0, "ping 命令不存在");
        }

        var args = OperatingSystem.IsMacOS()
            ? new[] { "-c", MetricsPingCount.ToString(CultureInfo.InvariantCulture), "-i", "0.2", "-W", "1000", target }
            : new[] { "-c", MetricsPingCount.ToString(CultureInfo.InvariantCulture), "-i", "0.2", "-W", "2", target };

        string stdout;
        string stderr;
        bool timedOut = false;
        string? error = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                error = "ping 启动失败";
                stdout = "";
                stderr = "";
            }
            else
            {
                var outTask = process.StandardOutput.ReadToEndAsync();
                var errTask = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(MetricsPingProcessTimeoutMs))
                {
                    timedOut = true;
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { process.WaitForExit(400); } catch { }
                }
                try { Task.WhenAll(outTask, errTask).Wait(400); } catch { }
                stdout = outTask.IsCompletedSuccessfully ? outTask.Result : "";
                stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
            }
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            stdout = "";
            stderr = "";
        }

        var rtts = new List<double>();
        var seenSeq = new HashSet<int>();
        foreach (Match match in Regex.Matches(stdout, @"icmp_seq=(\d+)[^\r\n]*?time=([0-9]+(?:\.[0-9]+)?)\s*ms"))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq)) continue;
            if (!seenSeq.Add(seq)) continue;
            if (double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rtt) && rtt >= 0 && !double.IsNaN(rtt))
            {
                rtts.Add(rtt);
            }
        }

        var transmitted = MetricsPingCount;
        var summaryTx = Regex.Match(stdout, @"(\d+)\s+packets transmitted");
        if (summaryTx.Success && int.TryParse(summaryTx.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var txCount) && txCount > 0)
        {
            transmitted = txCount;
        }
        var received = rtts.Count;
        var summaryRx = Regex.Match(stdout, @"(\d+)\s+(?:packets\s+)?received");
        if (summaryRx.Success && int.TryParse(summaryRx.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rxCount))
        {
            received = Math.Max(received, rxCount);
        }
        if (received > transmitted) received = transmitted;

        if (rtts.Count == 0)
        {
            var loss = 100d;
            var message = label + " " + target + " 不可达（丢包 100%" + (timedOut ? "，ping 在 " + MetricsPingProcessTimeoutMs + "ms 内未完成已终止" : "") + "）";
            lock (warnings) { if (!warnings.Contains(message, StringComparer.Ordinal)) warnings.Add(message); }
            if (!timedOut && error is not null)
            {
                var errMessage = label + " ping 执行失败：" + error;
                lock (warnings) { if (!warnings.Contains(errMessage, StringComparer.Ordinal)) warnings.Add(errMessage); }
            }
            return new MetricsPingProbe(target, false, null, null, null, null, loss, 0, transmitted, 0, timedOut ? "ping 超时" : (error ?? "无响应"));
        }

        var min = rtts.Min();
        var max = rtts.Max();
        var avg = rtts.Average();
        double jitter = 0d;
        if (rtts.Count >= 2)
        {
            double diffSum = 0d;
            for (var i = 1; i < rtts.Count; i++) diffSum += Math.Abs(rtts[i] - rtts[i - 1]);
            jitter = diffSum / (rtts.Count - 1);
        }
        var lossPercent = transmitted > 0 ? Math.Clamp((transmitted - received) * 100d / transmitted, 0d, 100d) : 0d;
        var roundedLoss = Math.Round(lossPercent, 1);

        if (roundedLoss > 0)
        {
            var partial = label + " " + target + " 存在丢包 " + roundedLoss.ToString("0.0", CultureInfo.InvariantCulture) + "%（" + received + "/" + transmitted + "）";
            lock (warnings) { if (!warnings.Contains(partial, StringComparer.Ordinal)) warnings.Add(partial); }
        }
        if (timedOut)
        {
            var timeoutMessage = label + " " + target + " ping 在 " + MetricsPingProcessTimeoutMs + "ms 内未完成，已基于返回的 " + rtts.Count + " 个样本统计。";
            lock (warnings) { if (!warnings.Contains(timeoutMessage, StringComparer.Ordinal)) warnings.Add(timeoutMessage); }
        }

        return new MetricsPingProbe(
            target,
            true,
            Math.Round(min, 2),
            Math.Round(avg, 2),
            Math.Round(max, 2),
            Math.Round(jitter, 2),
            roundedLoss,
            received,
            transmitted,
            received,
            timedOut ? "ping 超时（基于已返回样本）" : (error ?? ""));
    }

    private void EnsureMetricsWifiRefresh()
    {
        lock (_metricsWifiGate)
        {
            var now = DateTime.UtcNow;
            if (_metricsWifiAttemptedAtUtc != DateTime.MinValue &&
                (now - _metricsWifiAttemptedAtUtc).TotalSeconds < MetricsWifiCacheSeconds)
            {
                return;
            }
            if (_metricsWifiTask is not null && !_metricsWifiTask.IsCompleted) return;
            _metricsWifiTask = Task.Run(() =>
            {
                MetricsWifiResult result;
                try
                {
                    result = ProbeMetricsWifi();
                }
                catch (Exception ex)
                {
                    result = new MetricsWifiResult(null, "Wi‑Fi 信息采集异常：" + ex.GetType().Name + ": " + ex.Message, DateTime.UtcNow);
                }
                lock (_metricsWifiGate)
                {
                    _metricsWifiCache = result;
                    _metricsWifiAttemptedAtUtc = DateTime.UtcNow;
                }
            });
        }
    }

    private static MetricsWifiResult ProbeMetricsWifi()
    {
        var localWarnings = new List<string>();
        var result = RunProcess("system_profiler", SystemProfilerPaths, new[] { "SPAirPortDataType", "-json" }, 5000, localWarnings);
        if (result.TimedOut)
        {
            return new MetricsWifiResult(null, "Wi‑Fi 信息不可用：system_profiler 超时（5000ms）。", DateTime.UtcNow);
        }
        if (result.Error is not null && string.IsNullOrWhiteSpace(result.StdOut))
        {
            return new MetricsWifiResult(null, "Wi‑Fi 信息不可用：system_profiler 调用失败（" + result.Error + "）。", DateTime.UtcNow);
        }
        if (string.IsNullOrWhiteSpace(result.StdOut))
        {
            return new MetricsWifiResult(null, "Wi‑Fi 信息不可用：system_profiler 未返回数据。", DateTime.UtcNow);
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StdOut);
            if (!doc.RootElement.TryGetProperty("SPAirPortDataType", out var airportArray) || airportArray.ValueKind != JsonValueKind.Array)
            {
                return new MetricsWifiResult(null, "Wi‑Fi 信息不可用：system_profiler 返回结构不含 SPAirPortDataType。", DateTime.UtcNow);
            }

            string? statusInfo = null;
            foreach (var item in airportArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("spairport_airport_interfaces", out var interfacesElement) || interfacesElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var iface in interfacesElement.EnumerateArray())
                {
                    if (iface.ValueKind != JsonValueKind.Object) continue;
                    var ifaceName = JsonString(iface, "_name") ?? "";
                    if (statusInfo is null)
                    {
                        statusInfo = JsonString(iface, "spairport_status_information");
                    }
                    if (!iface.TryGetProperty("spairport_current_network_information", out var current) || current.ValueKind != JsonValueKind.Object) continue;

                    var ssid = JsonString(current, "_name") ?? JsonString(current, "spairport_network_ssid") ?? JsonString(current, "spairport_network_name") ?? "";
                    var channelRaw = JsonString(current, "spairport_network_channel") ?? "";
                    var channel = "";
                    string band = "";
                    int? channelWidth = null;
                    var channelMatch = Regex.Match(channelRaw, @"^\s*(\d+)\s*(?:\(([^,]+),\s*(\d+)\s*MHz\))?");
                    if (channelMatch.Success)
                    {
                        channel = channelMatch.Groups[1].Value;
                        band = channelMatch.Groups[2].Success ? channelMatch.Groups[2].Value.Trim() : "";
                        if (channelMatch.Groups[3].Success && int.TryParse(channelMatch.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)) channelWidth = width;
                    }
                    else
                    {
                        channel = channelRaw.Trim();
                    }

                    var phyMode = JsonString(current, "spairport_network_phymode") ?? JsonString(current, "spairport_phymode") ?? "";
                    double? txRate = JsonDouble(current, "spairport_network_rate") ?? JsonDouble(current, "spairport_network_tx_rate") ?? JsonDouble(current, "spairport_tx_rate");
                    double? rssi = null;
                    double? noise = null;
                    var signalNoise = JsonString(current, "spairport_signal_noise") ?? "";
                    if (!string.IsNullOrWhiteSpace(signalNoise))
                    {
                        var sn = Regex.Match(signalNoise, @"(-?\d+(?:\.\d+)?)\s*dBm\s*/\s*(-?\d+(?:\.\d+)?)\s*dBm");
                        if (sn.Success)
                        {
                            if (double.TryParse(sn.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r)) rssi = r;
                            if (double.TryParse(sn.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) noise = n;
                        }
                    }
                    rssi ??= JsonDouble(current, "spairport_network_rssi") ?? JsonDouble(current, "spairport_rssi");
                    noise ??= JsonDouble(current, "spairport_network_noise") ?? JsonDouble(current, "spairport_noise");
                    double? snr = rssi.HasValue && noise.HasValue ? Math.Round(rssi.Value - noise.Value, 1) : null;

                    var info = new MetricsWifiInfo(
                        ifaceName, ssid, rssi, noise, snr, channel, channelWidth, band, phyMode, txRate,
                        "system_profiler", DateTime.UtcNow);
                    return new MetricsWifiResult(info, "", DateTime.UtcNow);
                }
            }

            var reason = string.IsNullOrWhiteSpace(statusInfo)
                ? "Wi‑Fi 信息不可用：system_profiler 未返回当前关联网络（网卡可能未关联或系统未暴露 SSID/RSSI）。"
                : "Wi‑Fi 信息不可用：当前未关联 Wi‑Fi 网络（system_profiler 状态：" + statusInfo + "），仍需系统权限或无 Wi‑Fi 硬件支持。";
            return new MetricsWifiResult(null, reason, DateTime.UtcNow);
        }
        catch (JsonException)
        {
            return new MetricsWifiResult(null, "Wi‑Fi 信息不可用：system_profiler 返回的 JSON 无法解析。", DateTime.UtcNow);
        }
    }

    private void EnsureMetricsRouterRefresh()
    {
        lock (_metricsRouterGate)
        {
            var now = DateTime.UtcNow;
            if (_metricsRouterCache is not null &&
                (now - _metricsRouterCache.AtUtc).TotalSeconds < MetricsRouterCacheSeconds)
            {
                return;
            }
            if (_metricsRouterTask is not null && !_metricsRouterTask.IsCompleted) return;
            _metricsRouterTask = Task.Run(async () =>
            {
                RouterFetchResult result;
                try
                {
                    result = await _router.GetSnapshotAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = RouterFetchResult.Failed(_router.Configured, _router.BaseUrl, "路由器采集异常：" + ex.GetType().Name);
                }
                lock (_metricsRouterGate)
                {
                    _metricsRouterCache = new MetricsRouterCache(DateTime.UtcNow, result);
                }
            });
        }
    }

    private static string? JsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static double? JsonDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }
}
