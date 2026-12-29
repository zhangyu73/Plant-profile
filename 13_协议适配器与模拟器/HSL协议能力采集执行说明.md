# HSL 协议能力采集执行说明

> 目的：从 HslCommunication API 文档网站整理本地协议能力库，供本项目协议管理页面、设备配置、点位配置和后续 HSL 适配器调用使用。

## 1. 来源网站

- 起始地址：http://api.hslcommunication.cn/html/c136d3de-eab7-9b0f-4bdf-d891297c8018.htm#!
- 来源名称：HslCommunication Library Document
- 处理目标：不要直接复制整站 HTML；只抽取我们产品需要的结构化协议能力元数据，并保留来源链接。

## 2. 最终需要交付的标准文件

请在本项目内交付以下文件：

```text
09_协议模型与数据合同/hsl-protocol-catalog.json
09_协议模型与数据合同/hsl-protocol-source-index.json
13_协议适配器与模拟器/HSL协议能力采集报告.md
```

其中：

- `hsl-protocol-catalog.json`：协议能力主文件，后续会导入 `ProtocolCatalog` 或数据库。
- `hsl-protocol-source-index.json`：来源索引，记录每个协议/类/方法来自哪个 HSL 文档页面。
- `HSL协议能力采集报告.md`：人工检查报告，说明采集范围、未确认项、许可证风险和推荐接入顺序。

## 3. 采集范围

优先整理以下常用工业协议：

| 优先级 | 厂商/协议 | HSL 常见类名示例 | 本地协议编码建议 |
|---|---|---|---|
| P0 | Modbus TCP | `ModbusTcpNet` | `modbus-tcp` |
| P0 | Siemens S7 | `SiemensS7Net` | `siemens-s7` |
| P0 | Mitsubishi MC | `MelsecMcNet` | `mitsubishi-mc` |
| P0 | Omron FINS | `OmronFinsNet` | `omron-fins` |
| P1 | Allen-Bradley | `AllenBradleyNet` | `allen-bradley` |
| P1 | Keyence | 以文档实际类名为准 | `keyence-*` |
| P1 | Panasonic | 以文档实际类名为准 | `panasonic-*` |
| P2 | Robot / CNC / 其他设备 | 以文档实际类名为准 | 按设备类型命名 |

不要凭印象补类名。每一个类名、方法名、地址格式都必须能追溯到 HSL 文档页面。

## 4. 主文件结构

`hsl-protocol-catalog.json` 顶层结构如下：

```json
{
  "schemaVersion": "hsl-protocol-catalog.v1",
  "source": {
    "name": "HslCommunication Library Document",
    "rootUrl": "http://api.hslcommunication.cn/html/c136d3de-eab7-9b0f-4bdf-d891297c8018.htm#!",
    "capturedAt": "YYYY-MM-DDTHH:mm:ss+08:00",
    "hslPackageVersion": "待确认"
  },
  "protocols": []
}
```

每个 `protocols[]` 元素必须包含：

```json
{
  "code": "siemens-s7",
  "name": "Siemens S7",
  "vendor": "Siemens",
  "category": "industrial-ethernet",
  "hsl": {
    "namespace": "待从文档确认",
    "className": "SiemensS7Net",
    "constructorSummary": "填写构造参数摘要",
    "sourceUrl": "填写该类文档 URL"
  },
  "defaultPort": 102,
  "implementationStatus": "candidate",
  "enabled": true,
  "parameters": [],
  "dataTypes": [],
  "addressFormats": [],
  "operations": [],
  "examples": [],
  "licenseGate": "HSL 商用许可待确认",
  "notes": "待 POC 后进入 implemented"
}
```

## 5. 字段标准

### 5.1 `implementationStatus`

只能使用以下值：

- `documented`：文档已采集，但尚未验证。
- `candidate`：文档清楚，适合进入适配器 POC。
- `poc`：已在本项目做过连接/读点 POC。
- `implemented`：已接入本项目 `IPlcDriver` 并通过回归。
- `blocked`：许可证、依赖、设备或资料缺失导致不能接入。

### 5.2 `parameters`

连接参数统一格式：

```json
{
  "name": "host",
  "displayName": "主机/IP",
  "dataType": "string",
  "required": true,
  "defaultValue": null,
  "description": "PLC 或网关 IP 地址"
}
```

常见参数命名规范：

- `host`
- `port`
- `station`
- `rack`
- `slot`
- `unitId`
- `network`
- `plcType`
- `timeoutMs`
- `connectTimeoutMs`
- `receiveTimeoutMs`

### 5.3 `dataTypes`

使用本项目标准类型名：

```text
Bool
Int16
UInt16
Int32
UInt32
Int64
UInt64
Float32
Float64
String
Bytes
Json
```

