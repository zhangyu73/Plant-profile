namespace PlantProfile.Contracts;

public enum QualityCode { Good, Bad, Uncertain, NotConnected }

public sealed record Device(string Id, string Code, string Name, string Protocol, string Host, int Port, bool Enabled, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);
public sealed record DeviceAnnotation(string DeviceKey, string DisplayName, string Category, string Note, DateTime UpdatedAtUtc);
public sealed record DeviceAnnotationRequest(string? DeviceKey = null, string? DisplayName = null, string? Category = null, string? Note = null);
public sealed record PointDefinition(string Id, string DeviceId, string Code, string Address, string DataType, int ScanIntervalMs, string? Unit, double Scale, double Offset, bool Enabled, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);
public sealed record CollectorStatus(string DeviceId, string State, DateTime? StartedAtUtc, DateTime? LastSampleAtUtc, long SamplesRead, string? LastError);
public sealed record HealthSnapshot(string Status, string Version, DateTime StartedAtUtc, long UptimeSeconds, string Storage, string Mqtt, string Driver, long ConfigVersion);
public sealed record MqttStatus(string State, string? Broker, long PendingOutbox, string? LastError, bool Enabled = false, bool Tls = false, int Qos = 1, DateTime? LastPublishedAtUtc = null);
public sealed record MqttConfig(string BrokerHost, int Port, string ClientId, string TopicPrefix, bool Enabled = false, bool Tls = false, int Qos = 1, bool Retain = false, int BatchSize = 64, int FlushIntervalSeconds = 5, bool OutboxEnabled = true, string? Username = null, bool PasswordConfigured = false, IReadOnlyList<string>? AllowedBrokerHosts = null);
public sealed record MqttConfigUpdate(string BrokerHost, int Port, string ClientId, string TopicPrefix, bool Enabled = false, bool Tls = false, int Qos = 1, bool Retain = false, int BatchSize = 64, int FlushIntervalSeconds = 5, bool OutboxEnabled = true, string? Username = null, string? Password = null, bool ClearPassword = false, IReadOnlyList<string>? AllowedBrokerHosts = null);
public sealed record MqttConnectionTestResult(bool Connected, long ElapsedMs, string State, string? Error = null);
public sealed record OutboxMessage(string Id, string IdempotencyKey, string DeviceCode, string PointCode, DateTime EventTimeUtc, object? Value, QualityCode Quality, string State, int RetryCount, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc = null, string? Error = null);
public sealed record OutboxSummary(long Pending, long Retry, long Dead, long Published, long Total);
public sealed record OutboxFlushResult(int Requested, int Published, int Failed, string State, string? Error = null);
public sealed record ProtocolCapability(string Code, string Name, string Vendor, string Category, int DefaultPort, string ImplementationStatus, bool Enabled, IReadOnlyList<ProtocolParameter> Parameters, IReadOnlyList<string> DataTypes, IReadOnlyList<string> AddressFormats, string TargetVersion, string? LicenseGate = null, string? Notes = null, IReadOnlyList<ProtocolOperation>? Operations = null, ProtocolHslMetadata? Hsl = null, int? NativeMethodCount = null, IReadOnlyList<ProtocolNativeMethod>? NativeMethods = null, IReadOnlyList<ProtocolExample>? Examples = null);
public sealed record ProtocolHslMetadata(string? Namespace = null, string? ClassName = null, string? ConstructorSummary = null, string? SourceUrl = null, string? MethodsPageUrl = null);
public sealed record ProtocolOperation(string Code, string DisplayName, string Category, string Direction, string Input, string Output, string? Notes = null, string? HslMethod = null, string? LocalDataType = null, bool SupportsBatch = false, string? SourceUrl = null);
public sealed record ProtocolNativeMethod(string Name, string? Description = null, string? Url = null, string? Category = null);
public sealed record ProtocolExample(string Title, string? Summary = null, string? SourceUrl = null);
public sealed record ProtocolSummary(int Total, int Enabled, int Implemented, int Poc, int Planned, int Disabled, int LicenseGated, IReadOnlyDictionary<string, int> ByCategory, IReadOnlyDictionary<string, int> ByTargetVersion, int Candidate = 0);
public sealed record ProtocolMethodTemplate(string Code, string DisplayName, string Category, string Direction, string Input, string Output, string? Notes = null, string? HslMethod = null, IReadOnlyDictionary<string, string>? SampleRequest = null, IReadOnlyDictionary<string, string>? SampleResponse = null);
public sealed record ProtocolMethodInvocationRequest(string Method, string? Host = null, int? Port = null, string? Address = null, string? DataType = null, object? Value = null, IReadOnlyDictionary<string, string>? Parameters = null, bool DryRun = true);
public sealed record ProtocolMethodInvocationResult(bool Success, string Method, string Message, object? Result = null, string? Error = null);
public sealed record ProtocolMethodConfig(string Id, string Protocol, string Method, string DisplayName, string Direction, string Address, string DataType, string? Host, int? Port, bool Enabled, string RequestJson, string? SourceDraftId, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);
public sealed record UpsertProtocolMethodConfigRequest(string Protocol, string Method, string DisplayName, string Direction, string Address, string DataType, string? Host = null, int? Port = null, bool Enabled = true, string? RequestJson = null, System.Text.Json.JsonElement? Request = null, string? SourceDraftId = null);
public sealed record ProtocolMethodConfigEnabledUpdate(bool Enabled);
public sealed record ProtocolMethodConfigPointBindingRequest(string? DeviceCode = null, string? DeviceName = null, string? Host = null, int? Port = null, string? PointCode = null, int ScanIntervalMs = 1000, string? Unit = null, double Scale = 1, double Offset = 0, bool Enabled = true);
public sealed record ProtocolMethodConfigPointBindingResult(ProtocolMethodConfig Config, Device Device, PointDefinition Point, bool DeviceCreated, bool PointCreated);

