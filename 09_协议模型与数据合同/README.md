# 协议模型与数据合同

## 内部模型

`Device`、`ConnectionProfile`、`PointDefinition`、`PlcReadResult<T>`、`StandardizedTelemetry`、`QualityCode`、`OutboxMessage`。

## MQTT 主题建议

`/{tenantId}/{factoryCode}/edge/{edgeNodeCode}/telemetry/{schemaVersion}`

Payload 至少包含 `tenantId/factoryCode/deviceCode/pointCode/eventTime/sequence/value/quality/idempotencyKey`。主题、字段和版本由数据治理平台消息模型最终冻结。

