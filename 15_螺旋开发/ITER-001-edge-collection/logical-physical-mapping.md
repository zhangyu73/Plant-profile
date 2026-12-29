# 逻辑—物理映射

| 逻辑对象 | 来源/目标 | 物理承载 | 状态 | 说明 |
|---|---|---|---|---|
| LT-dg_iot_protocol_template | 数据治理平台 | `dg_iot_protocol_template` | confirmed | 协议模板和能力声明 |
| LT-dg_iot_message_schema | 数据治理平台 | `dg_iot_message_schema` | confirmed | 标准消息合同 |
| LT-dg_iot_edge_node | 数据治理平台 | `dg_iot_edge_node` | confirmed | 边缘节点控制面身份 |
| LT-dg_iot_normalization_rule | 数据治理平台 | `dg_iot_normalization_rule` | confirmed | 标准化规则 |
| LT-dg_iot_ingest_policy | 数据治理平台 | `dg_iot_ingest_policy` | confirmed | 接入与持久化策略 |
| LT-dg_iot_ingest_receipt | 数据治理平台 | `dg_iot_ingest_receipt` | confirmed | 控制面接入回执 |
| LT-edge-device | 边缘采集平台 | SQLite `Device`（V0.1） | inferred | 现场设备与连接配置 |
| LT-edge-point | 边缘采集平台 | SQLite `PointDefinition`（V0.1） | inferred | PLC 地址、类型、周期和单位 |
| LT-edge-outbox | 边缘采集平台 | SQLite `OutboxMessage`（V0.1） | inferred | 离线缓存和补传 |

本迭代不新增数字工厂业务表；若场景需要业务字段，按字段缺口反馈流程回写数据治理逻辑模型。

