# 本地 API（草案）

| API | 用途 |
|---|---|
| `GET /api/health` | 服务、SQLite、MQTT 和驱动运行状况 |
| `GET/POST /api/devices` | 设备连接配置 |
| `GET/POST /api/devices/{id}/points` | 采集点配置 |
| `POST /api/collectors/{id}/start` | 启停采集任务 |
| `GET /api/mqtt/status` | MQTT 会话和 Outbox 状态 |
| `GET /api/diagnostics/stream` | WebSocket 实时诊断流 |

V0.1 先实现健康和只读状态；写操作必须有配置版本、审计记录和权限校验。



## V0.2 新增

- GET /api/devices/{id}/latest：读取指定设备最近一次采集样本。
- 设备 protocol 使用 modbus-tcp 时，Agent 会通过 Modbus TCP 读取点位。支持 hr:0、ir:0、coil:0、di:0 和 4xxxx/3xxxx 地址。
- 支持 UInt16、Int16、UInt32、Int32、Float32、Bool。

## V0.3 协议管理接口

- `GET /api/protocols`：返回内置协议能力矩阵，用于协议管理页、设备新增页和点位配置校验。
- `GET /api/protocols/{code}`：返回单个协议能力详情。
- `POST /api/protocols/{code}/test-connection`：按协议模板测试连接。当前已实现驱动的协议会调用 `IPlcDriver.CheckConnectionAsync`；尚未实现驱动的协议会返回可诊断的 unsupported/disabled 结果。

### ProtocolCapability 关键字段

| 字段 | 说明 |
|---|---|
| `code` | 协议编码，如 `modbus-tcp`、`siemens-s7`。 |
| `defaultPort` | 默认端口。 |
| `implementationStatus` | `implemented`、`poc`、`planned`。 |
| `enabled` | 当前版本是否允许在配置中选择。 |
| `parameters` | 连接参数模板，如 host、port、rack、slot、unitId。 |
| `dataTypes` | 点位支持的数据类型。 |
| `addressFormats` | 地址格式示例和校验依据。 |
| `targetVersion` | 计划落地版本。 |
| `licenseGate` | 许可证或第三方依赖闸门。 |



### 胡工物联协议模板封装

协议管理已加入 `hugong-iot` 能力模板，用于承接用户提供的胡工物联 SDK/API 方法封装。

当前已登记的连接参数包括：

- `endpoint`：胡工物联平台/API/网关地址。
- `appKey`：应用标识。
- `appSecret`：应用密钥，后续进入凭据保险箱，不应明文落库。
- `productKey`：产品或物模型标识。
- `deviceSn`：设备序列号。
- `timeoutMs`：SDK/API 调用超时。

当前已登记的方法能力包括：

- `connect`：建立平台/网关连接。
- `getDeviceStatus`：读取设备在线状态。
- `readProperty`：读取物模型属性。
- `writeCommand`：下发控制命令，当前仅登记能力，默认不开放写入。
- `parsePayload`：解析上报报文并转换为内部 `TelemetrySample`。
- `subscribeEvent`：订阅设备事件。

地址/方法标识校验支持：`method:*`、`property:*`、`telemetry:*`、`event:*`、`json:$.path`。真实 SDK 调用适配器待胡工物联资料、DLL/NuGet 包或 API 文档路径确认后接入。

### 地址校验请求示例

```json
{
  "address": "hr:0",
  "dataType": "UInt16"
}
```

成功示例：

```json
{
  "protocol": "modbus-tcp",
  "address": "hr:0",
  "valid": true,
  "state": "valid",
  "matchedFormat": "hr:n",
  "error": null,
  "suggestions": ["hr:0", "ir:0", "coil:0", "di:0", "40001", "30001", "10001"]
}
```

### 连接测试请求示例

```json
{
  "host": "127.0.0.1",
  "port": 1502,
  "deviceCode": "TEST-MODBUS",
  "parameters": {
    "unitId": "1"
  }
}
```
## V0.3 设备连接测试接口

- `POST /api/devices/test-connection`：按设备表单输入测试连接，不写入设备配置库。用于“新增/编辑设备”保存前验证协议、主机和端口是否可用。

请求示例：

```json
{
  "code": "PLC-MB-TEST",
  "name": "测试 Modbus 设备",
  "protocol": "modbus-tcp",
  "host": "127.0.0.1",
  "port": 1502,
  "parameters": {
    "unitId": "1"
  }
}
```

返回结果复用 `ProtocolConnectionTestResult`，包含 `supported`、`connected`、`elapsedMs` 和 `error`。
## V0.3 本机 Console 设备保存接口

