using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlantProfile.Agent;

public sealed class RouterDevice
{
    public string Name { get; init; } = "";
    public string HostName { get; init; } = "";
    public string Ip { get; init; } = "";
    public string Mac { get; init; } = "";
    public bool Online { get; init; }
    public string ConnectionType { get; init; } = "";
    public string Band { get; init; } = "";
    public string Layer2Interface { get; init; } = "";
    public long UpRate { get; init; }
    public long DownRate { get; init; }
    public long LinkRate { get; init; }
    public int Rssi { get; init; }
    public string Brands { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string Feature { get; init; } = "";
    public string LastSeen { get; init; } = "";
    public string OfflineAt { get; init; } = "";
    public string OnlineDuration { get; init; } = "";
}

public sealed class RouterSnapshot
{
    public string Model { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string Firmware { get; init; } = "";
    public string HardwareVersion { get; init; } = "";
    public string WanConnectionType { get; init; } = "";
    public string WanAccessType { get; init; } = "";
    public int TotalCount { get; init; }
    public int OfflineCount { get; init; }
    public IReadOnlyList<RouterDevice> OnlineDevices { get; init; } = Array.Empty<RouterDevice>();
    public IReadOnlyList<RouterDevice> OfflineDevices { get; init; } = Array.Empty<RouterDevice>();
    public DateTime FetchedAtUtc { get; init; }
}

public sealed class RouterFetchResult
{
    public bool Configured { get; init; }
    public bool Connected { get; init; }
    public string BaseUrl { get; init; } = "";
    public RouterSnapshot? Snapshot { get; init; }
    public string Warning { get; init; } = "";

    public static RouterFetchResult Ok(string baseUrl, RouterSnapshot snapshot) => new()
    {
        Configured = true,
        Connected = true,
        BaseUrl = baseUrl,
        Snapshot = snapshot
    };

    public static RouterFetchResult Failed(bool configured, string baseUrl, string warning) => new()
    {
        Configured = configured,
        Connected = false,
        BaseUrl = configured ? baseUrl : "",
        Warning = warning
    };
}

/// <summary>
/// 华为路由器只读客户端：SCRAM 登录、Cookie/CSRF 管理、会话缓存与失败退避。
/// 凭据解析优先级：凭证中心（SQLite 元数据 + 系统钥匙串密钥）> 环境变量 PLANTPROFILE_ROUTER_PASSWORD 兜底；
/// 中心存在可用凭证但认证明确失败时不静默回退环境变量，错误与退避在 UI 状态中体现。
/// 所有日志均不输出密码、Cookie、proof、nonce 或 CSRF。
/// </summary>
public sealed class HuaweiRouterClient : IDisposable
{
    private const int RequestTimeoutSeconds = 6;
    private const int SessionCacheSeconds = 600;
    private const int SnapshotCacheSeconds = 3;
    private const int AuthBackoffBaseSeconds = 300;
    private const int GeneralBackoffBaseSeconds = 30;
    private const int MaxBackoffSeconds = 600;

    private readonly CredentialService? _credentials;
    private readonly RouterRuntimeStatus? _runtime;
    private readonly string _envBaseUrl;
    private readonly string _envUsername;
    private readonly string _envPassword;
    private readonly string _envConfigWarning;
    private readonly bool _envConfigured;

    private string _baseUrl = "";
    private string _username = "";
    private string _password = "";
    private string _configWarning = "";
    private bool _configured;
    private string _activeSource = "none";
    private string _activeCredentialId = "";
    private string _activeCredentialName = "";
    private string _activeFingerprint = "";
    private bool _unconfiguredLogged;

    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string _csrfParam = "";
    private string _csrfToken = "";
    private DateTime _sessionValidUntilUtc = DateTime.MinValue;
    private DateTime _backoffUntilUtc = DateTime.MinValue;
    private int _consecutiveFailures;
    private string _lastWarning = "";
    private RouterSnapshot? _cachedSnapshot;
    private DateTime _cachedAtUtc = DateTime.MinValue;