public sealed record ProtocolAddressValidationRequest(string Address, string? DataType = null);
public sealed record ProtocolAddressValidationResult(string Protocol, string Address, bool Valid, string State, string? MatchedFormat = null, string? Error = null, IReadOnlyList<string>? Suggestions = null);
public sealed record ProtocolParameter(string Name, string DisplayName, string DataType, bool Required, string? DefaultValue = null, string? Description = null);
public sealed record ProtocolConnectionTestRequest(string Host, int Port, string? DeviceCode = null, IReadOnlyDictionary<string, string>? Parameters = null);
public sealed record DeviceConnectionTestRequest(string Code, string Name, string Protocol, string Host, int Port, IReadOnlyDictionary<string, string>? Parameters = null);
public sealed record ProtocolConnectionTestResult(string Protocol, string State, bool Supported, bool Connected, long ElapsedMs, string? Error = null);
public sealed record TelemetrySample(string DeviceId, string DeviceCode, string PointCode, string Address, string DataType, DateTime EventTimeUtc, object? Value, QualityCode Quality, string? Unit, long Sequence, string? Error = null);
public sealed record DiagnosticEvent(string Level, string EventId, string Message, DateTime TimestampUtc, string? DeviceId = null, string? CorrelationId = null);
public sealed record CreateDeviceRequest(string Code, string Name, string Protocol, string Host, int Port, bool Enabled = true);
public sealed record CreatePointRequest(string Code, string Address, string DataType, int ScanIntervalMs = 1000, string? Unit = null, double Scale = 1, double Offset = 0, bool Enabled = true);

// 协议适配器执行层：写点位请求与结果
public sealed record PointWriteRequest(string Code, string Address, string DataType, object? Value, double Scale = 1, double Offset = 0);
public sealed record PlcWriteResult(IReadOnlyDictionary<string, bool> Results, QualityCode Quality, string? Error = null);
// 单地址按数据类型读写（对应 HSL 文档中的 ReadBool/ReadInt16/ReadFloat/Write* 等方法）
public sealed record PlcValueReadResult(object? Value, QualityCode Quality, string? Error = null);
public sealed record PlcValueWriteResult(bool Success, QualityCode Quality, string? Error = null);
// 协议级单值读写请求（不依赖设备表，用于协议管理页直接测试读写能力）
public sealed record ProtocolValueReadRequest(string Host, int Port, string Address, string DataType, IReadOnlyDictionary<string, string>? Parameters = null);
public sealed record ProtocolValueWriteRequest(string Host, int Port, string Address, string DataType, object? Value, IReadOnlyDictionary<string, string>? Parameters = null);

// 凭证与授权：SQLite 仅存元数据与引用，密钥由系统钥匙串保存
public sealed record ManagedCredential(string Id, string Name, string ResourceType, string Host, int Port, string Username, string SecretSource, string SecretRef, bool Enabled, string Status, DateTime? LastVerifiedAtUtc, string LastError, string Notes, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);
public sealed record AssetCredentialBinding(string AssetKey, string CredentialId, string Capability, DateTime CreatedAtUtc);
public sealed record CredentialCreateRequest(string? Name = null, string? ResourceType = null, string? Host = null, int? Port = null, string? Username = null, string? Password = null, string? Notes = null, bool? Enabled = null, string? AssetKey = null, string? Capability = null);
public sealed record CredentialUpdateRequest(string? Name = null, string? ResourceType = null, string? Host = null, int? Port = null, string? Username = null, string? Password = null, string? Notes = null, bool? Enabled = null);
public sealed record CredentialBindingRequest(string? AssetKey = null, string? Capability = null);
public sealed record CredentialBindingView(string AssetKey, string CredentialId, string Capability, DateTime CreatedAtUtc);
public sealed record CredentialView(string Id, string Name, string ResourceType, string Host, int Port, string Username, string SecretSource, string SecretRef, bool Enabled, string Status, DateTime? LastVerifiedAtUtc, string LastError, string Notes, bool ReadOnly, bool LoginSupported, IReadOnlyList<CredentialBindingView> Bindings, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);
public sealed record CredentialResourceType(string Code, string Label, int DefaultPort, bool LoginSupported, string Hint);
public sealed record CredentialStats(int Total, int Enabled, int Authorized, int Failed, int Unverified, int BoundAssets, bool EnvFallbackConfigured);
public sealed record RouterSessionInfo(string Source, string CredentialId, string CredentialName, bool Configured, bool Connected, string LastWarning, DateTime? LastVerifiedAtUtc);
public sealed record CredentialListResponse(IReadOnlyList<CredentialView> Items, IReadOnlyList<CredentialBindingView> Bindings, CredentialStats Stats, IReadOnlyList<CredentialResourceType> ResourceTypes, RouterSessionInfo RouterSession);