如果 HSL 方法名为 `ReadInt16`，本地数据类型填 `Int16`。

### 5.4 `addressFormats`

只保存格式和示例，不保存长篇说明。例如：

```json
[
  "DB1.DBX0.0",
  "DB1.DBW4",
  "DB1.DBD8",
  "M0.0",
  "I0.0",
  "Q0.0"
]
```

### 5.5 `operations`

每个可调用方法整理为：

```json
{
  "code": "ReadInt16",
  "displayName": "读取 Int16",
  "category": "read",
  "direction": "read",
  "input": "address",
  "output": "OperateResult<short>",
  "hslMethod": "ReadInt16",
  "localDataType": "Int16",
  "supportsBatch": false,
  "sourceUrl": "该方法文档 URL",
  "notes": "如有异步/批量重载，在 notes 说明"
}
```

`category` 建议值：

- `connection`
- `read`
- `write`
- `batch-read`
- `batch-write`
- `parser`
- `diagnostic`
- `server`
- `client`

`direction` 建议值：

- `read`
- `write`
- `request`
- `subscribe`
- `parse`
- `diagnostic`

## 6. 来源索引文件

`hsl-protocol-source-index.json` 用于追溯，不参与运行时调用。结构：

```json
{
  "schemaVersion": "hsl-source-index.v1",
  "rootUrl": "http://api.hslcommunication.cn/html/c136d3de-eab7-9b0f-4bdf-d891297c8018.htm#!",
  "pages": [
    {
      "url": "具体类或方法页面 URL",
      "title": "页面标题",
      "kind": "namespace|class|method|example",
      "relatedProtocolCode": "siemens-s7",
      "relatedClassName": "SiemensS7Net",
      "capturedAt": "YYYY-MM-DDTHH:mm:ss+08:00"
    }
  ]
}
```

## 7. 采集步骤

1. 打开 HSL 根文档页面。
2. 从左侧菜单进入厂商/协议命名空间。
3. 找到具体通信类，例如 `SiemensS7Net`、`MelsecMcNet`、`OmronFinsNet`。
4. 记录类名、命名空间、构造函数、默认端口、连接参数。
5. 进入方法列表，重点整理：
   - `Read*`
   - `Write*`
   - 批量读取/写入
   - 连接、关闭、诊断相关方法
   - 地址转换/解析方法
6. 从示例代码中抽取地址格式和典型调用方式。
7. 生成 `hsl-protocol-catalog.json`。
8. 生成 `hsl-protocol-source-index.json`。
9. 写 `HSL协议能力采集报告.md`，标记已确认、待确认、风险项。

## 8. 采集质量要求

每个 P0 协议至少要有：

- 1 个协议条目。
- 1 个 HSL 类名。
- 3 个以上连接参数。
- 5 个以上读方法或通用读能力。
- 3 个以上写方法或通用写能力。
- 3 个以上地址格式示例。
- 1 个来源页面 URL。
- 1 段备注说明接入风险。

每个方法必须有来源 URL。无法确认的方法不要写入 `operations`，放到采集报告的“待确认”部分。

## 9. 不要做的事

- 不要复制整篇 HSL 文档正文。
- 不要复制大段示例代码。
- 不要把 HSL 的授权码、许可证、密钥写入仓库。
- 不要把 `implementationStatus` 直接标成 `implemented`，除非本项目已经接入并通过回归。
- 不要让业务代码直接依赖 HSL 类名；HSL 类名只放在适配器层和能力目录里。

## 10. 交付后本项目如何使用

我拿到标准文件后，会继续做：

1. 将 `hsl-protocol-catalog.json` 导入/转换为本地 `ProtocolCatalog`。
2. 在协议管理页面展示 HSL 类名、方法清单、地址规则、许可证闸门。
3. 为 P0 协议生成适配器骨架。
4. 用 `IPlcDriver` 统一封装 HSL 调用。
5. 逐个协议做连接测试、读点测试、错误映射和质量码转换。

## 11. 可直接给其他对话使用的任务说明

请访问 HslCommunication API 文档网站，从左侧菜单中整理工业协议能力。不要复制整站 HTML，只提取结构化元数据。请按本文件要求输出：

```text
09_协议模型与数据合同/hsl-protocol-catalog.json
09_协议模型与数据合同/hsl-protocol-source-index.json
13_协议适配器与模拟器/HSL协议能力采集报告.md
```

优先处理 Modbus TCP、Siemens S7、Mitsubishi MC、Omron FINS、Allen-Bradley、Keyence、Panasonic。每个协议记录 HSL 类名、命名空间、构造参数、连接参数、默认端口、读写方法、地址格式、数据类型映射、来源 URL、许可证/风险备注。所有方法必须能追溯到具体 HSL 文档页面，不能凭经验猜测。
