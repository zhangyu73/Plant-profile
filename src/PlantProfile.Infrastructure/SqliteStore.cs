using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using PlantProfile.Contracts;
using PlantProfile.Core;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace PlantProfile.Infrastructure;

public sealed class SqliteStore : IConfigurationStore, IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqliteStore(IConfiguration configuration, IHostEnvironment environment)
    {
        var configuredPath = configuration["Storage:DatabasePath"];
        var path = string.IsNullOrWhiteSpace(configuredPath) ? Path.Combine(environment.ContentRootPath, "data", "plant-profile.db") : configuredPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
    }

    private SqliteConnection Open() => new(_connectionString);

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS SchemaMigrations (Version INTEGER PRIMARY KEY, AppliedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Devices (Id TEXT PRIMARY KEY, Code TEXT NOT NULL UNIQUE, Name TEXT NOT NULL, Protocol TEXT NOT NULL, Host TEXT NOT NULL, Port INTEGER NOT NULL, Enabled INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Points (Id TEXT PRIMARY KEY, DeviceId TEXT NOT NULL REFERENCES Devices(Id) ON DELETE CASCADE, Code TEXT NOT NULL, Address TEXT NOT NULL, DataType TEXT NOT NULL, ScanIntervalMs INTEGER NOT NULL, Unit TEXT NULL, Scale REAL NOT NULL, Offset REAL NOT NULL, Enabled INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL, UNIQUE(DeviceId, Code));
            CREATE TABLE IF NOT EXISTS ProtocolMethodConfigs (Id TEXT PRIMARY KEY, Protocol TEXT NOT NULL, Method TEXT NOT NULL, DisplayName TEXT NOT NULL, Direction TEXT NOT NULL, Address TEXT NOT NULL, DataType TEXT NOT NULL, Host TEXT NULL, Port INTEGER NULL, Enabled INTEGER NOT NULL, RequestJson TEXT NOT NULL, SourceDraftId TEXT NULL, CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL, UNIQUE(Protocol, Method, Address));
            CREATE TABLE IF NOT EXISTS AuditLogs (Id TEXT PRIMARY KEY, Action TEXT NOT NULL, Actor TEXT NOT NULL, Details TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS OutboxMessages (Id TEXT PRIMARY KEY, Payload TEXT NOT NULL, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS DeviceAnnotations (DeviceKey TEXT PRIMARY KEY, DisplayName TEXT NOT NULL DEFAULT '', Category TEXT NOT NULL DEFAULT '', Note TEXT NOT NULL DEFAULT '', UpdatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ManagedCredentials (Id TEXT PRIMARY KEY, Name TEXT NOT NULL, ResourceType TEXT NOT NULL, Host TEXT NOT NULL, Port INTEGER NOT NULL, Username TEXT NOT NULL DEFAULT '', SecretSource TEXT NOT NULL DEFAULT 'keychain', SecretRef TEXT NOT NULL DEFAULT '', Enabled INTEGER NOT NULL DEFAULT 1, Status TEXT NOT NULL DEFAULT 'unverified', LastVerifiedAtUtc TEXT NULL, LastError TEXT NOT NULL DEFAULT '', Notes TEXT NOT NULL DEFAULT '', CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS AssetCredentialBindings (AssetKey TEXT NOT NULL, CredentialId TEXT NOT NULL REFERENCES ManagedCredentials(Id) ON DELETE CASCADE, Capability TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, UNIQUE(AssetKey, Capability));
            INSERT OR IGNORE INTO Settings(Key, Value) VALUES ('ConfigVersion', '0');
            INSERT OR IGNORE INTO SchemaMigrations(Version, AppliedAtUtc) VALUES (1, $now);
            ";
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> GetConfigVersionAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Value FROM Settings WHERE Key='ConfigVersion'";
        return long.Parse((string?)await command.ExecuteScalarAsync(cancellationToken) ?? "0");
    }

    public async Task<IReadOnlyList<Device>> ListDevicesAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Code,Name,Protocol,Host,Port,Enabled,CreatedAtUtc,UpdatedAtUtc FROM Devices ORDER BY Code";
        var result = new List<Device>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadDevice(reader)); return result;
    }

    public async Task<Device?> GetDeviceAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Id,Code,Name,Protocol,Host,Port,Enabled,CreatedAtUtc,UpdatedAtUtc FROM Devices WHERE Id=$id"; command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken); return await reader.ReadAsync(cancellationToken) ? ReadDevice(reader) : null;
    }

    public async Task<IReadOnlyList<PointDefinition>> ListPointsAsync(string deviceId, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Id,DeviceId,Code,Address,DataType,ScanIntervalMs,Unit,Scale,Offset,Enabled,CreatedAtUtc,UpdatedAtUtc FROM Points WHERE DeviceId=$deviceId ORDER BY Code"; command.Parameters.AddWithValue("$deviceId", deviceId);
        var result = new List<PointDefinition>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadPoint(reader)); return result;
    }

    public async Task<Device> AddDeviceAsync(CreateDeviceRequest request, long expectedVersion, string actor, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await EnsureVersionAsync(connection, transaction, expectedVersion, cancellationToken);
            var now = DateTime.UtcNow; var device = new Device(Guid.NewGuid().ToString("N"), request.Code.Trim(), request.Name.Trim(), request.Protocol.Trim(), request.Host.Trim(), request.Port, request.Enabled, now, now);
            await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction; command.CommandText = "INSERT INTO Devices(Id,Code,Name,Protocol,Host,Port,Enabled,CreatedAtUtc,UpdatedAtUtc) VALUES($id,$code,$name,$protocol,$host,$port,$enabled,$created,$updated)";
            AddDeviceParameters(command, device); await command.ExecuteNonQueryAsync(cancellationToken); await IncrementVersionAndAuditAsync(connection, transaction, "device.created", actor, device.Id, cancellationToken); await transaction.CommitAsync(cancellationToken); return device;
        }
        finally { _gate.Release(); }
    }

    public async Task<PointDefinition> AddPointAsync(string deviceId, CreatePointRequest request, long expectedVersion, string actor, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await EnsureVersionAsync(connection, transaction, expectedVersion, cancellationToken);
            await using (var exists = connection.CreateCommand()) { exists.Transaction = (SqliteTransaction)transaction; exists.CommandText = "SELECT 1 FROM Devices WHERE Id=$id"; exists.Parameters.AddWithValue("$id", deviceId); if (await exists.ExecuteScalarAsync(cancellationToken) is null) throw new KeyNotFoundException("Device not found."); }
            var now = DateTime.UtcNow; var point = new PointDefinition(Guid.NewGuid().ToString("N"), deviceId, request.Code.Trim(), request.Address.Trim(), request.DataType.Trim(), Math.Max(100, request.ScanIntervalMs), request.Unit?.Trim(), request.Scale, request.Offset, request.Enabled, now, now);
            await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction; command.CommandText = "INSERT INTO Points(Id,DeviceId,Code,Address,DataType,ScanIntervalMs,Unit,Scale,Offset,Enabled,CreatedAtUtc,UpdatedAtUtc) VALUES($id,$deviceId,$code,$address,$dataType,$interval,$unit,$scale,$offset,$enabled,$created,$updated)";
            command.Parameters.AddWithValue("$id", point.Id); command.Parameters.AddWithValue("$deviceId", point.DeviceId); command.Parameters.AddWithValue("$code", point.Code); command.Parameters.AddWithValue("$address", point.Address); command.Parameters.AddWithValue("$dataType", point.DataType); command.Parameters.AddWithValue("$interval", point.ScanIntervalMs); command.Parameters.AddWithValue("$unit", (object?)point.Unit ?? DBNull.Value); command.Parameters.AddWithValue("$scale", point.Scale); command.Parameters.AddWithValue("$offset", point.Offset); command.Parameters.AddWithValue("$enabled", point.Enabled ? 1 : 0); command.Parameters.AddWithValue("$created", point.CreatedAtUtc.ToString("O")); command.Parameters.AddWithValue("$updated", point.UpdatedAtUtc.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken); await IncrementVersionAndAuditAsync(connection, transaction, "point.created", actor, point.Id, cancellationToken); await transaction.CommitAsync(cancellationToken); return point;
        }
        finally { _gate.Release(); }
    }


    public async Task<IReadOnlyList<ProtocolMethodConfig>> ListProtocolMethodConfigsAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Protocol,Method,DisplayName,Direction,Address,DataType,Host,Port,Enabled,RequestJson,SourceDraftId,CreatedAtUtc,UpdatedAtUtc FROM ProtocolMethodConfigs ORDER BY Protocol, Method, Address";
        var result = new List<ProtocolMethodConfig>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadProtocolMethodConfig(reader)); return result;
    }

    public async Task<ProtocolMethodConfig> UpsertProtocolMethodConfigAsync(UpsertProtocolMethodConfigRequest request, long expectedVersion, string actor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Protocol)) throw new InvalidOperationException("Protocol is required.");
        if (string.IsNullOrWhiteSpace(request.Method)) throw new InvalidOperationException("Method is required.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await EnsureVersionAsync(connection, transaction, expectedVersion, cancellationToken);
            var now = DateTime.UtcNow;
            var protocol = request.Protocol.Trim(); var method = request.Method.Trim(); var address = (request.Address ?? string.Empty).Trim();
            string? existingId = null; DateTime created = now;
            await using (var lookup = connection.CreateCommand())
            {
                lookup.Transaction = (SqliteTransaction)transaction;
                lookup.CommandText = "SELECT Id,CreatedAtUtc FROM ProtocolMethodConfigs WHERE Protocol=$protocol AND Method=$method AND Address=$address";
                lookup.Parameters.AddWithValue("$protocol", protocol); lookup.Parameters.AddWithValue("$method", method); lookup.Parameters.AddWithValue("$address", address);
                await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken)) { existingId = reader.GetString(0); created = DateTime.Parse(reader.GetString(1)); }
            }
            var requestJson = !string.IsNullOrWhiteSpace(request.RequestJson) ? request.RequestJson! : (request.Request.HasValue ? request.Request.Value.GetRawText() : "{}");
            var config = new ProtocolMethodConfig(existingId ?? Guid.NewGuid().ToString("N"), protocol, method, string.IsNullOrWhiteSpace(request.DisplayName) ? method : request.DisplayName.Trim(), request.Direction?.Trim() ?? string.Empty, address, string.IsNullOrWhiteSpace(request.DataType) ? "String" : request.DataType.Trim(), string.IsNullOrWhiteSpace(request.Host) ? null : request.Host.Trim(), request.Port, request.Enabled, requestJson, string.IsNullOrWhiteSpace(request.SourceDraftId) ? null : request.SourceDraftId.Trim(), created, now);
            await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction;
            if (existingId is null)
            {
                command.CommandText = "INSERT INTO ProtocolMethodConfigs(Id,Protocol,Method,DisplayName,Direction,Address,DataType,Host,Port,Enabled,RequestJson,SourceDraftId,CreatedAtUtc,UpdatedAtUtc) VALUES($id,$protocol,$method,$displayName,$direction,$address,$dataType,$host,$port,$enabled,$requestJson,$sourceDraftId,$created,$updated)";
            }
            else
            {
                command.CommandText = "UPDATE ProtocolMethodConfigs SET DisplayName=$displayName,Direction=$direction,DataType=$dataType,Host=$host,Port=$port,Enabled=$enabled,RequestJson=$requestJson,SourceDraftId=$sourceDraftId,UpdatedAtUtc=$updated WHERE Id=$id";
            }
            AddProtocolMethodConfigParameters(command, config); await command.ExecuteNonQueryAsync(cancellationToken);
            await IncrementVersionAndAuditAsync(connection, transaction, existingId is null ? "protocol_method_config.created" : "protocol_method_config.updated", actor, config.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken); return config;
        }
        finally { _gate.Release(); }
    }

    public async Task<ProtocolMethodConfig> SetProtocolMethodConfigEnabledAsync(string id, bool enabled, long expectedVersion, string actor, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await EnsureVersionAsync(connection, transaction, expectedVersion, cancellationToken);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = (SqliteTransaction)transaction; update.CommandText = "UPDATE ProtocolMethodConfigs SET Enabled=$enabled,UpdatedAtUtc=$updated WHERE Id=$id";
                update.Parameters.AddWithValue("$enabled", enabled ? 1 : 0); update.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O")); update.Parameters.AddWithValue("$id", id);
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 0) throw new KeyNotFoundException("Protocol method config not found.");
            }
            await IncrementVersionAndAuditAsync(connection, transaction, enabled ? "protocol_method_config.enabled" : "protocol_method_config.disabled", actor, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await using var reload = Open(); await reload.OpenAsync(cancellationToken); await using var command = reload.CreateCommand();
            command.CommandText = "SELECT Id,Protocol,Method,DisplayName,Direction,Address,DataType,Host,Port,Enabled,RequestJson,SourceDraftId,CreatedAtUtc,UpdatedAtUtc FROM ProtocolMethodConfigs WHERE Id=$id"; command.Parameters.AddWithValue("$id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken); return await reader.ReadAsync(cancellationToken) ? ReadProtocolMethodConfig(reader) : throw new KeyNotFoundException("Protocol method config not found.");
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteProtocolMethodConfigAsync(string id, long expectedVersion, string actor, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken); await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await EnsureVersionAsync(connection, transaction, expectedVersion, cancellationToken);
            await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction; command.CommandText = "DELETE FROM ProtocolMethodConfigs WHERE Id=$id"; command.Parameters.AddWithValue("$id", id);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw new KeyNotFoundException("Protocol method config not found.");
            await IncrementVersionAndAuditAsync(connection, transaction, "protocol_method_config.deleted", actor, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<DeviceAnnotation>> ListDeviceAnnotationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT DeviceKey,DisplayName,Category,Note,UpdatedAtUtc FROM DeviceAnnotations ORDER BY DeviceKey";
        var result = new List<DeviceAnnotation>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadDeviceAnnotation(reader)); return result;
    }

    public async Task<DeviceAnnotation> UpsertDeviceAnnotationAsync(string deviceKey, string displayName, string category, string note, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var annotation = new DeviceAnnotation(deviceKey, displayName, category, note, DateTime.UtcNow);
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO DeviceAnnotations(DeviceKey,DisplayName,Category,Note,UpdatedAtUtc) VALUES($deviceKey,$displayName,$category,$note,$updatedAtUtc) ON CONFLICT(DeviceKey) DO UPDATE SET DisplayName=excluded.DisplayName,Category=excluded.Category,Note=excluded.Note,UpdatedAtUtc=excluded.UpdatedAtUtc";
            command.Parameters.AddWithValue("$deviceKey", annotation.DeviceKey);
            command.Parameters.AddWithValue("$displayName", annotation.DisplayName);
            command.Parameters.AddWithValue("$category", annotation.Category);
            command.Parameters.AddWithValue("$note", annotation.Note);
            command.Parameters.AddWithValue("$updatedAtUtc", annotation.UpdatedAtUtc.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return annotation;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteDeviceAnnotationAsync(string deviceKey, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM DeviceAnnotations WHERE DeviceKey=$deviceKey"; command.Parameters.AddWithValue("$deviceKey", deviceKey);
            return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        }
        finally { _gate.Release(); }
    }


    public async Task<IReadOnlyList<ManagedCredential>> ListManagedCredentialsAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Name,ResourceType,Host,Port,Username,SecretSource,SecretRef,Enabled,Status,LastVerifiedAtUtc,LastError,Notes,CreatedAtUtc,UpdatedAtUtc FROM ManagedCredentials ORDER BY CreatedAtUtc, Id";
        var result = new List<ManagedCredential>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadManagedCredential(reader));
        return result;
    }

    public async Task<ManagedCredential?> GetManagedCredentialAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,Name,ResourceType,Host,Port,Username,SecretSource,SecretRef,Enabled,Status,LastVerifiedAtUtc,LastError,Notes,CreatedAtUtc,UpdatedAtUtc FROM ManagedCredentials WHERE Id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadManagedCredential(reader) : null;
    }

    public async Task<ManagedCredential> InsertManagedCredentialAsync(ManagedCredential credential, (string AssetKey, string Capability)? binding, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = "INSERT INTO ManagedCredentials(Id,Name,ResourceType,Host,Port,Username,SecretSource,SecretRef,Enabled,Status,LastVerifiedAtUtc,LastError,Notes,CreatedAtUtc,UpdatedAtUtc) VALUES($id,$name,$resourceType,$host,$port,$username,$secretSource,$secretRef,$enabled,$status,$lastVerifiedAtUtc,$lastError,$notes,$createdAtUtc,$updatedAtUtc)";
                AddManagedCredentialParameters(command, credential);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            if (binding.HasValue && !string.IsNullOrWhiteSpace(binding.Value.AssetKey))
            {
                await using var bind = connection.CreateCommand();
                bind.Transaction = (SqliteTransaction)transaction;
                bind.CommandText = "INSERT INTO AssetCredentialBindings(AssetKey,CredentialId,Capability,CreatedAtUtc) VALUES($assetKey,$credentialId,$capability,$createdAtUtc) ON CONFLICT(AssetKey,Capability) DO UPDATE SET CredentialId=excluded.CredentialId,CreatedAtUtc=excluded.CreatedAtUtc";
                bind.Parameters.AddWithValue("$assetKey", binding.Value.AssetKey);
                bind.Parameters.AddWithValue("$credentialId", credential.Id);
                bind.Parameters.AddWithValue("$capability", binding.Value.Capability);
                bind.Parameters.AddWithValue("$createdAtUtc", DateTime.UtcNow.ToString("O"));
                await bind.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return credential;
        }
        finally { _gate.Release(); }
    }

    public async Task<ManagedCredential> UpdateManagedCredentialAsync(ManagedCredential credential, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ManagedCredentials SET Name=$name,ResourceType=$resourceType,Host=$host,Port=$port,Username=$username,Enabled=$enabled,Status=$status,LastVerifiedAtUtc=$lastVerifiedAtUtc,LastError=$lastError,Notes=$notes,UpdatedAtUtc=$updatedAtUtc WHERE Id=$id";
            command.Parameters.AddWithValue("$id", credential.Id);
            command.Parameters.AddWithValue("$name", credential.Name);
            command.Parameters.AddWithValue("$resourceType", credential.ResourceType);
            command.Parameters.AddWithValue("$host", credential.Host);
            command.Parameters.AddWithValue("$port", credential.Port);
            command.Parameters.AddWithValue("$username", credential.Username);
            command.Parameters.AddWithValue("$enabled", credential.Enabled ? 1 : 0);
            command.Parameters.AddWithValue("$status", credential.Status);
            command.Parameters.AddWithValue("$lastVerifiedAtUtc", (object?)credential.LastVerifiedAtUtc?.ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$lastError", credential.LastError);
            command.Parameters.AddWithValue("$notes", credential.Notes);
            command.Parameters.AddWithValue("$updatedAtUtc", credential.UpdatedAtUtc.ToString("O"));
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) throw new KeyNotFoundException("Credential not found.");
            return credential;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> UpdateCredentialVerificationAsync(string id, string status, DateTime? lastVerifiedAtUtc, string lastError, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ManagedCredentials SET Status=$status,LastVerifiedAtUtc=$lastVerifiedAtUtc,LastError=$lastError WHERE Id=$id";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$lastVerifiedAtUtc", (object?)lastVerifiedAtUtc?.ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$lastError", lastError ?? string.Empty);
            return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteManagedCredentialAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var bindings = connection.CreateCommand())
            {
                bindings.Transaction = (SqliteTransaction)transaction;
                bindings.CommandText = "DELETE FROM AssetCredentialBindings WHERE CredentialId=$id";
                bindings.Parameters.AddWithValue("$id", id);
                await bindings.ExecuteNonQueryAsync(cancellationToken);
            }
            int affected;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = "DELETE FROM ManagedCredentials WHERE Id=$id";
                command.Parameters.AddWithValue("$id", id);
                affected = await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return affected > 0;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<AssetCredentialBinding>> ListAssetCredentialBindingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = Open(); await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT AssetKey,CredentialId,Capability,CreatedAtUtc FROM AssetCredentialBindings ORDER BY AssetKey, Capability";
        var result = new List<AssetCredentialBinding>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadAssetCredentialBinding(reader));
        return result;
    }

    public async Task<AssetCredentialBinding> UpsertCredentialBindingAsync(string assetKey, string credentialId, string capability, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using (var exists = connection.CreateCommand())
            {
                exists.CommandText = "SELECT 1 FROM ManagedCredentials WHERE Id=$id";
                exists.Parameters.AddWithValue("$id", credentialId);
                if (await exists.ExecuteScalarAsync(cancellationToken) is null) throw new KeyNotFoundException("Credential not found.");
            }
            var createdAt = DateTime.UtcNow;
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO AssetCredentialBindings(AssetKey,CredentialId,Capability,CreatedAtUtc) VALUES($assetKey,$credentialId,$capability,$createdAtUtc) ON CONFLICT(AssetKey,Capability) DO UPDATE SET CredentialId=excluded.CredentialId,CreatedAtUtc=excluded.CreatedAtUtc";
            command.Parameters.AddWithValue("$assetKey", assetKey);
            command.Parameters.AddWithValue("$credentialId", credentialId);
            command.Parameters.AddWithValue("$capability", capability);
            command.Parameters.AddWithValue("$createdAtUtc", createdAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new AssetCredentialBinding(assetKey, credentialId, capability, createdAt);
        }
        finally { _gate.Release(); }
    }

    public async Task<int> DeleteCredentialBindingAsync(string credentialId, string assetKey, string? capability, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = Open(); await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            var hasCapability = !string.IsNullOrWhiteSpace(capability);
            command.CommandText = hasCapability
                ? "DELETE FROM AssetCredentialBindings WHERE CredentialId=$credentialId AND AssetKey=$assetKey AND Capability=$capability"
                : "DELETE FROM AssetCredentialBindings WHERE CredentialId=$credentialId AND AssetKey=$assetKey";
            command.Parameters.AddWithValue("$credentialId", credentialId);
            command.Parameters.AddWithValue("$assetKey", assetKey);
            if (hasCapability) command.Parameters.AddWithValue("$capability", capability!.Trim());
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private static void AddManagedCredentialParameters(SqliteCommand c, ManagedCredential x)
    {
        c.Parameters.AddWithValue("$id", x.Id);
        c.Parameters.AddWithValue("$name", x.Name);
        c.Parameters.AddWithValue("$resourceType", x.ResourceType);
        c.Parameters.AddWithValue("$host", x.Host);
        c.Parameters.AddWithValue("$port", x.Port);
        c.Parameters.AddWithValue("$username", x.Username);
        c.Parameters.AddWithValue("$secretSource", x.SecretSource);
        c.Parameters.AddWithValue("$secretRef", x.SecretRef);
        c.Parameters.AddWithValue("$enabled", x.Enabled ? 1 : 0);
        c.Parameters.AddWithValue("$status", x.Status);
        c.Parameters.AddWithValue("$lastVerifiedAtUtc", (object?)x.LastVerifiedAtUtc?.ToString("O") ?? DBNull.Value);
        c.Parameters.AddWithValue("$lastError", x.LastError);
        c.Parameters.AddWithValue("$notes", x.Notes);
        c.Parameters.AddWithValue("$createdAtUtc", x.CreatedAtUtc.ToString("O"));
        c.Parameters.AddWithValue("$updatedAtUtc", x.UpdatedAtUtc.ToString("O"));
    }
    private static ManagedCredential ReadManagedCredential(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6), r.GetString(7),
        r.GetInt32(8) == 1, r.GetString(9),
        r.IsDBNull(10) ? null : DateTime.Parse(r.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        r.GetString(11), r.GetString(12),
        DateTime.Parse(r.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        DateTime.Parse(r.GetString(14), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    private static AssetCredentialBinding ReadAssetCredentialBinding(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    private static async Task EnsureVersionAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, long expected, CancellationToken token)
    {
        await using var command = connection.CreateCommand(); command.Transaction = (SqliteTransaction)transaction; command.CommandText = "SELECT Value FROM Settings WHERE Key='ConfigVersion'"; var actual = long.Parse((string?)await command.ExecuteScalarAsync(token) ?? "0"); if (actual != expected) throw new InvalidOperationException($"Configuration version conflict. Expected {expected}, actual {actual}.");
    }
    private static async Task IncrementVersionAndAuditAsync(SqliteConnection connection, System.Data.Common.DbTransaction transaction, string action, string actor, string details, CancellationToken token)
    {
        await using var update = connection.CreateCommand(); update.Transaction = (SqliteTransaction)transaction; update.CommandText = "UPDATE Settings SET Value=CAST(CAST(Value AS INTEGER)+1 AS TEXT) WHERE Key='ConfigVersion'"; await update.ExecuteNonQueryAsync(token);
        await using var audit = connection.CreateCommand(); audit.Transaction = (SqliteTransaction)transaction; audit.CommandText = "INSERT INTO AuditLogs(Id,Action,Actor,Details,CreatedAtUtc) VALUES($id,$action,$actor,$details,$now)"; audit.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N")); audit.Parameters.AddWithValue("$action", action); audit.Parameters.AddWithValue("$actor", actor); audit.Parameters.AddWithValue("$details", details); audit.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O")); await audit.ExecuteNonQueryAsync(token);
    }
    private static void AddDeviceParameters(SqliteCommand c, Device d) { c.Parameters.AddWithValue("$id", d.Id); c.Parameters.AddWithValue("$code", d.Code); c.Parameters.AddWithValue("$name", d.Name); c.Parameters.AddWithValue("$protocol", d.Protocol); c.Parameters.AddWithValue("$host", d.Host); c.Parameters.AddWithValue("$port", d.Port); c.Parameters.AddWithValue("$enabled", d.Enabled ? 1 : 0); c.Parameters.AddWithValue("$created", d.CreatedAtUtc.ToString("O")); c.Parameters.AddWithValue("$updated", d.UpdatedAtUtc.ToString("O")); }
    private static void AddProtocolMethodConfigParameters(SqliteCommand c, ProtocolMethodConfig x) { c.Parameters.AddWithValue("$id", x.Id); c.Parameters.AddWithValue("$protocol", x.Protocol); c.Parameters.AddWithValue("$method", x.Method); c.Parameters.AddWithValue("$displayName", x.DisplayName); c.Parameters.AddWithValue("$direction", x.Direction); c.Parameters.AddWithValue("$address", x.Address); c.Parameters.AddWithValue("$dataType", x.DataType); c.Parameters.AddWithValue("$host", (object?)x.Host ?? DBNull.Value); c.Parameters.AddWithValue("$port", (object?)x.Port ?? DBNull.Value); c.Parameters.AddWithValue("$enabled", x.Enabled ? 1 : 0); c.Parameters.AddWithValue("$requestJson", x.RequestJson); c.Parameters.AddWithValue("$sourceDraftId", (object?)x.SourceDraftId ?? DBNull.Value); c.Parameters.AddWithValue("$created", x.CreatedAtUtc.ToString("O")); c.Parameters.AddWithValue("$updated", x.UpdatedAtUtc.ToString("O")); }
    private static Device ReadDevice(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetInt32(6) == 1, DateTime.Parse(r.GetString(7)), DateTime.Parse(r.GetString(8)));
    private static ProtocolMethodConfig ReadProtocolMethodConfig(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetInt32(8), r.GetInt32(9) == 1, r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), DateTime.Parse(r.GetString(12)), DateTime.Parse(r.GetString(13)));
    private static PointDefinition ReadPoint(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetDouble(7), r.GetDouble(8), r.GetInt32(9) == 1, DateTime.Parse(r.GetString(10)), DateTime.Parse(r.GetString(11)));
    private static DeviceAnnotation ReadDeviceAnnotation(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    public ValueTask DisposeAsync() { _gate.Dispose(); return ValueTask.CompletedTask; }
}