    public bool Configured => _configured;
    public string BaseUrl => _configured ? _baseUrl : "";

    public HuaweiRouterClient(CredentialService credentials, RouterRuntimeStatus runtime)
    {
        _credentials = credentials;
        _runtime = runtime;
        _envPassword = Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_PASSWORD") ?? "";
        var configuredUrl = (Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_URL") ?? "").Trim().TrimEnd('/');
        var configuredUser = (Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_USERNAME") ?? "").Trim();
        _envUsername = configuredUser.Length > 0 ? configuredUser : "admin";
        _envBaseUrl = configuredUrl.Length > 0 ? configuredUrl : "http://192.168.3.1";
        _envConfigWarning = "";
        _envConfigured = _envPassword.Length > 0;
        if (_envConfigured && (!Uri.TryCreate(_envBaseUrl, UriKind.Absolute, out var envUri) || (envUri.Scheme != Uri.UriSchemeHttp && envUri.Scheme != Uri.UriSchemeHttps)))
        {
            _envConfigWarning = "PLANTPROFILE_ROUTER_URL 配置无效";
            _envConfigured = false;
        }
        _http = CreateHttpClient(_cookies);

        // 初始先采用环境变量配置；首次 GetSnapshotAsync 起按「凭证中心优先」覆盖。
        _configured = _envConfigured;
        _baseUrl = _envBaseUrl;
        _username = _envUsername;
        _password = _envConfigured ? _envPassword : "";
        _activeSource = _envConfigured ? "environment" : "none";
        _configWarning = _envConfigWarning;
    }

    private HuaweiRouterClient(string baseUrl, string username, string password)
    {
        _envPassword = "";
        _envUsername = username;
        _envBaseUrl = baseUrl;
        _envConfigWarning = "";
        _envConfigured = password.Length > 0;
        _http = CreateHttpClient(_cookies);
        _baseUrl = baseUrl;
        _username = username;
        _password = password;
        _configWarning = "";
        _configured = password.Length > 0 && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        if (!_configured) _configWarning = "路由器探测地址或密码无效";
        _activeSource = "probe";
    }

    /// <summary>供凭证测试使用的一次性探测客户端（独立 Cookie/会话，不影响主采集会话）。</summary>
    public static HuaweiRouterClient CreateForProbe(string baseUrl, string username, string password)
        => new(baseUrl, username, password);

    private static HttpClient CreateHttpClient(CookieContainer cookies)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PlantProfileAgent/0.1 (readonly router probe)");
        return http;
    }

    public async Task<RouterFetchResult> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        // 每次刷新/重建会话前先解析凭证中心；仅当凭证中心没有已启用且匹配的凭证时才回退环境变量。
        string resolutionError = "";
        if (_credentials is not null)
        {
            try
            {
                resolutionError = await ResolveConfigAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return RouterFetchResult.Failed(_configured, _baseUrl, "采集已取消");
            }
            catch
            {
                resolutionError = "凭证中心读取失败";
            }
        }

        if (!_configured)
        {
            var message = _configWarning.Length > 0 ? _configWarning : "未配置华为路由器只读凭据（凭证中心或环境变量 PLANTPROFILE_ROUTER_PASSWORD）";
            _runtime?.Update("none", false, false, "", "", message, null);
            if (!_unconfiguredLogged)
            {
                _unconfiguredLogged = true;
                Console.WriteLine("[router] " + message + "，跳过华为路由器只读采集，仅使用 ARP 拓扑。");
            }
            return RouterFetchResult.Failed(false, "", message);
        }

        var entered = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
        }
        catch (OperationCanceledException)
        {
            return RouterFetchResult.Failed(true, _baseUrl, "采集已取消");
        }

