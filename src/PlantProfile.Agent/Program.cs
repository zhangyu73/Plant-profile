using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PlantProfile.Contracts;
using PlantProfile.Agent;
using PlantProfile.Core;
using PlantProfile.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<SqliteStore>();
builder.Services.AddSingleton<IConfigurationStore>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<DiagnosticHub>();
builder.Services.AddSingleton<ISecretStore, MacKeychainSecretStore>();
builder.Services.AddSingleton<RouterRuntimeStatus>();
builder.Services.AddSingleton<CredentialService>();
builder.Services.AddSingleton<HuaweiRouterClient>();
builder.Services.AddSingleton<NetworkStatusService>();
builder.Services.AddSingleton<IProtocolCatalog, ProtocolCatalog>();
builder.Services.AddSingleton<IMqttOutboxRuntime, MqttOutboxRuntime>();
builder.Services.AddSingleton<ICollectorCoordinator, CollectorCoordinator>();
// 鍗忚閫傞厤鍣ㄦ墽琛屽眰锛氭敞鍐屼笁涓?P0 鍗忚鐨勫師鐢熼€傞厤鍣紙涓嶄緷璧?HSL 搴擄級銆?// 姣忎釜閫傞厤鍣ㄥ悓鏃朵綔涓?IPlcDriver锛堜緵閲囬泦鍗忚皟鍣?杩炴帴娴嬭瘯浣跨敤锛変笌 IProtocolAdapter锛堜緵鍐?鍗曞€艰鍐欎娇鐢級锛?// 閫氳繃鍏蜂綋绫诲瀷娉ㄥ唽淇濊瘉鍚屼竴瀹炰緥琚袱涓帴鍙ｅ叡浜€?builder.Services.AddSingleton<IPlcDriver, NullPlcDriver>();
builder.Services.AddSingleton<ModbusTcpAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<ModbusTcpAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<ModbusTcpAdapter>());
builder.Services.AddSingleton<SiemensS7Adapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<SiemensS7Adapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<SiemensS7Adapter>());
builder.Services.AddSingleton<OmronFinsAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<OmronFinsAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<OmronFinsAdapter>());
// MC 鍗忚鏃忥紙涓夎彵/鍩烘仼澹?鏉句笅锛夊叡浜?MC Binary 3E 甯у熀绫伙紝浠呭湴鍧€瑙ｆ瀽涓嶅悓
builder.Services.AddSingleton<MitsubishiMcAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<MitsubishiMcAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<MitsubishiMcAdapter>());
builder.Services.AddSingleton<KeyenceMcAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<KeyenceMcAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<KeyenceMcAdapter>());
builder.Services.AddSingleton<PanasonicMcAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<PanasonicMcAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<PanasonicMcAdapter>());
// Allen-Bradley POC锛氫粎杩炴帴妫€鏌ワ紝CIP 璇?鍐欏緟琛ラ綈
builder.Services.AddSingleton<AllenBradleyAdapter>();
builder.Services.AddSingleton<IPlcDriver>(sp => sp.GetRequiredService<AllenBradleyAdapter>());
builder.Services.AddSingleton<IProtocolAdapter>(sp => sp.GetRequiredService<AllenBradleyAdapter>());
builder.Services.AddHostedService<CollectorWorker>();
var app = builder.Build();
var startedAt = DateTime.UtcNow;
var version = app.Configuration["PlantProfile:Version"] ?? "0.1.0";
var apiKey = app.Configuration["PlantProfile:ApiKey"] ?? string.Empty;
var simulatorLock = new object();
Process? modbusSimulatorProcess = null;
var modbusSimulatorPort = 1502;
Process? siemensS7SimulatorProcess = null;
var siemensS7SimulatorPort = 1102;
var nativeMethodCatalog = new Lazy<IReadOnlyDictionary<string, IReadOnlyList<ProtocolNativeMethod>>>(ProtocolMethodHelpers.LoadProtocolNativeMethodCatalog);
var store = app.Services.GetRequiredService<SqliteStore>();
await store.InitializeAsync(app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStopping.Register(() =>
{
    lock (simulatorLock)
    {
        try
        {
            if (modbusSimulatorProcess is not null && !modbusSimulatorProcess.HasExited) modbusSimulatorProcess.Kill(entireProcessTree: true);
            modbusSimulatorProcess?.Dispose();
            modbusSimulatorProcess = null;
            if (siemensS7SimulatorProcess is not null && !siemensS7SimulatorProcess.HasExited) siemensS7SimulatorProcess.Kill(entireProcessTree: true);
            siemensS7SimulatorProcess?.Dispose();
            siemensS7SimulatorProcess = null;
        }
        catch { }
    }
});
app.UseWebSockets();
app.MapGet("/", () => ServeConsolePrototype(app.Environment));
app.MapGet("/console", () => ServeConsolePrototype(app.Environment));

app.MapGet("/api/health", async (IConfigurationStore db, IMqttOutboxRuntime mqtt, IEnumerable<IPlcDriver> drivers, CancellationToken token) => Results.Ok(new HealthSnapshot("healthy", version, startedAt, (long)(DateTime.UtcNow - startedAt).TotalSeconds, "ready", mqtt.GetStatus().State, string.Join(",", drivers.Select(x => x.Protocol)), await db.GetConfigVersionAsync(token))));
app.MapGet("/api/console/network/status", async (HttpContext http, NetworkStatusService network) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    return Results.Ok(await network.CollectAsync(http.RequestAborted));
});
app.MapGet("/api/console/network/metrics", async (HttpContext http, NetworkStatusService network) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    return Results.Ok(await network.CollectMetricsAsync(http.RequestAborted));
});
// 资产盘点：只读汇总华为路由器（在线+离线）、本机 ARP/本机/网关、设备标注与凭证授权绑定。
// 复用路由器会话与快照缓存，接口内部降级，绝不返回 500。
app.MapGet("/api/console/assets", async (HttpContext http, NetworkStatusService network) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try
    {
        return Results.Ok(await network.CollectAssetsAsync(http.RequestAborted));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning("资产盘点接口异常：{Type}", ex.GetType().Name);
        return Results.Ok(new
        {
            generatedAtUtc = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            durationMs = 0,
            sources = Array.Empty<object>(),
            stats = new { total = 0, online = 0, offline = 0, unknown = 0, wired = 0, wifi24 = 0, wifi5 = 0, gateway = 0, self = 0, annotated = 0, authorized = 0, bound = 0, unbound = 0, failed = 0 },
            warnings = new[] { "资产盘点接口异常：" + ex.GetType().Name },
            items = Array.Empty<object>()
        });
    }
});
app.MapGet("/api/console/network/annotations", async (HttpContext http, SqliteStore annotationStore, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    return Results.Ok(new { items = await annotationStore.ListDeviceAnnotationsAsync(token) });
});
app.MapPost("/api/console/network/annotations", async (HttpContext http, SqliteStore annotationStore, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    DeviceAnnotationRequest? request;
    try
    {
        request = await JsonSerializer.DeserializeAsync<DeviceAnnotationRequest>(http.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web), token);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "请求体不是有效的 JSON。" });
    }
    if (request is null) return Results.BadRequest(new { error = "请求体不能为空。" });
    var deviceKey = (request.DeviceKey ?? string.Empty).Trim();
    var displayName = (request.DisplayName ?? string.Empty).Trim();
    var category = (request.Category ?? string.Empty).Trim();
    var note = (request.Note ?? string.Empty).Trim();
    if (deviceKey.Length == 0) return Results.BadRequest(new { error = "deviceKey 不能为空。" });
    if (deviceKey.Length > 120) return Results.BadRequest(new { error = "deviceKey 长度不能超过 120 个字符。" });
    if (displayName.Length > 64) return Results.BadRequest(new { error = "displayName 长度不能超过 64 个字符。" });
    if (category.Length > 40) return Results.BadRequest(new { error = "category 长度不能超过 40 个字符。" });
    if (note.Length > 500) return Results.BadRequest(new { error = "note 长度不能超过 500 个字符。" });
    if (displayName.Length == 0 && category.Length == 0 && note.Length == 0)
    {
        await annotationStore.DeleteDeviceAnnotationAsync(deviceKey, token);
        return Results.Ok(new { deleted = true, deviceKey });
    }
    return Results.Ok(await annotationStore.UpsertDeviceAnnotationAsync(deviceKey, displayName, category, note, token));
});
app.MapDelete("/api/console/network/annotations/{deviceKey}", async (string deviceKey, HttpContext http, SqliteStore annotationStore, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    var key = (deviceKey ?? string.Empty).Trim();
    if (key.Length == 0) return Results.BadRequest(new { error = "deviceKey 不能为空。" });
    if (key.Length > 120) return Results.BadRequest(new { error = "deviceKey 长度不能超过 120 个字符。" });
    var deleted = await annotationStore.DeleteDeviceAnnotationAsync(key, token);
    return Results.Ok(new { deleted, deviceKey = key });
});
// 凭证与授权 API：统一管理受限资源凭据（首个使用者：华为路由器接入）。
// 当前控制台无登录体系：所有凭证 API 沿用 loopback-only 限制，后续接入「平台与账号」权限。
// 响应只返回脱敏元数据与绑定引用，永不返回 secret/password/cookie/proof。
app.MapGet("/api/console/credentials", async (HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try { return Results.Ok(await credentials.ListAsync(token)); }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapPost("/api/console/credentials", async (HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    var (request, parseError) = await ReadConsoleJsonAsync<CredentialCreateRequest>(http, token);
    if (parseError is not null) return parseError;
    try
    {
        var item = await credentials.CreateAsync(request!, token);
        return Results.Ok(new { item, message = "凭证已创建（密钥已写入系统钥匙串）" });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapPut("/api/console/credentials/{id}", async (string id, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    var (request, parseError) = await ReadConsoleJsonAsync<CredentialUpdateRequest>(http, token);
    if (parseError is not null) return parseError;
    try
    {
        var item = await credentials.UpdateAsync(id, request!, token);
        return Results.Ok(new { item, message = "凭证已更新" });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapDelete("/api/console/credentials/{id}", async (string id, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try
    {
        await credentials.DeleteAsync(id, token);
        return Results.Ok(new { deleted = true, id });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapPost("/api/console/credentials/{id}/test", async (string id, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try
    {
        var result = await credentials.TestAsync(id, token);
        return Results.Ok(new { ok = result.Ok, status = result.Status, message = result.Message, item = result.Item });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapPost("/api/console/credentials/{id}/bindings", async (string id, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    var (request, parseError) = await ReadConsoleJsonAsync<CredentialBindingRequest>(http, token);
    if (parseError is not null) return parseError;
    try
    {
        var binding = await credentials.BindAssetAsync(id, request!, token);
        return Results.Ok(new { binding, message = "资产绑定已保存" });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapDelete("/api/console/credentials/{id}/bindings/{assetKey}", async (string id, string assetKey, string? capability, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try
    {
        var removed = await credentials.UnbindAsync(id, assetKey, capability, token);
        return Results.Ok(new { removed, id, assetKey });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapGet("/api/console/authorization/status", async (string? assetKey, HttpContext http, CredentialService credentials, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Json(new { error = "仅允许本机 loopback 访问。" }, statusCode: StatusCodes.Status403Forbidden);
    try
    {
        var list = await credentials.ListAsync(token);
        var key = (assetKey ?? string.Empty).Trim();
        if (key.Length > 0)
        {
            var bindings = list.Bindings.Where(b => string.Equals(b.AssetKey, key, StringComparison.OrdinalIgnoreCase)).ToList();
            var items = list.Items.Where(i => bindings.Any(b => string.Equals(b.CredentialId, i.Id, StringComparison.OrdinalIgnoreCase))).ToList();
            return Results.Ok(new { assetKey = key, bound = bindings.Count > 0, bindings, items });
        }
        return Results.Ok(new { bindings = list.Bindings, items = list.Items });
    }
    catch (Exception ex) { return CredentialError(ex, app.Logger); }
});
app.MapGet("/api/config/version", async (IConfigurationStore db, CancellationToken token) => Results.Ok(new { version = await db.GetConfigVersionAsync(token) }));

app.MapGet("/api/simulators/modbus-tcp", () =>
{
    lock (simulatorLock)
    {
        var running = modbusSimulatorProcess is not null && !modbusSimulatorProcess.HasExited;
        return Results.Ok(new { protocol = "modbus-tcp", running, host = "127.0.0.1", port = modbusSimulatorPort, pid = running ? modbusSimulatorProcess!.Id : (int?)null });
    }
});
app.MapPost("/api/console/simulators/modbus-tcp/start", (HttpContext http, int? port) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    lock (simulatorLock)
    {
        if (modbusSimulatorProcess is not null && !modbusSimulatorProcess.HasExited)
        {
            return Results.Ok(new { protocol = "modbus-tcp", running = true, host = "127.0.0.1", port = modbusSimulatorPort, pid = modbusSimulatorProcess.Id, message = "already-running" });
        }
        modbusSimulatorPort = port.GetValueOrDefault(1502);
        if (TcpPortAcceptsConnection("127.0.0.1", modbusSimulatorPort))
        {
            return Results.Conflict(new { protocol = "modbus-tcp", running = false, host = "127.0.0.1", port = modbusSimulatorPort, message = "port-in-use" });
        }
        var script = FindModbusSimulatorScript(app.Environment) ?? throw new FileNotFoundException("modbus-simulator.py not found.");
        var python = FindPythonExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = app.Environment.ContentRootPath
        };
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(modbusSimulatorPort.ToString());
        modbusSimulatorProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start Modbus simulator.");
        if (modbusSimulatorProcess.WaitForExit(500))
        {
            var error = modbusSimulatorProcess.StandardError.ReadToEnd();
            modbusSimulatorProcess.Dispose();
            modbusSimulatorProcess = null;
            return Results.Problem(string.IsNullOrWhiteSpace(error) ? "Modbus simulator exited immediately." : error, statusCode: 500);
        }
        app.Logger.LogInformation("Modbus simulator started. pid={Pid}, port={Port}", modbusSimulatorProcess.Id, modbusSimulatorPort);
        return Results.Ok(new { protocol = "modbus-tcp", running = true, host = "127.0.0.1", port = modbusSimulatorPort, pid = modbusSimulatorProcess.Id, script, message = "started" });
    }
});
app.MapPost("/api/console/simulators/modbus-tcp/stop", (HttpContext http) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    lock (simulatorLock)
    {
        if (modbusSimulatorProcess is null || modbusSimulatorProcess.HasExited)
        {
            modbusSimulatorProcess = null;
            return Results.Ok(new { protocol = "modbus-tcp", running = false, host = "127.0.0.1", port = modbusSimulatorPort, message = "already-stopped" });
        }
        var pid = modbusSimulatorProcess.Id;
        modbusSimulatorProcess.Kill(entireProcessTree: true);
        modbusSimulatorProcess.Dispose();
        modbusSimulatorProcess = null;
        app.Logger.LogInformation("Modbus simulator stopped. pid={Pid}", pid);
        return Results.Ok(new { protocol = "modbus-tcp", running = false, host = "127.0.0.1", port = modbusSimulatorPort, pid, message = "stopped" });
    }
});
app.MapGet("/api/simulators/siemens-s7", () =>
{
    lock (simulatorLock)
    {
        var running = siemensS7SimulatorProcess is not null && !siemensS7SimulatorProcess.HasExited;
        return Results.Ok(new { protocol = "siemens-s7", running, host = "127.0.0.1", port = siemensS7SimulatorPort, pid = running ? siemensS7SimulatorProcess!.Id : (int?)null });
    }
});
app.MapPost("/api/console/simulators/siemens-s7/start", (HttpContext http, int? port) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    lock (simulatorLock)
    {
        if (siemensS7SimulatorProcess is not null && !siemensS7SimulatorProcess.HasExited)
        {
            return Results.Ok(new { protocol = "siemens-s7", running = true, host = "127.0.0.1", port = siemensS7SimulatorPort, pid = siemensS7SimulatorProcess.Id, message = "already-running" });
        }
        siemensS7SimulatorPort = port.GetValueOrDefault(1102);
        if (TcpPortAcceptsConnection("127.0.0.1", siemensS7SimulatorPort))
        {
            return Results.Conflict(new { protocol = "siemens-s7", running = false, host = "127.0.0.1", port = siemensS7SimulatorPort, message = "port-in-use" });
        }
        var script = FindSiemensS7SimulatorScript(app.Environment) ?? throw new FileNotFoundException("siemens-s7-simulator.py not found.");
        var python = FindPythonExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = app.Environment.ContentRootPath
        };
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(siemensS7SimulatorPort.ToString());
        siemensS7SimulatorProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start Siemens S7 simulator.");
        if (siemensS7SimulatorProcess.WaitForExit(500))
        {
            var error = siemensS7SimulatorProcess.StandardError.ReadToEnd();
            siemensS7SimulatorProcess.Dispose();
            siemensS7SimulatorProcess = null;
            return Results.Problem(string.IsNullOrWhiteSpace(error) ? "Siemens S7 simulator exited immediately." : error, statusCode: 500);
        }
        app.Logger.LogInformation("Siemens S7 simulator started. pid={Pid}, port={Port}", siemensS7SimulatorProcess.Id, siemensS7SimulatorPort);
        return Results.Ok(new { protocol = "siemens-s7", running = true, host = "127.0.0.1", port = siemensS7SimulatorPort, pid = siemensS7SimulatorProcess.Id, script, message = "started" });
    }
});
app.MapPost("/api/console/simulators/siemens-s7/stop", (HttpContext http) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    lock (simulatorLock)
    {
        if (siemensS7SimulatorProcess is null || siemensS7SimulatorProcess.HasExited)
        {
            siemensS7SimulatorProcess = null;
            return Results.Ok(new { protocol = "siemens-s7", running = false, host = "127.0.0.1", port = siemensS7SimulatorPort, message = "already-stopped" });
        }
        var pid = siemensS7SimulatorProcess.Id;
        siemensS7SimulatorProcess.Kill(entireProcessTree: true);
        siemensS7SimulatorProcess.Dispose();
        siemensS7SimulatorProcess = null;
        app.Logger.LogInformation("Siemens S7 simulator stopped. pid={Pid}", pid);
        return Results.Ok(new { protocol = "siemens-s7", running = false, host = "127.0.0.1", port = siemensS7SimulatorPort, pid, message = "stopped" });
    }
});

app.MapGet("/api/protocol-method-configs", async (IConfigurationStore db, CancellationToken token) => Results.Ok(await db.ListProtocolMethodConfigsAsync(token)));
app.MapPost("/api/console/protocol-method-configs", async (HttpContext http, UpsertProtocolMethodConfigRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try
    {
        var expected = await db.GetConfigVersionAsync(token);
        var config = await db.UpsertProtocolMethodConfigAsync(request, expected, "local-web-console", token);
        return Results.Ok(config);
    }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/console/protocol-method-configs/{id}/enabled", async (string id, HttpContext http, ProtocolMethodConfigEnabledUpdate request, IConfigurationStore db, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try
    {
        var expected = await db.GetConfigVersionAsync(token);
        return Results.Ok(await db.SetProtocolMethodConfigEnabledAsync(id, request.Enabled, expected, "local-web-console", token));
    }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapDelete("/api/console/protocol-method-configs/{id}", async (string id, HttpContext http, IConfigurationStore db, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try
    {
        var expected = await db.GetConfigVersionAsync(token);
        await db.DeleteProtocolMethodConfigAsync(id, expected, "local-web-console", token);
        return Results.NoContent();
    }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});

app.MapPost("/api/console/protocol-method-configs/{id}/bind-point", async (string id, HttpContext http, ProtocolMethodConfigPointBindingRequest request, IConfigurationStore db, IProtocolCatalog catalog, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try { return Results.Ok(await BindProtocolMethodConfigToPointAsync(id, request, db, catalog, "local-web-console", token)); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/protocol-method-configs", async (HttpContext http, UpsertProtocolMethodConfigRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    if (!long.TryParse(http.Request.Headers["X-Config-Version"], out var expected)) return Results.BadRequest(new { error = "X-Config-Version header is required." });
    try { return Results.Ok(await db.UpsertProtocolMethodConfigAsync(request, expected, Actor(http), token)); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/protocol-method-configs/{id}/enabled", async (string id, HttpContext http, ProtocolMethodConfigEnabledUpdate request, IConfigurationStore db, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    if (!long.TryParse(http.Request.Headers["X-Config-Version"], out var expected)) return Results.BadRequest(new { error = "X-Config-Version header is required." });
    try { return Results.Ok(await db.SetProtocolMethodConfigEnabledAsync(id, request.Enabled, expected, Actor(http), token)); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapDelete("/api/protocol-method-configs/{id}", async (string id, HttpContext http, IConfigurationStore db, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    if (!long.TryParse(http.Request.Headers["X-Config-Version"], out var expected)) return Results.BadRequest(new { error = "X-Config-Version header is required." });
    try { await db.DeleteProtocolMethodConfigAsync(id, expected, Actor(http), token); return Results.NoContent(); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});

app.MapPost("/api/protocol-method-configs/{id}/bind-point", async (string id, HttpContext http, ProtocolMethodConfigPointBindingRequest request, IConfigurationStore db, IProtocolCatalog catalog, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    try { return Results.Ok(await BindProtocolMethodConfigToPointAsync(id, request, db, catalog, Actor(http), token)); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});

app.MapGet("/api/protocols", (IProtocolCatalog catalog) => Results.Ok(catalog.List()));
app.MapGet("/api/protocols/summary", (IProtocolCatalog catalog) => Results.Ok(catalog.Summary()));
app.MapGet("/api/protocols/hsl-matrix", (IProtocolCatalog catalog, IEnumerable<IProtocolAdapter> adapters) =>
{
    var adapterCodes = adapters.Select(x => x.Protocol).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var names = new Dictionary<string, (string Name, string Vendor, int DefaultPort)>(StringComparer.OrdinalIgnoreCase)
    {
        ["modbus-tcp"] = ("Modbus TCP", "Modbus Organization", 502),
        ["siemens-s7"] = ("Siemens S7", "Siemens", 102),
        ["melsec-mc"] = ("Mitsubishi MC", "Mitsubishi", 6000),
        ["omron-fins"] = ("Omron FINS", "Omron", 9600),
        ["allen-bradley"] = ("Allen-Bradley EtherNet/IP", "Rockwell Automation", 44818),
        ["keyence-mc"] = ("Keyence MC", "Keyence", 7000),
        ["panasonic-mc"] = ("Panasonic MC", "Panasonic", 0)
    };

    static string ResolveLocalProtocolCode(string code) => code.Equals("melsec-mc", StringComparison.OrdinalIgnoreCase)
        ? "mitsubishi-mc"
        : code;

    var rows = ProtocolMethodHelpers.LoadProtocolNativeProtocolInfos()
        .Where(x => !string.IsNullOrWhiteSpace(x.Code))
        .Select(x =>
        {
            var code = x.Code!;
            var known = names.TryGetValue(code, out var value) ? value : (Name: code, Vendor: "HSL", DefaultPort: 0);
            var localCode = ResolveLocalProtocolCode(code);
            var protocol = catalog.Get(code) ?? catalog.Get(localCode);
            var status = code.Equals("modbus-tcp", StringComparison.OrdinalIgnoreCase)
                ? "implemented"
                : adapterCodes.Contains(localCode) ? "poc" : "not-started";
            var methodCount = x.NativeMethodCount ?? x.NativeMethods?.Count ?? 0;

            return new
            {
                code,
                name = protocol?.Name ?? known.Name,
                vendor = protocol?.Vendor ?? known.Vendor,
                defaultPort = protocol?.DefaultPort ?? known.DefaultPort,
                hslClassName = x.ClassName,
                hslMethodsPageUrl = x.MethodsPageUrl,
                nativeMethodCount = methodCount,
                localCatalogStatus = methodCount > 0 ? "captured" : "missing",
                encapsulationStatus = adapterCodes.Contains(localCode) ? (status == "implemented" ? "local-adapter-implemented" : "local-adapter-poc") : methodCount > 0 ? "local-methods-captured" : "not-captured",
                developmentStatus = status,
                adapterRegistered = adapterCodes.Contains(localCode),
                enabled = protocol?.Enabled ?? adapterCodes.Contains(localCode),
                targetVersion = protocol?.TargetVersion ?? (status == "implemented" ? "V0.2" : "V1.1"),
                note = status switch
                {
                    "implemented" => "已完成自研适配器封装，可执行读写与连接测试。",
                    "poc" => code.Equals("allen-bradley", StringComparison.OrdinalIgnoreCase) ? "已注册 Allen-Bradley EtherNet/IP CIP 基础标签读写 POC，复杂 UDT/STRING/ForwardOpen 待现场联调。" : "已注册协议适配器，处于 POC/现场联调阶段。",
                    _ => "已整理 HSL 方法目录，尚未开发本地适配器。"
                }
            };
        })
        .OrderByDescending(x => x.developmentStatus == "implemented")
        .ThenByDescending(x => x.adapterRegistered)
        .ThenBy(x => x.vendor)
        .ToArray();

    return Results.Ok(new
    {
        total = rows.Length,
        captured = rows.Count(x => x.localCatalogStatus == "captured"),
        implemented = rows.Count(x => x.developmentStatus == "implemented"),
        poc = rows.Count(x => x.developmentStatus == "poc"),
        notStarted = rows.Count(x => x.developmentStatus == "not-started"),
        protocols = rows
    });
});
app.MapGet("/api/protocols/{code}", (string code, IProtocolCatalog catalog) => catalog.Get(code) is { } protocol ? Results.Ok(protocol) : Results.NotFound(new { error = "Protocol not found." }));
app.MapPost("/api/protocols/{code}/validate-address", (string code, ProtocolAddressValidationRequest request, IProtocolCatalog catalog) => Results.Ok(catalog.ValidateAddress(code, request)));
app.MapGet("/api/protocols/{code}/methods", (string code, IProtocolCatalog catalog) =>
{
    var protocol = catalog.Get(code);
    var protocolCode = protocol?.Code ?? code;
    var nativeMethods = nativeMethodCatalog.Value.GetValueOrDefault(protocolCode, Array.Empty<ProtocolNativeMethod>());
    if (protocol is null && nativeMethods.Count == 0) return Results.NotFound(new { error = "Protocol not found." });

    var methods = protocol?.Operations?.Select(x => new ProtocolMethodTemplate(
        x.Code,
        x.DisplayName,
        x.Category,
        x.Direction,
        x.Input,
        x.Output,
        x.Notes,
        x.HslMethod,
        ProtocolMethodHelpers.BuildSampleRequest(protocolCode, x),
        ProtocolMethodHelpers.BuildSampleResponse(x))).ToList() ?? new List<ProtocolMethodTemplate>();

    foreach (var nativeMethod in nativeMethods.Where(x => !string.IsNullOrWhiteSpace(x.Name)))
    {
        var methodCode = ProtocolMethodHelpers.NormalizeMethodCode(nativeMethod.Name!);
        if (methods.Any(x => string.Equals(x.Code, methodCode, StringComparison.OrdinalIgnoreCase)))
        {
            continue;
        }

        methods.Add(ProtocolMethodHelpers.ToProtocolMethodTemplate(protocolCode, methodCode, nativeMethod));
    }

    return Results.Ok(new { protocol = protocolCode, methods = methods });
});
app.MapPost("/api/protocols/{code}/invoke", async (string code, ProtocolMethodInvocationRequest request, IProtocolCatalog catalog, IEnumerable<IProtocolAdapter> adapters, CancellationToken token) =>
{
    var protocol = catalog.Get(code);
    if (protocol is null) return Results.NotFound(new { error = "Protocol not found." });
    if (string.IsNullOrWhiteSpace(request.Method)) return Results.BadRequest(new { error = "Method is required." });

    var methodCode = ProtocolMethodHelpers.NormalizeMethodCode(request.Method);
    var operation = protocol.Operations?.FirstOrDefault(x => string.Equals(ProtocolMethodHelpers.NormalizeMethodCode(x.Code), methodCode, StringComparison.OrdinalIgnoreCase));
    var nativeMethod = operation is null
        ? ProtocolMethodHelpers.FindNativeMethod(protocol.Code, methodCode, nativeMethodCatalog.Value)
        : null;

    if (operation is null && nativeMethod is null)
    {
        return Results.NotFound(new { error = "Method not found for this protocol." });
    }

    var host = request.Host?.Trim();
    var port = request.Port ?? protocol.DefaultPort;
    if (string.IsNullOrWhiteSpace(host))
    {
        host = "127.0.0.1";
    }

    if (request.DryRun || !protocol.Enabled)
    {
        if (operation is not null)
        {
            return Results.Ok(new ProtocolMethodInvocationResult(
                true,
                methodCode,
                request.DryRun ? "method dry-run simulated" : "protocol is disabled, simulated",
                new { protocol = protocol.Code, method = methodCode, direction = operation.Direction, sampleInput = ProtocolMethodHelpers.BuildInvocationInput(operation, request), sampleResult = ProtocolMethodHelpers.BuildInvocationOutput(operation) },
                null));
        }

        return Results.Ok(new ProtocolMethodInvocationResult(
            true,
            methodCode,
            request.DryRun ? "method dry-run mocked" : "protocol is disabled, mocked",
            ProtocolMethodHelpers.BuildNativeInvocationResult(protocol.Code, methodCode, nativeMethod!),
            null));
    }

    var adapter = adapters.FirstOrDefault(x => string.Equals(x.Protocol, code, StringComparison.OrdinalIgnoreCase));
    if (adapter is null)
    {
        return Results.Ok(new ProtocolMethodInvocationResult(false, methodCode, "adapter-not-available", null, "Protocol adapter is not implemented yet."));
    }

    var normalized = methodCode.ToLowerInvariant();
    try
    {
        if (operation is not null)
        {
            if (normalized == "read-value" || normalized == "read" || normalized == "readvalue")
            {
                if (string.IsNullOrWhiteSpace(request.Address)) return Results.BadRequest(new { error = "Address is required for read-value operation." });
                if (string.IsNullOrWhiteSpace(request.DataType)) return Results.BadRequest(new { error = "DataType is required for read-value operation." });

                var device = new Device("protocol-invoke", "PROTOCOL-INVOKE", protocol.Name + " method invoke", code, host, port, true, DateTime.UtcNow, DateTime.UtcNow);
                var result = await adapter.ReadValueAsync(device, request.Address.Trim(), request.DataType, token);
                return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "read-value executed", result));
            }

            if (normalized == "write-value" || normalized == "write" || normalized == "writevalue")
            {
                if (string.IsNullOrWhiteSpace(request.Address)) return Results.BadRequest(new { error = "Address is required for write-value operation." });
                if (string.IsNullOrWhiteSpace(request.DataType)) return Results.BadRequest(new { error = "DataType is required for write-value operation." });
                if (request.Value is null) return Results.BadRequest(new { error = "Value is required for write-value operation." });

                var device = new Device("protocol-invoke", "PROTOCOL-INVOKE", protocol.Name + " method invoke", code, host, port, true, DateTime.UtcNow, DateTime.UtcNow);
                var result = await adapter.WriteValueAsync(device, request.Address.Trim(), request.Value, request.DataType, token);
                return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "write-value executed", result));
            }

            return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "method mocked", new { operation = methodCode, direction = operation.Direction, input = ProtocolMethodHelpers.BuildInvocationInput(operation, request), output = ProtocolMethodHelpers.BuildInvocationOutput(operation) }, null));
        }

        if (ProtocolMethodHelpers.IsReadLikeNativeMethod(normalized) || string.Equals(operation?.Direction, "read", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(request.Address)) return Results.BadRequest(new { error = "Address is required for native read-like method invocation." });

            var dataType = request.DataType ?? "String";
            var device = new Device("protocol-invoke", "PROTOCOL-INVOKE", protocol.Name + " native method invoke", code, host, port, true, DateTime.UtcNow, DateTime.UtcNow);
            var result = await adapter.ReadValueAsync(device, request.Address.Trim(), dataType, token);
            return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "native read-like method simulated", result));
        }

        if (ProtocolMethodHelpers.IsWriteLikeNativeMethod(normalized) || string.Equals(operation?.Direction, "write", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(request.Address)) return Results.BadRequest(new { error = "Address is required for native write-like method invocation." });
            if (request.Value is null) return Results.BadRequest(new { error = "Value is required for native write-like method invocation." });

            var dataType = request.DataType ?? "String";
            var device = new Device("protocol-invoke", "PROTOCOL-INVOKE", protocol.Name + " native method invoke", code, host, port, true, DateTime.UtcNow, DateTime.UtcNow);
            var result = await adapter.WriteValueAsync(device, request.Address.Trim(), request.Value, dataType, token);
            return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "native write-like method simulated", result));
        }

        return Results.Ok(new ProtocolMethodInvocationResult(true, methodCode, "method mocked", ProtocolMethodHelpers.BuildNativeInvocationResult(protocol.Code, methodCode, nativeMethod!), null));
    }
    catch (Exception ex)
    {
        return Results.Ok(new ProtocolMethodInvocationResult(false, methodCode, "method execution failed", null, ex.Message));
    }
});
app.MapPost("/api/protocols/{code}/read-value", async (string code, ProtocolValueReadRequest request, IProtocolCatalog catalog, IEnumerable<IProtocolAdapter> adapters, CancellationToken token) =>
{
    var protocol = catalog.Get(code);
    if (protocol is null) return Results.NotFound(new { error = "Protocol not found." });
    if (!protocol.Enabled) return Results.Ok(new PlcValueReadResult(null, QualityCode.NotConnected, "Protocol is not enabled in current version."));

    var adapter = adapters.FirstOrDefault(x => string.Equals(x.Protocol, code, StringComparison.OrdinalIgnoreCase));
    if (adapter is null) return Results.Ok(new PlcValueReadResult(null, QualityCode.NotConnected, "Protocol adapter is not implemented yet."));

    try
    {
        var device = new Device("protocol-read", "PROTOCOL-READ", protocol.Name + " value read", code, request.Host.Trim(), request.Port, true, DateTime.UtcNow, DateTime.UtcNow);
        return Results.Ok(await adapter.ReadValueAsync(device, request.Address.Trim(), request.DataType, token));
    }
    catch (Exception ex) { return Results.Ok(new PlcValueReadResult(null, QualityCode.Bad, ex.Message)); }
});
app.MapPost("/api/protocols/{code}/write-value", async (string code, ProtocolValueWriteRequest request, IProtocolCatalog catalog, IEnumerable<IProtocolAdapter> adapters, CancellationToken token) =>
{
    var protocol = catalog.Get(code);
    if (protocol is null) return Results.NotFound(new { error = "Protocol not found." });
    if (!protocol.Enabled) return Results.Ok(new PlcValueWriteResult(false, QualityCode.NotConnected, "Protocol is not enabled in current version."));

    var adapter = adapters.FirstOrDefault(x => string.Equals(x.Protocol, code, StringComparison.OrdinalIgnoreCase));
    if (adapter is null) return Results.Ok(new PlcValueWriteResult(false, QualityCode.NotConnected, "Protocol adapter is not implemented yet."));

    try
    {
        if (request.Value is null) return Results.BadRequest(new { error = "Value is required for write-value operation." });
        var device = new Device("protocol-write", "PROTOCOL-WRITE", protocol.Name + " value write", code, request.Host.Trim(), request.Port, true, DateTime.UtcNow, DateTime.UtcNow);
        return Results.Ok(await adapter.WriteValueAsync(device, request.Address.Trim(), request.Value, request.DataType, token));
    }
    catch (Exception ex) { return Results.Ok(new PlcValueWriteResult(false, QualityCode.Bad, ex.Message)); }
});
app.MapPost("/api/protocols/{code}/test-connection", async (string code, ProtocolConnectionTestRequest request, IProtocolCatalog catalog, IEnumerable<IPlcDriver> drivers, CancellationToken token) =>
{
    var protocol = catalog.Get(code);
    if (protocol is null) return Results.NotFound(new { error = "Protocol not found." });
    if (!protocol.Enabled) return Results.Ok(new ProtocolConnectionTestResult(code, "disabled", false, false, 0, "Protocol is not enabled in current version."));

    var driver = drivers.FirstOrDefault(x => string.Equals(x.Protocol, code, StringComparison.OrdinalIgnoreCase));
    if (driver is null) return Results.Ok(new ProtocolConnectionTestResult(code, protocol.ImplementationStatus, false, false, 0, "Protocol driver is not implemented yet."));

    var watch = Stopwatch.StartNew();
    try
    {
        var device = new Device("protocol-test", request.DeviceCode ?? "PROTOCOL-TEST", protocol.Name + " connection test", code, request.Host.Trim(), request.Port, true, DateTime.UtcNow, DateTime.UtcNow);
        var connected = await driver.CheckConnectionAsync(device, token);
        watch.Stop();
        return Results.Ok(new ProtocolConnectionTestResult(code, protocol.ImplementationStatus, true, connected, watch.ElapsedMilliseconds, connected ? null : "Connection check failed."));
    }
    catch (Exception ex)
    {
        watch.Stop();
        return Results.Ok(new ProtocolConnectionTestResult(code, protocol.ImplementationStatus, true, false, watch.ElapsedMilliseconds, ex.Message));
    }
});



app.MapPost("/api/devices/test-connection", async (DeviceConnectionTestRequest request, IProtocolCatalog catalog, IEnumerable<IPlcDriver> drivers, CancellationToken token) =>
{
    var protocol = catalog.Get(request.Protocol);
    if (protocol is null) return Results.NotFound(new { error = "Protocol not found." });
    if (!protocol.Enabled) return Results.Ok(new ProtocolConnectionTestResult(request.Protocol, "disabled", false, false, 0, "Protocol is not enabled in current version."));

    var driver = drivers.FirstOrDefault(x => string.Equals(x.Protocol, request.Protocol, StringComparison.OrdinalIgnoreCase));
    if (driver is null) return Results.Ok(new ProtocolConnectionTestResult(request.Protocol, protocol.ImplementationStatus, false, false, 0, "Protocol driver is not implemented yet."));

    var watch = Stopwatch.StartNew();
    try
    {
        var device = new Device("device-test", request.Code.Trim(), request.Name.Trim(), request.Protocol.Trim(), request.Host.Trim(), request.Port, true, DateTime.UtcNow, DateTime.UtcNow);
        var connected = await driver.CheckConnectionAsync(device, token);
        watch.Stop();
        return Results.Ok(new ProtocolConnectionTestResult(request.Protocol, protocol.ImplementationStatus, true, connected, watch.ElapsedMilliseconds, connected ? null : "Connection check failed."));
    }
    catch (Exception ex)
    {
        watch.Stop();
        return Results.Ok(new ProtocolConnectionTestResult(request.Protocol, protocol.ImplementationStatus, true, false, watch.ElapsedMilliseconds, ex.Message));
    }
});
app.MapPost("/api/console/devices", async (HttpContext http, CreateDeviceRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try
    {
        var expected = await db.GetConfigVersionAsync(token);
        var device = await db.AddDeviceAsync(request, expected, "local-web-console", token);
        return Results.Created($"/api/devices/{device.Id}", device);
    }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/console/devices/{id}/points", async (string id, HttpContext http, CreatePointRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    try
    {
        var expected = await db.GetConfigVersionAsync(token);
        var point = await db.AddPointAsync(id, request, expected, "local-web-console", token);
        return Results.Created($"/api/devices/{id}/points/{point.Id}", point);
    }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapGet("/api/devices", async (IConfigurationStore db, CancellationToken token) => Results.Ok(await db.ListDevicesAsync(token)));
app.MapGet("/api/devices/{id}", async (string id, IConfigurationStore db, CancellationToken token) => (await db.GetDeviceAsync(id, token)) is { } device ? Results.Ok(device) : Results.NotFound());
app.MapGet("/api/devices/{id}/points", async (string id, IConfigurationStore db, CancellationToken token) => Results.Ok(await db.ListPointsAsync(id, token)));
app.MapGet("/api/devices/{id}/latest", (string id, ICollectorCoordinator coordinator) => Results.Ok(coordinator.GetLatest(id)));
app.MapPost("/api/devices", async (HttpContext http, CreateDeviceRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    if (!long.TryParse(http.Request.Headers["X-Config-Version"], out var expected)) return Results.BadRequest(new { error = "X-Config-Version header is required." });
    try { var device = await db.AddDeviceAsync(request, expected, Actor(http), token); return Results.Created($"/api/devices/{device.Id}", device); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapPost("/api/devices/{id}/points", async (string id, HttpContext http, CreatePointRequest request, IConfigurationStore db, CancellationToken token) =>
{
    if (!WriteAllowed(http, apiKey, out var error)) return error!;
    if (!long.TryParse(http.Request.Headers["X-Config-Version"], out var expected)) return Results.BadRequest(new { error = "X-Config-Version header is required." });
    try { var point = await db.AddPointAsync(id, request, expected, Actor(http), token); return Results.Created($"/api/devices/{id}/points/{point.Id}", point); }
    catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
});
app.MapGet("/api/collectors", (ICollectorCoordinator coordinator) => Results.Ok(coordinator.GetStatuses()));
app.MapPost("/api/collectors/{id}/start", async (string id, ICollectorCoordinator coordinator, CancellationToken token) => { try { return Results.Ok(await coordinator.StartAsync(id, token)); } catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); } catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); } });
app.MapPost("/api/collectors/{id}/stop", async (string id, ICollectorCoordinator coordinator, CancellationToken token) => Results.Ok(await coordinator.StopAsync(id, token)));
app.MapGet("/api/mqtt/status", (IMqttOutboxRuntime mqtt) => Results.Ok(mqtt.GetStatus()));
app.MapGet("/api/mqtt/config", (IMqttOutboxRuntime mqtt) => Results.Ok(mqtt.GetConfig()));
app.MapPost("/api/mqtt/test-connection", async (MqttConfigUpdate request, IMqttOutboxRuntime mqtt, CancellationToken token) => Results.Ok(await mqtt.TestConnectionAsync(request, token)));
app.MapPost("/api/console/mqtt/config", (HttpContext http, MqttConfigUpdate request, IMqttOutboxRuntime mqtt) =>
{
    if (!LocalConsoleAllowed(http)) return Results.Forbid();
    return Results.Ok(mqtt.SaveConfig(request));
});
app.MapGet("/api/outbox/summary", (IMqttOutboxRuntime mqtt) => Results.Ok(mqtt.GetSummary()));
app.MapGet("/api/outbox/messages", (string? state, IMqttOutboxRuntime mqtt) => Results.Ok(mqtt.ListMessages(state)));
app.MapPost("/api/outbox/flush", (int? maxBatch, IMqttOutboxRuntime mqtt) => Results.Ok(mqtt.Flush(maxBatch)));
app.MapGet("/api/diagnostics/stream", async (HttpContext http, DiagnosticHub diagnostics, CancellationToken token) =>
{
    if (!http.WebSockets.IsWebSocketRequest) { http.Response.StatusCode = StatusCodes.Status400BadRequest; await http.Response.WriteAsJsonAsync(new { error = "WebSocket upgrade required." }, token); return; }
    using var socket = await http.WebSockets.AcceptWebSocketAsync(); var reader = diagnostics.Subscribe(out var subscriptionId);
    try { await foreach (var item in reader.ReadAllAsync(token)) { var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item)); await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token); } }
    catch (OperationCanceledException) { }
    finally { diagnostics.Unsubscribe(subscriptionId); if (socket.State == WebSocketState.Open) await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); }
});

app.Logger.LogWarning("V0.1 uses the development API key. Configure PlantProfile:ApiKey before any non-development deployment.");
await app.RunAsync();



static IResult ServeConsolePrototype(IHostEnvironment environment)
{
    var path = FindConsolePrototype(environment);
    if (path is null)
    {
        return Results.NotFound(new { error = "Console prototype not found." });
    }

    var html = File.ReadAllText(path, Encoding.UTF8);
    return Results.Content(html, "text/html; charset=utf-8");
}

static string? FindModbusSimulatorScript(IHostEnvironment environment)
{
    var candidates = new[]
    {
        Path.Combine(environment.ContentRootPath, "10_测试脚本", "modbus-simulator.py"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "10_测试脚本", "modbus-simulator.py"))
    };
    return candidates.FirstOrDefault(File.Exists);
}
static string? FindSiemensS7SimulatorScript(IHostEnvironment environment)
{
    var candidates = new[]
    {
        Path.Combine(environment.ContentRootPath, "10_测试脚本", "siemens-s7-simulator.py"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "10_测试脚本", "siemens-s7-simulator.py"))
    };
    return candidates.FirstOrDefault(File.Exists);
}

static string FindPythonExecutable()
{
    var candidates = new[] { "python", "py", "python3" };
    foreach (var candidate in candidates)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = candidate, ArgumentList = { "--version" }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) continue;
            if (process.WaitForExit(1500) && process.ExitCode == 0) return candidate;
        }
        catch { }
    }
    throw new InvalidOperationException("Python executable not found. Please install Python or add it to PATH.");
}
static string? FindConsolePrototype(IHostEnvironment environment)
{
    var candidates = new[]
    {
        Path.Combine(environment.ContentRootPath, "08_桌面控制台", "design", "edge-console-unified.html"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "08_桌面控制台", "design", "edge-console-unified.html"))
    };

    return candidates.FirstOrDefault(File.Exists);
}
static bool LocalConsoleAllowed(HttpContext http)
{
    var remote = http.Connection.RemoteIpAddress;
    if (remote is null || !IPAddress.IsLoopback(remote)) return false;
    var host = http.Request.Host.Host;
    return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
}
static bool TcpPortAcceptsConnection(string host, int port)
{
    try
    {
        using var client = new System.Net.Sockets.TcpClient();
        var task = client.ConnectAsync(host, port);
        return task.Wait(TimeSpan.FromMilliseconds(200)) && client.Connected;
    }
    catch { return false; }
}
static bool WriteAllowed(HttpContext http, string configuredKey, out IResult? error)
{
    if (string.IsNullOrWhiteSpace(configuredKey) || http.Request.Headers["X-Edge-Api-Key"] != configuredKey) { error = Results.Unauthorized(); return false; }
    error = null; return true;
}
static string Actor(HttpContext http) => http.Request.Headers["X-Edge-Actor"].FirstOrDefault() ?? "local-api";

static async Task<ProtocolMethodConfigPointBindingResult> BindProtocolMethodConfigToPointAsync(string id, ProtocolMethodConfigPointBindingRequest request, IConfigurationStore db, IProtocolCatalog catalog, string actor, CancellationToken token)
{
    var config = (await db.ListProtocolMethodConfigsAsync(token)).FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) ?? throw new KeyNotFoundException("Protocol method config not found.");
    var protocol = catalog.Get(config.Protocol);
    var requestHost = string.IsNullOrWhiteSpace(request.Host) ? config.Host : request.Host.Trim();
    var host = string.IsNullOrWhiteSpace(requestHost) ? "127.0.0.1" : requestHost!;
    var port = request.Port ?? config.Port ?? protocol?.DefaultPort ?? 0;
    var deviceCode = NormalizeCode(request.DeviceCode, "DEV_" + config.Protocol);
    var pointCode = NormalizeCode(request.PointCode, config.Method + "_" + config.Address);
    var devices = await db.ListDevicesAsync(token);
    var device = devices.FirstOrDefault(x => string.Equals(x.Code, deviceCode, StringComparison.OrdinalIgnoreCase));
    var deviceCreated = false;
    if (device is null)
    {
        var expected = await db.GetConfigVersionAsync(token);
        device = await db.AddDeviceAsync(new CreateDeviceRequest(deviceCode, string.IsNullOrWhiteSpace(request.DeviceName) ? (protocol?.Name ?? config.Protocol) + " " + host : request.DeviceName.Trim(), config.Protocol, host, port, true), expected, actor, token);
        deviceCreated = true;
    }

    var points = await db.ListPointsAsync(device.Id, token);
    var point = points.FirstOrDefault(x => string.Equals(x.Code, pointCode, StringComparison.OrdinalIgnoreCase));
    var pointCreated = false;
    if (point is null)
    {
        var expected = await db.GetConfigVersionAsync(token);
        point = await db.AddPointAsync(device.Id, new CreatePointRequest(pointCode, config.Address, string.IsNullOrWhiteSpace(config.DataType) ? "String" : config.DataType, request.ScanIntervalMs, request.Unit, request.Scale, request.Offset, request.Enabled), expected, actor, token);
        pointCreated = true;
    }

    return new ProtocolMethodConfigPointBindingResult(config, device, point, deviceCreated, pointCreated);
}
static async Task<(T? Value, IResult? Error)> ReadConsoleJsonAsync<T>(HttpContext http, CancellationToken token) where T : class
{
    try
    {
        var value = await JsonSerializer.DeserializeAsync<T>(http.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web), token);
        if (value is null) return (null, Results.BadRequest(new { error = "请求体不能为空。" }));
        return (value, null);
    }
    catch (JsonException)
    {
        return (null, Results.BadRequest(new { error = "请求体不是有效的 JSON。" }));
    }
}
static IResult CredentialError(Exception ex, ILogger logger)
{
    if (ex is ArgumentException || ex is InvalidOperationException) return Results.BadRequest(new { error = ex.Message });
    if (ex is KeyNotFoundException) return Results.NotFound(new { error = ex.Message });
    if (ex is SecretStoreException) return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    if (ex is OperationCanceledException) return Results.StatusCode(StatusCodes.Status408RequestTimeout);
    logger.LogWarning("凭证接口异常：{Type}", ex.GetType().Name);
    return Results.Json(new { error = "凭证操作失败，请稍后重试。" }, statusCode: StatusCodes.Status500InternalServerError);
}
static string NormalizeCode(string? value, string fallback)
{
    var raw = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    var chars = raw.Select(ch => char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_').ToArray();
    var normalized = new string(chars).Trim('_');
    while (normalized.Contains("__", StringComparison.Ordinal)) normalized = normalized.Replace("__", "_");
    return string.IsNullOrWhiteSpace(normalized) ? "EDGE_ITEM" : normalized;
}



























