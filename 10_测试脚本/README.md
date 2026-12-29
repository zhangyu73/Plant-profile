# 测试策略

- 单元测试：地址解析、类型转换、缩放、质量码、幂等键、重试退避。
- 协议测试：Modbus TCP、Siemens S7、Omron FINS 仿真器及现场 PLC。
- 集成测试：SQLite Outbox、MQTT TLS/QoS1、数据治理接入回执。
- 故障测试：PLC 断电、网络中断、Broker 重启、磁盘满、服务强杀和时钟偏差。
- 发布门禁：V0.2 起每种协议必须有可重复测试脚本和结果归档；V1.0 需 72 小时 soak。