- `POST /api/console/devices`：供本机浏览器控制台/WPF 控制台新增设备使用。该接口只允许 `127.0.0.1` 或 `localhost` 回环访问，不在浏览器前端暴露 `X-Edge-Api-Key`。
- 服务端会自动读取当前 `ConfigVersion` 并调用配置存储写入设备，保存成功后配置版本递增。
- 现场版仍需替换为更完整的桌面端授权/会话机制；该接口仅用于 V0.3 本机控制台联调。

请求体同 `CreateDeviceRequest`：

```json
{
  "code": "PLC-MB-007",
  "name": "7# 注塑机主控",
  "protocol": "modbus-tcp",
  "host": "127.0.0.1",
  "port": 1502,
  "enabled": true
}
```
## V0.3 本机 Console 点位保存接口

- `POST /api/console/devices/{id}/points`：供本机浏览器控制台/WPF 控制台为已保存设备新增点位使用。
- 该接口只允许 `127.0.0.1` 或 `localhost` 回环访问，不在浏览器前端暴露 `X-Edge-Api-Key`。
- 服务端会自动读取当前 `ConfigVersion` 并写入点位，保存成功后配置版本递增。

请求体同 `CreatePointRequest`：

```json
{
  "code": "Temperature_01",
  "address": "hr:0",
  "dataType": "UInt16",
  "scanIntervalMs": 1000,
  "unit": "℃",
  "scale": 1,
  "offset": 0,
  "enabled": true
}
```
## V0.3 采集监控联调接口

浏览器控制台和 WPF 控制台的“采集监控”页面已接入以下本地 Agent 接口：

- `GET /api/collectors`：读取所有采集任务状态，用于渲染运行中任务、累计采样数、最近采样时间和故障任务。
- `POST /api/collectors/{id}/start`：按设备 ID 启动采集任务。
- `POST /api/collectors/{id}/stop`：按设备 ID 停止采集任务。
- `GET /api/devices/{id}/latest`：读取指定设备最近一次采集样本，用于实时采集数据表。

本轮联调验证样例：`PLC-WEB-200614` 使用 `modbus-tcp` 连接本地仿真器 `127.0.0.1:1502`，点位 `TEMP_202057 / hr:0 / UInt16` 可读到最新值 `100`，质量码为 `Good`。
## V0.4 前置：MQTT / Outbox 联调接口

本轮已完成 MQTT/Outbox 的本地联调能力：支持配置、状态、采集入队、队列查看、local-simulated 模拟 flush，并内置基础 MQTT 3.1.1 发布器用于本机 Broker 联调。

- `GET /api/mqtt/config`：读取当前 MQTT 配置。
- `POST /api/console/mqtt/config`：本地 Console 保存 MQTT 配置，仅允许回环访问。
- `GET /api/mqtt/status`：读取 MQTT 运行态、Broker、待发 Outbox 数和最近发布时间。
- `POST /api/mqtt/test-connection`：按配置进行连接测试；`local-simulated` 表示本地模拟模式，不连接外部 Broker。
- `GET /api/outbox/summary`：读取待发、重试、死信、已发布数量。
- `GET /api/outbox/messages?state=pending`：读取 Outbox 消息列表，可按状态过滤。
- `POST /api/outbox/flush`：按批量大小执行 flush；`local-simulated` 模式下将待发消息标记为 `published`；Broker 为 `localhost`、`127.0.0.1`、`::1` 或配置在 `allowedBrokerHosts` 白名单内时，会尝试 MQTT 3.1.1 `CONNECT` + `PUBLISH`，支持 QoS 0/1 与用户名/密码认证。未进入白名单的外部 Broker 会返回 `mqtt-blocked`，避免遥测数据被误发。

联调样例：设备 `MQTT-MB-213930`、点位 `TEMP_OUTBOX / hr:0 / UInt16` 从本地 Modbus 仿真器读到值 `100`，自动进入 Outbox，随后 `POST /api/outbox/flush` 将 3 条消息从 `pending` 更新为 `published`。
### MQTT 发布安全边界

- TLS 使用系统默认证书校验，不做“信任所有证书”的绕过。
- 真实发布默认仅允许本机 Broker；外部 Broker 必须显式加入 `allowedBrokerHosts` 白名单，避免未授权外发遥测数据。
- 已支持用户名/密码配置；密码仅用于运行时连接，不会通过 `GET /api/mqtt/config` 回显。`password` 留空表示保持原密码，`clearPassword=true` 表示清除已保存密码。`allowedBrokerHosts` 用于开放指定外部 Broker 的测试和发布。`客户端证书/CA` 仍属于下一步证书策略。