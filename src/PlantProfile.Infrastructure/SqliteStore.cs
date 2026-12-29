using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using PlantProfile.Contracts;
using PlantProfile.Core;
using Microsoft.Data.Sqlite;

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
    public ValueTask DisposeAsync() { _gate.Dispose(); return ValueTask.CompletedTask; }
}
