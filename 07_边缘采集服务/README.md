# 边缘采集服务（规划）

建议的 .NET 解决方案项目：

- `PlantProfile.Agent`：Worker Service、调度、生命周期和本地 API。
- `PlantProfile.Core`：设备、点位、采集任务、质量码、Outbox 等领域模型。
- `PlantProfile.Contracts`：PLC 读点结果、标准遥测事件、MQTT 回执 DTO。
- `PlantProfile.Infrastructure`：SQLite、MQTT 客户端、日志、密钥和迁移。
- `PlantProfile.Protocols.Hsl`：HSL 适配器；只实现 `IPlcDriver`。

V0.1 只创建解决方案和最小健康链路；V0.2 才锁定 HSL 包版本并加入协议实现。

