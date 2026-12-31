using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PlantProfile.Contracts;
using PlantProfile.Infrastructure;

namespace PlantProfile.Agent;

/// <summary>
/// 路由器会话解析结果：HasManaged=true 表示凭证中心存在已启用且匹配的华为路由器凭证（优先于环境变量）。
/// </summary>
public sealed record RouterCredentialResolution(bool HasManaged, string CredentialId, string CredentialName, string BaseUrl, string Username, string Password, DateTime UpdatedAtUtc, string Error);

public sealed record RouterSessionState(string Source, string CredentialId, string CredentialName, bool Configured, bool Connected, string LastWarning, DateTime? LastVerifiedAtUtc, DateTime? LastAttemptAtUtc)
{
    public RouterSessionInfo ToInfo() => new(Source, CredentialId, CredentialName, Configured, Connected, LastWarning, LastVerifiedAtUtc);
}

/// <summary>
/// 华为路由器客户端与凭证中心共享的运行时状态（不包含任何密钥）。
/// </summary>
public sealed class RouterRuntimeStatus
{
    private readonly object _gate = new();
    private string _source = "none";
    private string _credentialId = "";
    private string _credentialName = "";
    private bool _configured;
    private bool _connected;
    private string _lastWarning = "";
    private DateTime? _lastVerifiedAtUtc;
    private DateTime? _lastAttemptAtUtc;

    public void Update(string source, bool configured, bool connected, string credentialId, string credentialName, string warning, DateTime? lastVerifiedAtUtc)
    {
        lock (_gate)
        {
            _source = string.IsNullOrWhiteSpace(source) ? "none" : source;
            _configured = configured;
            _connected = connected;
            _credentialId = credentialId ?? "";
            _credentialName = credentialName ?? "";
            _lastWarning = warning ?? "";
            _lastVerifiedAtUtc = lastVerifiedAtUtc;
            _lastAttemptAtUtc = DateTime.UtcNow;
        }
    }

    public RouterSessionState Current()
    {
        lock (_gate)
        {
            return new RouterSessionState(_source, _credentialId, _credentialName, _configured, _connected, _lastWarning, _lastVerifiedAtUtc, _lastAttemptAtUtc);
        }
    }
}

/// <summary>
/// 统一「凭证与授权」服务：SQLite 只存元数据与引用，密钥经 ISecretStore 写入系统钥匙串。
/// 当前控制台无登录体系：所有调用入口在 Program.cs 中沿用 loopback-only 限制，后续接入「平台与账号」权限。
/// 任何 DTO/日志/异常信息均不包含 secret/password/cookie/proof。
/// </summary>
public sealed class CredentialService
{
    public const string EnvCredentialId = "env-huawei-router";
    public const string SecretKeychain = "keychain";
    public const string SecretEnvironment = "environment";

    public static readonly IReadOnlyList<CredentialResourceType> ResourceTypes = new[]
    {
        new CredentialResourceType("huawei-router", "华为路由器", 80, true, "SCRAM 登录 + 只读探测验证"),
        new CredentialResourceType("ssh", "SSH 服务器", 22, false, "仅端口可达探测，登录适配后续支持"),
        new CredentialResourceType("snmp", "SNMP 设备", 161, false, "仅端口可达探测，登录适配后续支持"),
        new CredentialResourceType("ipmi", "IPMI / BMC", 623, false, "仅端口可达探测，登录适配后续支持"),
        new CredentialResourceType("http-basic", "HTTP Basic", 80, false, "仅端口可达探测，登录适配后续支持")
    };

    private static readonly string[] RoutePaths = { "/sbin/route", "/usr/sbin/route", "route" };

