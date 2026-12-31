using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PlantProfile.Agent;

public sealed class SecretStoreException : Exception
{
    public SecretStoreException(string message) : base(message)
    {
    }
}

/// <summary>
/// 密钥存储抽象：SQLite 只保存凭证元数据与引用（SecretRef），明文密钥仅存入系统钥匙串。
/// 实现不得把密钥写入日志、异常信息或返回值之外的任何位置。
/// </summary>
public interface ISecretStore
{
    string ProviderName { get; }
    Task SetSecretAsync(string secretRef, string secret, CancellationToken cancellationToken);
    Task<string?> GetSecretAsync(string secretRef, CancellationToken cancellationToken);
    Task DeleteSecretAsync(string secretRef, CancellationToken cancellationToken);
}

/// <summary>
/// macOS 钥匙串实现：通过 /usr/bin/security CLI 操作 generic password，
/// service=com.local.plantprofile.credentials，account=凭证 Id（SecretRef）。
/// 密钥仅通过进程参数传入（不经过 shell、不落日志）；读取失败抛出 SecretStoreException 由上层降级为错误状态。
/// </summary>
public sealed class MacKeychainSecretStore : ISecretStore
{
    public const string ServiceName = "com.local.plantprofile.credentials";
    private static readonly string[] SecurityPaths = { "/usr/bin/security", "security" };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _securityPath;

    public MacKeychainSecretStore()
    {
        _securityPath = SecurityPaths.FirstOrDefault(p => p.Contains('/') ? File.Exists(p) : true) ?? "/usr/bin/security";
    }

    public string ProviderName => "macOS-keychain";

    public async Task SetSecretAsync(string secretRef, string secret, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretRef)) throw new SecretStoreException("凭证引用不能为空。");
        if (secret.Length == 0) throw new SecretStoreException("密钥不能为空。");
        // -U 表示已存在则更新。
        var result = await RunAsync(new[] { "add-generic-password", "-U", "-a", secretRef, "-s", ServiceName, "-D", "PlantProfile managed credential", "-w", secret }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new SecretStoreException("无法写入系统钥匙串（security 退出码 " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + "）。");
    }

    public async Task<string?> GetSecretAsync(string secretRef, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretRef)) return null;
        var result = await RunAsync(new[] { "find-generic-password", "-a", secretRef, "-s", ServiceName, "-w" }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == 44) return null; // errSecItemNotFound
        if (result.ExitCode != 0) throw new SecretStoreException("读取系统钥匙串失败（security 退出码 " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + "）。");
        return result.StdOut.TrimEnd('\r', '\n');
    }

    public async Task DeleteSecretAsync(string secretRef, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(secretRef)) return;
        var result = await RunAsync(new[] { "delete-generic-password", "-a", secretRef, "-s", ServiceName }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 && result.ExitCode != 44) throw new SecretStoreException("删除系统钥匙串条目失败（security 退出码 " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + "）。");
    }

    private async Task<(int ExitCode, string StdOut)> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _securityPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var process = new Process { StartInfo = psi };
            if (!process.Start()) throw new SecretStoreException("无法启动系统钥匙串命令。");
            try { process.StandardInput.Close(); } catch { }
            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                if (cancellationToken.IsCancellationRequested) throw;
                throw new SecretStoreException("系统钥匙串操作超时。");
            }
            // stderr 可能包含系统提示，但成功写入的密钥只出现在 stdout（find -w），这里不向日志/响应透出。
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            return (process.ExitCode, outTask.IsCompletedSuccessfully ? outTask.Result : "");
        }
        finally
        {
            _gate.Release();
        }
    }
}
