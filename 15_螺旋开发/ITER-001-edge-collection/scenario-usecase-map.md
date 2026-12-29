# 场景—用例映射

| ID | 类型 | 内容 | 状态 |
|---|---|---|---|
| SCN-IOT-001 | 场景 | 工厂 PLC 数据采集与 MQTT 标准上报 | confirmed |
| UC-IOT-001 | 用例 | 配置工厂、边缘节点、设备和 PLC 连接 | confirmed |
| UC-IOT-002 | 用例 | 按点位周期采集并返回类型化结果 | confirmed |
| UC-IOT-003 | 用例 | 标准化质量、单位、时间和幂等键后发布 MQTT | confirmed |
| UC-IOT-004 | 用例 | 网络中断后本地缓存、补传并处理回执 | confirmed |
| UC-IOT-005 | 用例 | 数据治理平台下发配置并查看心跳 | inferred |

## 业务链路

`SCN-IOT-001 → UC-IOT-001 → UC-IOT-002 → UC-IOT-003 → UC-IOT-004 → UC-IOT-005`

来源证据：数据治理平台 `07_边缘接入代码` 的 Suite V1.3 标准化节点和 `06_数据库脚本/V1.3_iot_control.sql` 控制面表；边缘运行时点位模型尚待本项目 V0.1/V0.2 建立。

