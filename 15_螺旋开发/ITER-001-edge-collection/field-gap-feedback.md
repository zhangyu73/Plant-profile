# 字段与模型缺口反馈

| 缺口 ID | 发现 | 影响 | 证据/状态 | 建议反馈 |
|---|---|---|---|---|
| GAP-IOT-001 | 控制面边缘节点与本地 Agent 身份/注册凭据的绑定规则未冻结 | 无法安全下发配置 | inferred / pending_review | 在 V0.6 冻结注册、轮换和吊销协议 |
| GAP-IOT-002 | `dg_iot_protocol_template` 有能力 JSON，但尚无 HSL 包版本/许可证清单字段 | 交付审计不完整 | inferred / pending_review | 增加能力清单元数据或外部制品清单 |
| GAP-IOT-003 | V1.3 控制面 DDL 未提供点位级 PLC 地址、数据类型和扫描周期表 | 现场点位无法完整回放 | confirmed / pending_review | V0.1 先存边缘 SQLite；V0.6 评估是否上收标准模型 |
| GAP-IOT-004 | MQTT 接收回执与边缘 Outbox 消息的关联字段需双方统一 | 补传可能重复或无法追踪 | inferred / pending_review | 统一 `idempotencyKey`、`sourceMessageId` 和 receipt 状态 |

反馈原则：只提交可复现的字段/关系缺口；先标记 `pending_review`，经数据治理平台和数字工厂平台共同确认后再建模和迁移。