        try
        {
            var now = DateTime.UtcNow;
            if (resolutionError.Length > 0)
            {
                if (now < _backoffUntilUtc)
                {
                    return RouterFetchResult.Failed(true, _baseUrl, _lastWarning.Length > 0 ? _lastWarning : resolutionError);
                }
                return await RecordFailureAsync(resolutionError, authFailure: true, resetSession: false, cancellationToken).ConfigureAwait(false);
            }
            if (_cachedSnapshot is not null && (now - _cachedAtUtc).TotalSeconds < SnapshotCacheSeconds)
            {
                return RouterFetchResult.Ok(_baseUrl, _cachedSnapshot);
            }
            if (now < _backoffUntilUtc)
            {
                return RouterFetchResult.Failed(true, _baseUrl, _lastWarning.Length > 0 ? _lastWarning : "路由器暂不可用，等待退避后重试");
            }

            try
            {
                var snapshot = await FetchWithSessionAsync(cancellationToken).ConfigureAwait(false);
                _consecutiveFailures = 0;
                _lastWarning = "";
                _backoffUntilUtc = DateTime.MinValue;
                _cachedSnapshot = snapshot;
                _cachedAtUtc = DateTime.UtcNow;
                await OnSessionSuccessAsync(cancellationToken).ConfigureAwait(false);
                return RouterFetchResult.Ok(_baseUrl, snapshot);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return await RecordFailureAsync("请求超时", authFailure: false, resetSession: false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return RouterFetchResult.Failed(true, _baseUrl, "采集已取消");
            }
            catch (RouterAuthException ex)
            {
                return await RecordFailureAsync(ex.Message, authFailure: true, resetSession: true, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionExpiredException)
            {
                return await RecordFailureAsync("路由器会话失效", authFailure: true, resetSession: true, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                return await RecordFailureAsync("无法连接路由器（网络不可达或拒绝连接）", authFailure: false, resetSession: false, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return await RecordFailureAsync("路由器响应不是有效的 JSON", authFailure: false, resetSession: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await RecordFailureAsync("路由器采集异常：" + ex.GetType().Name, authFailure: false, resetSession: false, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    private async Task<string> ResolveConfigAsync(CancellationToken ct)
    {
        var resolution = await _credentials!.ResolveRouterCredentialAsync(_envBaseUrl, ct).ConfigureAwait(false);
        if (resolution.HasManaged)
        {
            var fingerprint = "credential|" + resolution.CredentialId + "|" + resolution.BaseUrl + "|" + resolution.Username + "|" + resolution.UpdatedAtUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            if (!string.Equals(fingerprint, _activeFingerprint, StringComparison.Ordinal))
            {
                ResetSessionState();
                _activeFingerprint = fingerprint;
            }
            _configured = true;
            _baseUrl = resolution.BaseUrl;
            _username = resolution.Username;
            _activeSource = "credential";
            _activeCredentialId = resolution.CredentialId;
            _activeCredentialName = resolution.CredentialName;
            _configWarning = "";
            if (resolution.Error.Length > 0)
            {
                _password = "";
                return resolution.Error;
            }
            _password = resolution.Password;
            return "";
        }

        const string envFingerprint = "environment";
        if (!string.Equals(envFingerprint, _activeFingerprint, StringComparison.Ordinal))
        {
            ResetSessionState();
            _activeFingerprint = envFingerprint;
        }
        _activeSource = _envConfigured ? "environment" : "none";
        _activeCredentialId = "";
        _activeCredentialName = "";
        _configured = _envConfigured;
        _baseUrl = _envBaseUrl;
        _username = _envUsername;
        _password = _envConfigured ? _envPassword : "";
        _configWarning = _envConfigWarning;
        return "";
    }

    private void ResetSessionState()
    {
        _sessionValidUntilUtc = DateTime.MinValue;
        _backoffUntilUtc = DateTime.MinValue;
        _consecutiveFailures = 0;
        _lastWarning = "";
        _cachedSnapshot = null;
        _cachedAtUtc = DateTime.MinValue;
        _csrfParam = "";
        _csrfToken = "";
        ClearCookies();
    }

    private async Task OnSessionSuccessAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        _runtime?.Update(_activeSource, true, true, _activeCredentialId, _activeCredentialName, "", now);
        if (_credentials is not null && _activeSource == "credential" && _activeCredentialId.Length > 0)
        {
            await _credentials.RecordSessionResultAsync(_activeCredentialId, true, "", ct).ConfigureAwait(false);
        }
    }

    private async Task<RouterFetchResult> RecordFailureAsync(string message, bool authFailure, bool resetSession, CancellationToken ct)
    {
        if (resetSession)
        {
            _sessionValidUntilUtc = DateTime.MinValue;
            ClearCookies();
        }
        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 12);
        var baseSeconds = authFailure ? AuthBackoffBaseSeconds : GeneralBackoffBaseSeconds;
        var multiplier = 1 << Math.Min(_consecutiveFailures - 1, 4);
        var seconds = Math.Min(baseSeconds * multiplier, MaxBackoffSeconds);
        _backoffUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
        _lastWarning = message;
        Console.WriteLine("[router] " + message + "，已退避 " + seconds.ToString(CultureInfo.InvariantCulture) + " 秒后再尝试。");
        _runtime?.Update(_activeSource, true, false, _activeCredentialId, _activeCredentialName, message, _runtime.Current().LastVerifiedAtUtc);
        if (_credentials is not null && _activeSource == "credential" && _activeCredentialId.Length > 0)
        {
            try
            {
                await _credentials.RecordSessionResultAsync(_activeCredentialId, false, message, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        return RouterFetchResult.Failed(true, _baseUrl, message);
    }

    private async Task<RouterSnapshot> FetchWithSessionAsync(CancellationToken ct)
    {
        if (_sessionValidUntilUtc <= DateTime.UtcNow)
        {
            await LoginAsync(ct).ConfigureAwait(false);
        }
        try
        {
            return await FetchDataAsync(ct).ConfigureAwait(false);
        }
        catch (SessionExpiredException)
        {
            _sessionValidUntilUtc = DateTime.MinValue;
            await LoginAsync(ct).ConfigureAwait(false);
            try
            {
                return await FetchDataAsync(ct).ConfigureAwait(false);
            }
            catch (SessionExpiredException)
            {
                throw new RouterAuthException("重新登录后仍无法读取路由器设备列表");
            }
        }
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        ClearCookies();
        _csrfParam = "";
        _csrfToken = "";

        var (indexStatus, indexBody) = await SendAsync(HttpMethod.Get, "/html/index.html", null, ct).ConfigureAwait(false);
        var indexCode = (int)indexStatus;
        if (indexCode < 200 || indexCode >= 300)
        {
            throw new RouterAuthException("无法打开路由器登录页面（HTTP " + indexCode.ToString(CultureInfo.InvariantCulture) + "）");
        }
        var csrfParam = ExtractMetaContent(indexBody, "csrf_param");
        var csrfToken = ExtractMetaContent(indexBody, "csrf_token");
        if (csrfParam.Length == 0 || csrfToken.Length == 0)
        {
            throw new RouterAuthException("路由器登录页面未返回 CSRF 令牌");
        }

        var firstNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var noncePayload = new Dictionary<string, object?>
        {
            ["data"] = new Dictionary<string, object?> { ["username"] = _username, ["firstnonce"] = firstNonce },
            ["csrf"] = new Dictionary<string, object?> { ["csrf_param"] = csrfParam, ["csrf_token"] = csrfToken }
        };
        var (nonceStatus, nonceBody) = await SendAsync(HttpMethod.Post, "/api/system/user_login_nonce", noncePayload, ct).ConfigureAwait(false);
        var nonceCode = (int)nonceStatus;
        if (nonceCode < 200 || nonceCode >= 300)
        {
            throw new RouterAuthException("登录 nonce 请求失败（HTTP " + nonceCode.ToString(CultureInfo.InvariantCulture) + "）");
        }

        using var nonceDoc = ParseJson(nonceBody);
        var nonceRoot = nonceDoc.RootElement;
        if (nonceRoot.ValueKind != JsonValueKind.Object)
        {
            throw new RouterAuthException("登录 nonce 响应格式异常");
        }
        UpdateCsrfFrom(nonceRoot, ref csrfParam, ref csrfToken);
        if (!IsSuccessResponse(nonceRoot, out var nonceErr, out _))
        {
            throw new RouterAuthException("登录 nonce 被拒绝（err=" + nonceErr.ToString(CultureInfo.InvariantCulture) + "）");
        }

        var saltHex = ReadString(nonceRoot, "salt");
        var iterations = (int)Math.Min(ReadLong(nonceRoot, "iterations"), 1_000_000);
        var serverNonce = ReadString(nonceRoot, "servernonce");
        if (saltHex.Length == 0 || serverNonce.Length == 0 || iterations <= 0)
        {
            throw new RouterAuthException("登录 nonce 响应缺少必要字段");
        }
        byte[] salt;
        try
        {
            salt = Convert.FromHexString(saltHex);
        }
        catch (FormatException)
        {
            throw new RouterAuthException("登录 salt 格式无效");
        }

        // 华为 SCRAMJS v1.0.1 使用 CryptoJS.HmacSHA256(message, key) 的参数顺序：
        // clientKey = HMAC(key="Client Key", msg=saltedPassword)，AuthMessage = firstnonce + "," + servernonce + "," + servernonce。
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(_password), salt, iterations, HashAlgorithmName.SHA256, 32);
        var clientKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes("Client Key"), salted);
        var serverKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes("Server Key"), salted);
        var storedKey = SHA256.HashData(clientKey);
        var authMessage = firstNonce + "," + serverNonce + "," + serverNonce;
        var authMessageBytes = Encoding.UTF8.GetBytes(authMessage);
        var clientSignature = HMACSHA256.HashData(authMessageBytes, storedKey);
        var proofBytes = new byte[clientKey.Length];
        for (var i = 0; i < proofBytes.Length; i++)
        {
            proofBytes[i] = (byte)(clientKey[i] ^ clientSignature[i]);
        }
        var clientProof = Convert.ToHexString(proofBytes).ToLowerInvariant();
        var expectedServerSignature = Convert.ToHexString(HMACSHA256.HashData(authMessageBytes, serverKey)).ToLowerInvariant();

        var proofPayload = new Dictionary<string, object?>
        {
            ["data"] = new Dictionary<string, object?> { ["clientproof"] = clientProof, ["finalnonce"] = serverNonce },
            ["csrf"] = new Dictionary<string, object?> { ["csrf_param"] = csrfParam, ["csrf_token"] = csrfToken }
        };
        var (proofStatus, proofBody) = await SendAsync(HttpMethod.Post, "/api/system/user_login_proof", proofPayload, ct).ConfigureAwait(false);
        var proofCode = (int)proofStatus;
        if (proofCode < 200 || proofCode >= 300)
        {
            throw new RouterAuthException("登录 proof 请求失败（HTTP " + proofCode.ToString(CultureInfo.InvariantCulture) + "）");
        }

        using var proofDoc = ParseJson(proofBody);
        var proofRoot = proofDoc.RootElement;
        if (proofRoot.ValueKind != JsonValueKind.Object)
        {
            throw new RouterAuthException("登录 proof 响应格式异常");
        }
        UpdateCsrfFrom(proofRoot, ref csrfParam, ref csrfToken);
        if (!IsSuccessResponse(proofRoot, out _, out var category))
        {
            var detail = category.Length > 0 ? "（" + category + "）" : "";
            var count = ReadLong(proofRoot, "count");
            var maxFail = ReadLong(proofRoot, "maxfailtimes");
            if (maxFail > 0)
            {
                detail += "，已失败 " + count.ToString(CultureInfo.InvariantCulture) + "/" + maxFail.ToString(CultureInfo.InvariantCulture) + " 次";
            }
            throw new RouterAuthException("登录验证未通过" + detail);
        }
        var serverSignature = ReadString(proofRoot, "serversignature");
        if (serverSignature.Length > 0 && !FixedTimeEqualsHex(serverSignature, expectedServerSignature))
        {
            throw new RouterAuthException("路由器服务端签名校验失败");
        }

        _csrfParam = csrfParam;
        _csrfToken = csrfToken;
        _sessionValidUntilUtc = DateTime.UtcNow.AddSeconds(SessionCacheSeconds);
        Console.WriteLine("[router] 华为路由器只读登录成功：" + _baseUrl);
    }

    private async Task<RouterSnapshot> FetchDataAsync(CancellationToken ct)
    {
        using var hostDoc = await GetJsonAsync("/api/system/HostInfo", ct).ConfigureAwait(false);
        var allDevices = ParseHostInfo(hostDoc.RootElement);
        var online = allDevices
            .Where(d => d.Online)
            .OrderBy(d => IpSort(d.Ip))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var offline = allDevices
            .Where(d => !d.Online)
            .OrderBy(d => IpSort(d.Ip))
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var offlineCount = offline.Count;

        var model = "";
        var friendly = "";
        var firmware = "";
        var hardware = "";
        var wanType = "";
        var wanAccess = "";
        try
        {
            using var devDoc = await GetJsonAsync("/api/system/deviceinfo", ct).ConfigureAwait(false);
            if (devDoc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = devDoc.RootElement;
                var hasCust = TryGetProperty(root, out var cust, "custinfo");
                model = FirstNonEmpty(
                    hasCust ? ReadString(cust, "CustZHFriendlyName") : "",
                    ReadString(root, "FriendlyName"),
                    hasCust ? ReadString(cust, "CustENFriendlyName") : "",
                    ReadString(root, "DeviceName"));
                friendly = FirstNonEmpty(ReadString(root, "FriendlyName"), ReadString(root, "DeviceName"));
                firmware = FirstNonEmpty(ReadString(root, "SoftwareVersion"), ReadString(root, "FirmwareVersion"));
                hardware = ReadString(root, "HardwareVersion");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // deviceinfo 为可选补充信息，失败不影响设备列表。
        }
        try
        {
            using var wanDoc = await GetJsonAsync("/api/ntwk/wan?type=active", ct).ConfigureAwait(false);
            if (wanDoc.RootElement.ValueKind == JsonValueKind.Object)
            {
                wanType = FirstNonEmpty(ReadString(wanDoc.RootElement, "ConnectionType"), ReadString(wanDoc.RootElement, "AccessType"));
                wanAccess = ReadString(wanDoc.RootElement, "AccessType");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // WAN 信息为可选补充信息。
        }

        return new RouterSnapshot
        {
            Model = model,
            FriendlyName = friendly,
            Firmware = firmware,
            HardwareVersion = hardware,
            WanConnectionType = wanType,
            WanAccessType = wanAccess,
            TotalCount = allDevices.Count,
            OfflineCount = offlineCount,
            OnlineDevices = online,
            OfflineDevices = offline,
            FetchedAtUtc = DateTime.UtcNow
        };
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        var code = (int)status;
        if (status == HttpStatusCode.Unauthorized || status == HttpStatusCode.Forbidden || status == HttpStatusCode.NotFound ||
            status == HttpStatusCode.Found || status == HttpStatusCode.MovedPermanently)
        {
            throw new SessionExpiredException();
        }
        if (code < 200 || code >= 300)
        {
            throw new RouterHttpException("路由器接口返回 HTTP " + code.ToString(CultureInfo.InvariantCulture));
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new SessionExpiredException();
        }
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new SessionExpiredException();
        }
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path, object? jsonBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + path);
        if (jsonBody is not null)
        {
            var json = JsonSerializer.Serialize(jsonBody);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        request.Headers.TryAddWithoutValidation("_ResponseFormat", "JSON");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    private static List<RouterDevice> ParseHostInfo(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            if (root.ValueKind == JsonValueKind.Object && ReadLong(root, "err", "errcode") != 0)
            {
                throw new SessionExpiredException();
            }
            throw new RouterHttpException("HostInfo 响应不是设备数组");
        }

        var list = new List<RouterDevice>();
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in root.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var mac = NormalizeMac(ReadString(el, "MACAddress", "MacAddress", "MAC", "Mac"));
            var ip = ReadString(el, "IPAddress", "IpAddress", "IP", "Ip", "IPv4Address");
            var hostName = ReadString(el, "HostName", "Hostname", "Host");
            var actualName = ReadString(el, "ActualName", "Name", "CustomName");
            var name = FirstNonEmpty(actualName, hostName, mac.Length > 0 ? mac.Replace(':', '-') : ip);
            var active = ReadBool(el, "Active", "Online", "IsActive", "IsOnline");
            var active46 = ReadBool(el, "Active46", "Active4", "Active5");
            var online = active ?? active46 ?? true;
            if (active == true) online = true;
            var ifaceType = ReadString(el, "InterfaceType", "ConnectionType", "AccessType", "LinkType");
            var frequency = ReadString(el, "Frequency", "Band", "Freq");
            var layer2 = ReadString(el, "Layer2Interface", "Layer2", "Interface", "SSID");
            var rssiRaw = ReadLong(el, "rssi", "Rssi", "RSSI", "SignalStrength");
            var device = new RouterDevice
            {
                Name = name,
                HostName = hostName,
                Ip = ip,
                Mac = mac,
                Online = online,
                ConnectionType = NormalizeConnectionType(ifaceType, frequency, layer2),
                Band = FirstNonEmpty(frequency, ifaceType),
                Layer2Interface = layer2,
                UpRate = ReadLong(el, "UpRate", "UploadRate", "UpSpeed"),
                DownRate = ReadLong(el, "DownRate", "DownloadRate", "DownSpeed"),
                LinkRate = ReadLong(el, "rate", "Rate", "LinkRate", "MaxRate"),
                Rssi = (int)Math.Clamp(rssiRaw, 0, 100000),
                Brands = ReadString(el, "DevBrands", "Brands", "Brand"),
                Vendor = ReadString(el, "VendorClassID", "Vendor"),
                Feature = ReadString(el, "Feature"),
                LastSeen = FirstNonEmpty(ReadString(el, "LastSeen", "LastSeenTime", "LastActiveTime", "LastTime", "ActiveTime"), online ? "" : ReadString(el, "Time")),
                OfflineAt = ReadString(el, "OfflineTime", "OfflineAt", "LastOfflineTime", "DisconnectTime", "DropTime"),
                OnlineDuration = ReadString(el, "OnlineDuration", "OnlineTime", "ConnectTime", "UpTime", "Duration")
            };
            var key = device.Mac.Length > 0 ? device.Mac : device.Ip;
            if (key.Length > 0 && indexByKey.TryGetValue(key, out var existingIndex))
            {
                if (!list[existingIndex].Online && device.Online) list[existingIndex] = device;
                continue;
            }
            if (key.Length > 0) indexByKey[key] = list.Count;
            list.Add(device);
        }
        return list;
    }

    private static string NormalizeConnectionType(string ifaceType, string frequency, string layer2)
    {
        var raw = FirstNonEmpty(ifaceType, frequency);
        var combined = (ifaceType + " " + frequency + " " + layer2).ToLowerInvariant();
        if (combined.Contains("5g", StringComparison.Ordinal)) return "5GHz";
        if (combined.Contains("2.4", StringComparison.Ordinal) || combined.Contains("2g", StringComparison.Ordinal)) return "2.4GHz";
        if (combined.Contains("lan", StringComparison.Ordinal) || combined.Contains("eth", StringComparison.Ordinal) || combined.Contains("wired", StringComparison.Ordinal)) return "有线";
        return raw.Length > 0 ? raw : "未知";
    }

    private static string NormalizeMac(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var raw = value.Trim();
        var parts = raw.Split(new[] { ':', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && parts[0].Length == 12)
        {
            var compact = parts[0];
            var chars = new string[6];
            for (var i = 0; i < 6; i++) chars[i] = compact.Substring(i * 2, 2).ToLowerInvariant();
            return string.Join(":", chars);
        }
        if (parts.Length != 6) return raw.ToLowerInvariant();
        var bytes = new string[6];
        for (var i = 0; i < 6; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0 || part.Length > 2) return raw.ToLowerInvariant();
            if (!byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return raw.ToLowerInvariant();
            bytes[i] = b.ToString("x2", CultureInfo.InvariantCulture);
        }
        return string.Join(":", bytes);
    }

    private static string ExtractMetaContent(string html, string name)
    {
        if (string.IsNullOrEmpty(html)) return "";
        foreach (Match match in Regex.Matches(html, "<meta\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var tag = match.Value;
            if (!Regex.IsMatch(tag, "name\\s*=\\s*[\"']" + Regex.Escape(name) + "[\"']", RegexOptions.IgnoreCase)) continue;
            var content = Regex.Match(tag, "content\\s*=\\s*[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase);
            if (content.Success) return content.Groups[1].Value.Trim();
        }
        return "";
    }

    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new RouterAuthException("路由器响应格式异常");
        }
    }

    private static bool IsSuccessResponse(JsonElement root, out long errCode, out string category)
    {
        errCode = ReadLong(root, "err");
        var errcode = ReadLong(root, "errcode");
        if (errCode == 0 && errcode != 0) errCode = errcode;
        category = ReadString(root, "errorCategory");
        return errCode == 0;
    }

    private static void UpdateCsrfFrom(JsonElement root, ref string csrfParam, ref string csrfToken)
    {
        var p = ReadString(root, "csrf_param");
        var t = ReadString(root, "csrf_token");
        if (p.Length > 0) csrfParam = p;
        if (t.Length > 0) csrfToken = t;
    }

    private static bool FixedTimeEqualsHex(string a, string b)
    {
        var x = Encoding.ASCII.GetBytes(a.Trim().ToLowerInvariant());
        var y = Encoding.ASCII.GetBytes(b.Trim().ToLowerInvariant());
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }

    private static bool TryGetProperty(JsonElement obj, out JsonElement value, params string[] names)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        return false;
    }

    private static string ReadString(JsonElement obj, params string[] names)
    {
        if (!TryGetProperty(obj, out var value, names)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => (value.GetString() ?? "").Trim(),
            JsonValueKind.Number => value.GetRawText().Trim(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static long ReadLong(JsonElement obj, params string[] names)
    {
        if (!TryGetProperty(obj, out var value, names)) return 0;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var l)) return l;
            if (value.TryGetDouble(out var d)) return (long)Math.Round(d);
            return 0;
        }
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return 0;
    }

    private static bool? ReadBool(JsonElement obj, params string[] names)
    {
        if (!TryGetProperty(obj, out var value, names)) return null;
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i)) return i != 0;
        if (value.ValueKind == JsonValueKind.String)
        {
            var s = (value.GetString() ?? "").Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "online") return true;
            if (s == "false" || s == "0" || s == "offline") return false;
        }
        return null;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return "";
    }

    private static long IpSort(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address)) return long.MaxValue;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return long.MaxValue;
        return ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
    }

    private void ClearCookies()
    {
        try
        {
            var uri = new Uri(_baseUrl);
            foreach (Cookie cookie in _cookies.GetCookies(uri))
            {
                cookie.Expired = true;
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }

    private sealed class RouterAuthException : Exception
    {
        public RouterAuthException(string message) : base(message)
        {
        }
    }

    private sealed class SessionExpiredException : Exception
    {
    }

    private sealed class RouterHttpException : Exception
    {
        public RouterHttpException(string message) : base(message)
        {
        }
    }
}