    private readonly SqliteStore _store;
    private readonly ISecretStore _secrets;
    private readonly RouterRuntimeStatus _runtime;
    private readonly string _envPassword;
    private readonly string _envBaseUrl;
    private readonly string _envUsername;
    private readonly bool _envConfigured;

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, (DateTime UpdatedAtUtc, string? Password, string Error, DateTime CachedAtUtc)> _secretCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime AtUtc, string Status, string Error)> _verificationThrottle = new(StringComparer.Ordinal);
    private string _gatewayIp = "";
    private DateTime _gatewayIpAtUtc = DateTime.MinValue;
    private (DateTime AtUtc, bool Ok, string Error)? _envProbe;

    public CredentialService(SqliteStore store, ISecretStore secrets, RouterRuntimeStatus runtime)
    {
        _store = store;
        _secrets = secrets;
        _runtime = runtime;
        _envPassword = Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_PASSWORD") ?? "";
        var configuredUrl = (Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_URL") ?? "").Trim().TrimEnd('/');
        var configuredUser = (Environment.GetEnvironmentVariable("PLANTPROFILE_ROUTER_USERNAME") ?? "").Trim();
        _envUsername = configuredUser.Length > 0 ? configuredUser : "admin";
        _envBaseUrl = configuredUrl.Length > 0 ? configuredUrl : "http://192.168.3.1";
        _envConfigured = _envPassword.Length > 0
            && Uri.TryCreate(_envBaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        if (!_envConfigured) _envPassword = "";
    }

    public bool EnvConfigured => _envConfigured;

    public static bool IsEnvCredential(string? id) => string.Equals((id ?? "").Trim(), EnvCredentialId, StringComparison.OrdinalIgnoreCase);

    public static bool IsSupportedResourceType(string? code) => ResourceTypes.Any(t => string.Equals(t.Code, (code ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    public static int DefaultPortFor(string resourceType) => ResourceTypes.FirstOrDefault(t => string.Equals(t.Code, resourceType, StringComparison.OrdinalIgnoreCase))?.DefaultPort ?? 80;

    public static string DefaultCapabilityFor(string resourceType) => (resourceType ?? "").Trim().ToLowerInvariant() switch
    {
        "huawei-router" => "router-admin",
        "ssh" => "ssh-admin",
        "snmp" => "snmp-read",
        "ipmi" => "ipmi-admin",
        "http-basic" => "http-basic",
        _ => "admin"
    };

    public static string BuildBaseUrl(string host, int port)
    {
        var value = (host ?? "").Trim().TrimEnd('/');
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return value;
        return "http://" + value + (port > 0 ? ":" + port.ToString(CultureInfo.InvariantCulture) : "");
    }

    public static string ExtractHost(string hostOrUrl)
    {
        var value = (hostOrUrl ?? "").Trim().TrimEnd('/');
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) return uri.Host;
        return value;
    }

    public async Task<CredentialListResponse> ListAsync(CancellationToken cancellationToken)
    {
        var credentials = await _store.ListManagedCredentialsAsync(cancellationToken);
        var bindings = await _store.ListAssetCredentialBindingsAsync(cancellationToken);
        var items = credentials.Select(c => BuildView(c, bindings)).ToList();
        if (_envConfigured) items.Insert(0, BuildEnvView());
        var stats = new CredentialStats(
            items.Count,
            items.Count(i => i.Enabled),
            items.Count(i => i.Enabled && i.Status == "authorized"),
            items.Count(i => i.Enabled && i.Status == "failed"),
            items.Count(i => i.Enabled && i.Status == "unverified"),
            bindings.Select(b => b.AssetKey).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            _envConfigured);
        var bindingViews = bindings
            .Select(b => new CredentialBindingView(b.AssetKey, b.CredentialId, b.Capability, b.CreatedAtUtc))
            .ToList();
        return new CredentialListResponse(items, bindingViews, stats, ResourceTypes, _runtime.Current().ToInfo());
    }

    public async Task<CredentialView> GetViewAsync(string id, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id))
        {
            if (!_envConfigured) throw new KeyNotFoundException("环境变量兜底凭证未配置。");
            return BuildEnvView();
        }
        var credential = await _store.GetManagedCredentialAsync((id ?? "").Trim(), cancellationToken) ?? throw new KeyNotFoundException("未找到凭证。");
        return await BuildViewAsync(credential, cancellationToken);
    }

    public async Task<CredentialView> CreateAsync(CredentialCreateRequest request, CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentException("请求体不能为空。");
        var name = (request.Name ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("名称不能为空。");
        if (name.Length > 80) throw new ArgumentException("名称长度不能超过 80 个字符。");
        var resourceType = NormalizeResourceType(request.ResourceType);
        var host = NormalizeHost(request.Host);
        var port = NormalizePort(request.Port, resourceType);
        var username = (request.Username ?? "").Trim();
        if (username.Length > 80) throw new ArgumentException("用户名长度不能超过 80 个字符。");
        if (resourceType == "huawei-router" && username.Length == 0) throw new ArgumentException("华为路由器凭证需要填写用户名。");
        var notes = (request.Notes ?? "").Trim();
        if (notes.Length > 500) throw new ArgumentException("备注长度不能超过 500 个字符。");
        var password = request.Password ?? "";
        if (password.Length > 512) throw new ArgumentException("密码长度超出限制。");
        if (resourceType == "huawei-router" && password.Length == 0) throw new ArgumentException("华为路由器凭证需要填写密码（仅保存到系统钥匙串）。");
        var enabled = request.Enabled ?? true;

        var id = "cred-" + Guid.NewGuid().ToString("N")[..12];
        if (password.Length > 0) await _secrets.SetSecretAsync(id, password, cancellationToken).ConfigureAwait(false);

        (string AssetKey, string Capability)? binding = null;
        var assetKey = (request.AssetKey ?? "").Trim();
        if (assetKey.Length > 0)
        {
            ValidateAssetKey(assetKey);
            binding = (assetKey, NormalizeCapability(request.Capability, resourceType));
        }

        var now = DateTime.UtcNow;
        var credential = new ManagedCredential(id, name, resourceType, host, port, username, SecretKeychain, id, enabled, "unverified", null, "", notes, now, now);
        try
        {
            await _store.InsertManagedCredentialAsync(credential, binding, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 元数据写入失败时清理刚写入的钥匙串条目，避免孤儿密钥。
            try { await _secrets.DeleteSecretAsync(id, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        return await BuildViewAsync(credential, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CredentialView> UpdateAsync(string id, CredentialUpdateRequest request, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id)) throw new ArgumentException("环境变量兜底凭证为只读，不可修改。");
        if (request is null) throw new ArgumentException("请求体不能为空。");
        var existing = await _store.GetManagedCredentialAsync((id ?? "").Trim(), cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException("未找到凭证。");

        var name = request.Name is null ? existing.Name : (request.Name ?? "").Trim();
        if (name.Length == 0) throw new ArgumentException("名称不能为空。");
        if (name.Length > 80) throw new ArgumentException("名称长度不能超过 80 个字符。");
        var resourceType = request.ResourceType is null ? existing.ResourceType : NormalizeResourceType(request.ResourceType);
        var host = request.Host is null ? existing.Host : NormalizeHost(request.Host);
        int port;
        if (request.Port.HasValue) port = NormalizePort(request.Port, resourceType);
        else if (request.ResourceType is not null && !string.Equals(resourceType, existing.ResourceType, StringComparison.OrdinalIgnoreCase)) port = DefaultPortFor(resourceType);
        else port = existing.Port;
        if (port <= 0 || port > 65535) throw new ArgumentException("端口必须在 1-65535 之间。");
        var username = request.Username is null ? existing.Username : (request.Username ?? "").Trim();
        if (username.Length > 80) throw new ArgumentException("用户名长度不能超过 80 个字符。");
        if (resourceType == "huawei-router" && username.Length == 0) throw new ArgumentException("华为路由器凭证需要填写用户名。");
        var notes = request.Notes is null ? existing.Notes : (request.Notes ?? "").Trim();
        if (notes.Length > 500) throw new ArgumentException("备注长度不能超过 500 个字符。");
        var enabled = request.Enabled ?? existing.Enabled;
        var password = request.Password ?? "";
        if (password.Length > 512) throw new ArgumentException("密码长度超出限制。");

        var secretRotated = password.Length > 0;
        if (secretRotated) await _secrets.SetSecretAsync(existing.SecretRef, password, cancellationToken).ConfigureAwait(false);

        var updated = existing with
        {
            Name = name,
            ResourceType = resourceType,
            Host = host,
            Port = port,
            Username = username,
            Enabled = enabled,
            Status = secretRotated ? "unverified" : existing.Status,
            LastError = secretRotated ? "" : existing.LastError,
            Notes = notes,
            UpdatedAtUtc = DateTime.UtcNow
        };
        await _store.UpdateManagedCredentialAsync(updated, cancellationToken).ConfigureAwait(false);
        InvalidateSecretCache(updated.Id);
        lock (_cacheGate) _verificationThrottle.Remove(updated.Id);
        return await BuildViewAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id)) throw new ArgumentException("环境变量兜底凭证为只读，不可删除。");
        var existing = await _store.GetManagedCredentialAsync((id ?? "").Trim(), cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException("未找到凭证。");
        await _secrets.DeleteSecretAsync(existing.SecretRef, cancellationToken).ConfigureAwait(false);
        await _store.DeleteManagedCredentialAsync(existing.Id, cancellationToken).ConfigureAwait(false);
        InvalidateSecretCache(existing.Id);
        lock (_cacheGate) _verificationThrottle.Remove(existing.Id);
    }

    public async Task<(bool Ok, string Status, string Message, CredentialView? Item)> TestAsync(string id, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id))
        {
            if (!_envConfigured)
            {
                const string missing = "未配置环境变量 PLANTPROFILE_ROUTER_PASSWORD";
                _envProbe = (DateTime.UtcNow, false, missing);
                return (false, "failed", missing, null);
            }
            var envProbe = await ProbeHuaweiRouterAsync(_envBaseUrl, _envUsername, _envPassword, cancellationToken).ConfigureAwait(false);
            var envError = envProbe.Connected ? "" : (string.IsNullOrWhiteSpace(envProbe.Warning) ? "华为路由器验证失败" : envProbe.Warning);
            _envProbe = (DateTime.UtcNow, envProbe.Connected, envError);
            return envProbe.Connected
                ? (true, "authorized", "环境变量兜底连接成功", BuildEnvView())
                : (false, "failed", envError, BuildEnvView());
        }

        var credential = await _store.GetManagedCredentialAsync((id ?? "").Trim(), cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException("未找到凭证。");
        var probe = await RunProbeAsync(credential, cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var status = probe.Ok ? (credential.ResourceType == "huawei-router" ? "authorized" : "reachable") : "failed";
        var lastVerified = probe.Ok ? now : credential.LastVerifiedAtUtc;
        var error = probe.Ok ? "" : Truncate(probe.Message, 500);
        await _store.UpdateCredentialVerificationAsync(credential.Id, status, lastVerified, error, cancellationToken).ConfigureAwait(false);
        lock (_cacheGate) _verificationThrottle[credential.Id] = (now, status, error);
        var view = await BuildViewAsync(credential with { Status = status, LastVerifiedAtUtc = lastVerified, LastError = error }, cancellationToken).ConfigureAwait(false);
        return (probe.Ok, status, probe.Message, view);
    }

    public async Task<CredentialBindingView> BindAssetAsync(string id, CredentialBindingRequest request, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id)) throw new ArgumentException("环境变量兜底凭证为只读，不可绑定资产。");
        if (request is null) throw new ArgumentException("请求体不能为空。");
        var credential = await _store.GetManagedCredentialAsync((id ?? "").Trim(), cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException("未找到凭证。");
        var assetKey = (request.AssetKey ?? "").Trim();
        ValidateAssetKey(assetKey);
        var capability = NormalizeCapability(request.Capability, credential.ResourceType);
        var binding = await _store.UpsertCredentialBindingAsync(assetKey, credential.Id, capability, cancellationToken).ConfigureAwait(false);
        return new CredentialBindingView(binding.AssetKey, binding.CredentialId, binding.Capability, binding.CreatedAtUtc);
    }

    public async Task<bool> UnbindAsync(string id, string assetKey, string? capability, CancellationToken cancellationToken)
    {
        if (IsEnvCredential(id)) throw new ArgumentException("环境变量兜底凭证为只读，不可解绑。");
        var key = (assetKey ?? "").Trim();
        if (key.Length == 0) throw new ArgumentException("assetKey 不能为空。");
        var removed = await _store.DeleteCredentialBindingAsync((id ?? "").Trim(), key, capability, cancellationToken).ConfigureAwait(false);
        return removed > 0;
    }

    /// <summary>
    /// 凭证中心优先解析华为路由器会话：Enabled + ResourceType=huawei-router + host 匹配路由器 URL 或当前网关，
    /// 或绑定到 router-admin 能力；找不到返回 HasManaged=false 由调用方回退环境变量。
    /// </summary>
    public async Task<RouterCredentialResolution> ResolveRouterCredentialAsync(string envBaseUrl, CancellationToken cancellationToken)
    {
        IReadOnlyList<ManagedCredential> all;
        IReadOnlyList<AssetCredentialBinding> bindings;
        try
        {
            all = await _store.ListManagedCredentialsAsync(cancellationToken).ConfigureAwait(false);
            bindings = await _store.ListAssetCredentialBindingsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 元数据读取失败时不阻断回退环境变量。
            return new RouterCredentialResolution(false, "", "", "", "", "", DateTime.MinValue, "");
        }

        var candidates = all
            .Where(c => c.Enabled
                && string.Equals(c.ResourceType, "huawei-router", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(c.SecretSource, SecretEnvironment, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return new RouterCredentialResolution(false, "", "", "", "", "", DateTime.MinValue, "");

        var envHost = ExtractHost(envBaseUrl);
        var gatewayIp = ProbeGatewayIp();
        var routerAdminBound = new HashSet<string>(
            bindings.Where(b => string.Equals(b.Capability, "router-admin", StringComparison.OrdinalIgnoreCase)).Select(b => b.CredentialId),
            StringComparer.OrdinalIgnoreCase);

        var matched = candidates.Where(c =>
        {
            var host = ExtractHost(c.Host);
            return string.Equals(host, envHost, StringComparison.OrdinalIgnoreCase)
                || (gatewayIp.Length > 0 && string.Equals(host, gatewayIp, StringComparison.OrdinalIgnoreCase))
                || routerAdminBound.Contains(c.Id);
        }).ToList();
        if (matched.Count == 0) return new RouterCredentialResolution(false, "", "", "", "", "", DateTime.MinValue, "");

        var chosen = matched
            .OrderByDescending(c => string.Equals(ExtractHost(c.Host), envHost, StringComparison.OrdinalIgnoreCase) ? 2
                : (gatewayIp.Length > 0 && string.Equals(ExtractHost(c.Host), gatewayIp, StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            .ThenByDescending(c => routerAdminBound.Contains(c.Id) ? 1 : 0)
            .ThenByDescending(c => c.UpdatedAtUtc)
            .First();

        var baseUrl = BuildBaseUrl(chosen.Host, chosen.Port);
        try
        {
            var secret = await GetSecretCachedAsync(chosen, cancellationToken).ConfigureAwait(false);
            return new RouterCredentialResolution(true, chosen.Id, chosen.Name, baseUrl, chosen.Username, secret, chosen.UpdatedAtUtc, "");
        }
        catch (SecretStoreException ex)
        {
            return new RouterCredentialResolution(true, chosen.Id, chosen.Name, baseUrl, chosen.Username, "", chosen.UpdatedAtUtc, "凭证中心凭证「" + chosen.Name + "」不可用：" + ex.Message);
        }
    }

    /// <summary>
    /// 会话登录/采集结果回写凭证状态（带节流：相同状态至少间隔 60 秒才写库）。
    /// </summary>
    public async Task RecordSessionResultAsync(string credentialId, bool success, string error, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentialId) || IsEnvCredential(credentialId)) return;
        var now = DateTime.UtcNow;
        var status = success ? "authorized" : "failed";
        var safeError = success ? "" : Truncate(error ?? "", 500);
        lock (_cacheGate)
        {
            if (_verificationThrottle.TryGetValue(credentialId, out var last)
                && string.Equals(last.Status, status, StringComparison.Ordinal)
                && string.Equals(last.Error, safeError, StringComparison.Ordinal)
                && (now - last.AtUtc).TotalSeconds < 60)
            {
                return;
            }
            _verificationThrottle[credentialId] = (now, status, safeError);
        }
        try
        {
            var existing = await _store.GetManagedCredentialAsync(credentialId, cancellationToken).ConfigureAwait(false);
            if (existing is null) return;
            var lastVerified = success ? now : existing.LastVerifiedAtUtc;
            await _store.UpdateCredentialVerificationAsync(credentialId, status, lastVerified, safeError, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            // 状态回写失败不影响路由器采集。
        }
    }

    private async Task<(bool Ok, string Message)> RunProbeAsync(ManagedCredential credential, CancellationToken cancellationToken)
    {
        if (string.Equals(credential.ResourceType, "huawei-router", StringComparison.OrdinalIgnoreCase))
        {
            string? password;
            try
            {
                password = await _secrets.GetSecretAsync(credential.SecretRef, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretStoreException ex)
            {
                return (false, ex.Message);
            }
            if (string.IsNullOrEmpty(password)) return (false, "系统钥匙串中未找到该凭证的密钥。");
            var baseUrl = BuildBaseUrl(credential.Host, credential.Port);
            var probe = await ProbeHuaweiRouterAsync(baseUrl, credential.Username, password, cancellationToken).ConfigureAwait(false);
            return probe.Connected
                ? (true, "华为路由器登录与只读探测成功")
                : (false, string.IsNullOrWhiteSpace(probe.Warning) ? "华为路由器验证失败" : probe.Warning);
        }

        // 非路由器类型当前仅做 TCP 端口可达探测，登录适配后续支持。
        var reachable = await TcpProbeAsync(ExtractHost(credential.Host), credential.Port, cancellationToken).ConfigureAwait(false);
        return reachable
            ? (true, "TCP 端口可达（仅端口连通探测，登录适配后续支持）")
            : (false, "TCP 端口不可达（" + credential.Host + ":" + credential.Port.ToString(CultureInfo.InvariantCulture) + "）");
    }

    private static async Task<RouterFetchResult> ProbeHuaweiRouterAsync(string baseUrl, string username, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(password)) return RouterFetchResult.Failed(true, baseUrl, "密码为空");
        try
        {
            using var client = HuaweiRouterClient.CreateForProbe(baseUrl, username, password);
            return await client.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return RouterFetchResult.Failed(true, baseUrl, "路由器探测异常：" + ex.GetType().Name);
        }
    }

    private static async Task<bool> TcpProbeAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535) return false;
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> GetSecretCachedAsync(ManagedCredential credential, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        lock (_cacheGate)
        {
            if (_secretCache.TryGetValue(credential.Id, out var hit) && hit.UpdatedAtUtc == credential.UpdatedAtUtc)
            {
                if (!string.IsNullOrEmpty(hit.Password)) return hit.Password!;
                if (hit.Error.Length > 0 && (now - hit.CachedAtUtc).TotalSeconds < 30) throw new SecretStoreException(hit.Error);
            }
        }
        try
        {
            var secret = await _secrets.GetSecretAsync(credential.SecretRef, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(secret))
            {
                const string missing = "系统钥匙串中未找到该凭证的密钥。";
                lock (_cacheGate) _secretCache[credential.Id] = (credential.UpdatedAtUtc, null, missing, now);
                throw new SecretStoreException(missing);
            }
            lock (_cacheGate) _secretCache[credential.Id] = (credential.UpdatedAtUtc, secret, "", now);
            return secret;
        }
        catch (SecretStoreException ex)
        {
            lock (_cacheGate) _secretCache[credential.Id] = (credential.UpdatedAtUtc, null, ex.Message, now);
            throw;
        }
    }

    private void InvalidateSecretCache(string credentialId)
    {
        lock (_cacheGate) _secretCache.Remove(credentialId);
    }

    private async Task<CredentialView> BuildViewAsync(ManagedCredential credential, CancellationToken cancellationToken)
    {
        var bindings = await _store.ListAssetCredentialBindingsAsync(cancellationToken).ConfigureAwait(false);
        return BuildView(credential, bindings);
    }

    private static CredentialView BuildView(ManagedCredential credential, IReadOnlyList<AssetCredentialBinding> allBindings)
    {
        var mine = allBindings
            .Where(b => string.Equals(b.CredentialId, credential.Id, StringComparison.OrdinalIgnoreCase))
            .Select(b => new CredentialBindingView(b.AssetKey, b.CredentialId, b.Capability, b.CreatedAtUtc))
            .ToList();
        var status = credential.Enabled ? credential.Status : "disabled";
        return new CredentialView(
            credential.Id, credential.Name, credential.ResourceType, credential.Host, credential.Port, credential.Username,
            credential.SecretSource, credential.SecretRef, credential.Enabled, status, credential.LastVerifiedAtUtc,
            credential.LastError, credential.Notes, false,
            string.Equals(credential.ResourceType, "huawei-router", StringComparison.OrdinalIgnoreCase),
            mine, credential.CreatedAtUtc, credential.UpdatedAtUtc);
    }

    private CredentialView BuildEnvView()
    {
        var session = _runtime.Current();
        var status = "unverified";
        DateTime? lastVerified = null;
        var lastError = "";
        if (session.Source == SecretEnvironment)
        {
            if (session.Connected)
            {
                status = "authorized";
                lastVerified = session.LastVerifiedAtUtc;
            }
            else if (!string.IsNullOrWhiteSpace(session.LastWarning))
            {
                status = "failed";
                lastError = session.LastWarning;
            }
        }
        else if (_envProbe.HasValue)
        {
            if (_envProbe.Value.Ok)
            {
                status = "authorized";
                lastVerified = _envProbe.Value.AtUtc;
            }
            else
            {
                status = "failed";
                lastError = _envProbe.Value.Error;
            }
        }
        var host = ExtractHost(_envBaseUrl);
        var port = 80;
        if (Uri.TryCreate(_envBaseUrl, UriKind.Absolute, out var uri))
        {
            host = uri.Host;
            port = uri.Port;
        }
        return new CredentialView(
            EnvCredentialId, "华为路由器（环境变量兜底）", "huawei-router", host, port, _envUsername,
            SecretEnvironment, "PLANTPROFILE_ROUTER_PASSWORD", true, status, lastVerified, lastError,
            "只读兜底条目：来自环境变量 PLANTPROFILE_ROUTER_PASSWORD；当凭证中心没有已启用的匹配凭证时生效。",
            true, true, Array.Empty<CredentialBindingView>(), DateTime.MinValue, DateTime.MinValue);
    }

    private string ProbeGatewayIp()
    {
        var now = DateTime.UtcNow;
        lock (_cacheGate)
        {
            if ((now - _gatewayIpAtUtc).TotalSeconds < 30) return _gatewayIp;
        }
        var ip = "";
        try
        {
            var route = RoutePaths.FirstOrDefault(p => p.Contains('/') ? File.Exists(p) : true);
            if (route is not null)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = route,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add("get");
                psi.ArgumentList.Add("default");
                using var process = Process.Start(psi);
                if (process is not null)
                {
                    var stdout = process.StandardOutput.ReadToEnd();
                    var stderr = process.StandardError.ReadToEnd();
                    _ = stderr;
                    process.WaitForExit(2000);
                    var match = Regex.Match(stdout, @"^\s*gateway:\s*(\S+)", RegexOptions.Multiline);
                    if (match.Success && IPAddress.TryParse(match.Groups[1].Value.Trim(), out _)) ip = match.Groups[1].Value.Trim();
                }
            }
        }
        catch
        {
        }
        lock (_cacheGate)
        {
            _gatewayIp = ip;
            _gatewayIpAtUtc = now;
        }
        return ip;
    }

    private static string NormalizeResourceType(string? code)
    {
        var value = (code ?? "").Trim().ToLowerInvariant();
        if (!IsSupportedResourceType(value)) throw new ArgumentException("不支持的资源类型。");
        return value;
    }

    private static string NormalizeHost(string? host)
    {
        var value = (host ?? "").Trim();
        if (value.Length == 0) throw new ArgumentException("地址不能为空。");
        if (value.Length > 200) throw new ArgumentException("地址长度不能超过 200 个字符。");
        if (value.Any(char.IsWhiteSpace)) throw new ArgumentException("地址不能包含空白字符。");
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) return value.TrimEnd('/');
        if (value.Contains("://", StringComparison.Ordinal)) throw new ArgumentException("地址仅支持 http/https URL 或主机名/IP。");
        return value;
    }

    private static int NormalizePort(int? port, string resourceType)
    {
        var value = port ?? DefaultPortFor(resourceType);
        if (value <= 0 || value > 65535) throw new ArgumentException("端口必须在 1-65535 之间。");
        return value;
    }

    private static void ValidateAssetKey(string assetKey)
    {
        if (assetKey.Length == 0) throw new ArgumentException("assetKey 不能为空。");
        if (assetKey.Length > 160) throw new ArgumentException("assetKey 长度不能超过 160 个字符。");
        if (assetKey.Any(char.IsControl)) throw new ArgumentException("assetKey 包含非法字符。");
    }

    private static string NormalizeCapability(string? capability, string resourceType)
    {
        var value = (capability ?? "").Trim();
        if (value.Length == 0) value = DefaultCapabilityFor(resourceType);
        if (value.Length > 60) throw new ArgumentException("capability 长度不能超过 60 个字符。");
        if (value.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.' || ch == ':'))) throw new ArgumentException("capability 仅支持字母、数字、-、_、.、:。");
        return value;
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= max ? value : value[..max];
    }
}
