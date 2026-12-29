using PlantProfile.Contracts;

namespace PlantProfile.Core;

public interface IProtocolCatalog
{
    IReadOnlyCollection<ProtocolCapability> List();
    ProtocolSummary Summary();
    ProtocolCapability? Get(string code);
    ProtocolAddressValidationResult ValidateAddress(string code, ProtocolAddressValidationRequest request);
}
public interface IPlcDriver
{
    string Protocol { get; }
    Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken);
    Task<PlcReadResult> ReadAsync(Device device, IReadOnlyCollection<PointDefinition> points, CancellationToken cancellationToken);
}
public sealed record PlcReadResult(IReadOnlyDictionary<string, object?> Values, QualityCode Quality, string? Error = null);

// 协议适配器执行层：在 IPlcDriver 之上扩展“写”与“单地址按数据类型读写”，
// 对应 HSL 文档中的 ReadBool/ReadInt16/ReadInt32/ReadFloat/ReadString/Write* 等方法。
// HSL 类型不暴露给上层；适配器内部把 HSL 方法语义封装为本接口的统一调用。
public interface IProtocolAdapter : IPlcDriver
{
    // 批量写点位（对应一批 WriteInt16/WriteBool/Write 调用）
    Task<PlcWriteResult> WriteAsync(Device device, IReadOnlyCollection<PointWriteRequest> points, CancellationToken cancellationToken);
    // 单地址按数据类型读（dataType 取标准类型名：Bool/Int16/UInt16/Int32/UInt32/Float32/Float64/String/Bytes）
    Task<PlcValueReadResult> ReadValueAsync(Device device, string address, string dataType, CancellationToken cancellationToken);
    // 单地址按数据类型写
    Task<PlcValueWriteResult> WriteValueAsync(Device device, string address, object value, string dataType, CancellationToken cancellationToken);
}
public interface ICollectorCoordinator
{
    IReadOnlyCollection<CollectorStatus> GetStatuses();
    Task<CollectorStatus> StartAsync(string deviceId, CancellationToken cancellationToken);
    Task<CollectorStatus> StopAsync(string deviceId, CancellationToken cancellationToken);
    IReadOnlyCollection<TelemetrySample> GetLatest(string deviceId);
}
public interface IMqttOutboxRuntime
{
    MqttConfig GetConfig();
    MqttConfig SaveConfig(MqttConfigUpdate config);
    MqttStatus GetStatus();
    Task<MqttConnectionTestResult> TestConnectionAsync(MqttConfigUpdate config, CancellationToken cancellationToken);
    void Enqueue(IReadOnlyCollection<TelemetrySample> samples);
    IReadOnlyList<OutboxMessage> ListMessages(string? state = null);
    OutboxSummary GetSummary();
    OutboxFlushResult Flush(int? maxBatch = null);
}
public interface IConfigurationStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<long> GetConfigVersionAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Device>> ListDevicesAsync(CancellationToken cancellationToken);
    Task<Device?> GetDeviceAsync(string id, CancellationToken cancellationToken);
    Task<IReadOnlyList<PointDefinition>> ListPointsAsync(string deviceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProtocolMethodConfig>> ListProtocolMethodConfigsAsync(CancellationToken cancellationToken);
    Task<ProtocolMethodConfig> UpsertProtocolMethodConfigAsync(UpsertProtocolMethodConfigRequest request, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<ProtocolMethodConfig> SetProtocolMethodConfigEnabledAsync(string id, bool enabled, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task DeleteProtocolMethodConfigAsync(string id, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<Device> AddDeviceAsync(CreateDeviceRequest request, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<PointDefinition> AddPointAsync(string deviceId, CreatePointRequest request, long expectedVersion, string actor, CancellationToken cancellationToken);
}
