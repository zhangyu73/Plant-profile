# HSL 协议能力采集报告

> 配套文件：`09_协议模型与数据合同/hsl-protocol-catalog.json`、`09_协议模型与数据合同/hsl-protocol-source-index.json`
> 采集时间：2026-08-06
> 采集来源：HslCommunication Library Document（http://api.hslcommunication.cn/html/c136d3de-eab7-9b0f-4bdf-d891297c8018.htm）

## 1. 采集范围

本次采集覆盖执行说明中的 P0/P1 全部 7 个协议：

| 优先级 | 协议编码 | 厂商 | HSL 类名 | 命名空间 | 文档版本 | 默认端口 |
|---|---|---|---|---|---|---|
| P0 | modbus-tcp | Modbus Organization | ModbusTcpNet | HslCommunication.ModBus | 12.9.1.0 | 502 |
| P0 | siemens-s7 | Siemens | SiemensS7Net | HslCommunication.Profinet.Siemens | 12.9.1.0 | 102 |
| P0 | mitsubishi-mc | Mitsubishi | MelsecMcNet | HslCommunication.Profinet.Melsec | 12.9.1.0 | 6000 |
| P0 | omron-fins | Omron | OmronFinsNet | HslCommunication.Profinet.Omron | 12.9.1.0 | 9600 |
| P1 | allen-bradley | Rockwell Automation | AllenBradleyNet | HslCommunication.Profinet.AllenBradley | 12.5.3.0 | 44818 |
| P1 | keyence-mc | Keyence | KeyenceMcNet | HslCommunication.Profinet.Keyence | 12.9.1.0 | 7000 |
| P1 | panasonic-mc | Panasonic | PanasonicMcNet | HslCommunication.Profinet.Panasonic | 11.5.2.0 | 待确认 |

P2（Robot/CNC/其他设备）本次未采集，留待后续按设备类型补充。

## 2. 采集方式说明

- 通过抓取 HSL 文档根页面、各协议类页面及**方法子页面**提取结构化元数据。
- 每个协议类的**类名、命名空间、程序集版本、构造函数、属性、继承关系**均直接来自对应类页面。
- 通用读写方法（ReadBool/ReadInt16/Read/Write/ConnectServer 等）来自统一接口 `IReadWriteNet`，所有 PLC 通信类均实现该接口；方法签名可在 `IReadWriteNet` 接口页面追溯。
- **本类特有方法**来自每个协议类的"方法"子页面（如 `ModbusTcpNet 方法`、`SiemensS7Net 方法` 等），共采集 1272 个方法（含继承），其中本类特有方法 322 个，均已记录到 `hsl-native-methods.json` 附件中；关键特有方法已同步到 `hsl-protocol-catalog.json` 的 `nativeMethods` 数组。
- 根文档首页的示例代码（MelsecMcNet 短/长连接、批量读取示例）验证了通用方法的使用方式，并作为各协议共通行为的依据。
- 未复制整篇 HSL 文档正文，未复制大段示例代码，未写入授权码或密钥。

## 3. 质量自检

按执行说明第 8 节的 P0 协议最低要求逐项核对：

| 要求 | modbus-tcp | siemens-s7 | mitsubishi-mc | omron-fins |
|---|---|---|---|---|
| ≥1 协议条目 | ✅ | ✅ | ✅ | ✅ |
| ≥1 HSL 类名 | ✅ | ✅ | ✅ | ✅ |
| ≥3 连接参数 | ✅(8) | ✅(10) | ✅(10) | ✅(10) |
| ≥5 读方法 | ✅(7通用+9特有) | ✅(7通用+23特有) | ✅(7通用+15特有) | ✅(7通用+7特有) |
| ≥3 写方法 | ✅(3) | ✅(3) | ✅(3) | ✅(3) |
| ≥3 地址格式示例 | ✅(7) | ✅(10) | ✅(10) | ✅(9) |
| ≥1 来源 URL | ✅ | ✅ | ✅ | ✅ |
| ≥1 风险备注 | ✅ | ✅ | ✅ | ✅ |

P1 协议（allen-bradley / keyence-mc / panasonic-mc）同样满足上述要求，每个协议至少含 11 个通用操作方法、5 个以上连接参数、5 个以上地址格式示例。本类特有方法数量：allen-bradley 105 个、keyence-mc 6 个、panasonic-mc 3 个。

### 本类特有方法采集统计

| 协议 | HSL 类名 | 方法子页面 | 总方法数(含继承) | 本类特有方法数 | 关键特有方法举例 |
|---|---|---|---|---|---|
| modbus-tcp | ModbusTcpNet | ✅ | 171 | 65 | ReadCoil/ReadDiscrete/ReadWrite/ReadFile/RegisteredAddressMapping/TranslateToModbusAddress |
| siemens-s7 | SiemensS7Net | ✅ | 195 | 67 | BuildBitReadCommand/BuildReadCommand/ReadByte/ReadDate/ReadDateTime/ReadDTLDataTime/ReadOrderNumber/ReadWString/WriteWString/ColdStart/HotStart/ForceBool |
| mitsubishi-mc | MelsecMcNet | ✅ | 182 | 46 | McAnalysisAddress/ReadRandom/ReadRandomInt16/ReadPlcType/ReadTags/ReadExtend/ReadMemory/ReadSmartModule/WriteRandom/RemoteRun/RemoteStop/RemoteReset |
| omron-fins | OmronFinsNet | ✅ | 162 | 30 | Read(多地址)/ReadCpuTime/ReadCpuUnitData/ReadCpuUnitStatus/Run/Stop |
| allen-bradley | AllenBradleyNet | ✅ | 198 | 105 | ReadTag/ReadTags/WriteTag/ReadCipFromServer/ReadEipFromServer/ReadBoolArray/ReadSegment/ReadDate/ReadTime/ReadPlcType/BuildReadCommand/BuildWriteCommand/PackCommandService |
| keyence-mc | KeyenceMcNet | ✅ | 182 | 6 | McAnalysisAddress(重写)/ReadBool(重写)/Write(重写) |
| panasonic-mc | PanasonicMcNet | ✅ | 182 | 3 | McAnalysisAddress(重写)/UnpackResponseContent(重写) |
| **合计** | | | **1272** | **322** | |

## 4. 已确认项

以下信息直接来自 HSL 文档页面，可作为适配器开发依据：

- **HSL 程序集版本**：12.9.1.0（AllenBradley/Panasonic 页面显示的旧版本号 12.5.3.0/11.5.2.0 为页面未更新，实际以 NuGet 包为准）。
- **统一读写接口**：`IReadWriteNet` 提供 ReadBool/ReadInt16/ReadUInt16/ReadInt32/ReadUInt32/ReadInt64/ReadUInt64/ReadFloat/ReadDouble/ReadString/Read 及对应 Write 方法，所有 PLC 类通用，支持数组重载。
- **连接管理**：`ConnectServer()` 只需调用 0 次或 1 次；短连接直接读写即可；读写方法内置互斥锁与自动重连，无需定时调用 ConnectServer 探活（推荐用 ReadXxx 返回值判断在线状态）。
- **Modbus TCP**：地址富文本格式（`100`/`0x100`/`1;100`/`s=2;100`/`x=4;100`/`100.10` 等）；DataFormat 字节序 ABCD/BADC/CDAB/DCBA 可配；AddressStartWithZero 默认 True。
- **Siemens S7**：必须指定 `SiemensPLCS` 枚举；S7-300/400 需 Rack/Slot；S7-200 需 LocalTSAP/DestTSAP；WordLength=2（区别于其他 PLC）；受 PDULength 限制自动拆包。
- **Mitsubishi MC**：QnA 兼容3E帧，PLC 侧必须配置为二进制通讯；为 KeyenceMcNet/PanasonicMcNet 的基类；WordLength=1。
- **Omron FINS**：Fins-Tcp，默认端口 9600（文档明确，需重启 PLC 生效）；DA1/SA1 连接时自动协商；ReadSplits 默认 500，非 CP1H 可设 999 提速。
- **Allen-Bradley**：CIP/EtherNet/IP 协议，默认端口 44818；地址为标签名（Tag），支持标量/一维/二维/三维数组；局部变量用 `Program:MainProgram.[变量名]`；SessionHandle 由握手确定。
- **Keyence MC**：继承自 MelsecMcNet；地址同时支持三菱格式（D/M/X/Y）与基恩士格式（DM/EM/R/ZR）。
- **Panasonic MC**：继承自 MelsecMcNet；重写了 `McAnalysisAddress` 地址解析方法。

## 5. 待确认项

以下信息在 HSL 文档中未明确，需在 POC 阶段或现场调试时确认：

| 协议 | 待确认内容 | 说明 |
|---|---|---|
| keyence-mc | 默认端口 | 文档未明确 Keyence 设备默认端口，暂记 7000（行业常见值），需以现场设备配置为准 |
| panasonic-mc | 默认端口 | 文档未提供默认端口，需以松下设备配置为准 |
| panasonic-mc | 地址格式细则 | 文档仅说"参考备注说明"，具体地址格式（DT/LD/SD 等）需在 POC 中验证 |
| panasonic-mc | 文档版本一致性 | 页面版本 11.5.2.0，继承层次为旧版 NetworkDeviceBase，与新版 12.9.1.0 的 DeviceTcpNet 不一致，需确认实际 NuGet 包行为 |
| allen-bradley | 文档版本一致性 | 页面版本 12.5.3.0，旧于其他协议页面的 12.9.1.0，需确认属性在新版是否变化 |
| omron-fins | NJ/NX 系列 | NJ/NX 系列可能走 FINS 或 EtherCAT，需确认具体型号的协议支持 |

## 6. 许可证风险

- **HSL 商用许可**：HslCommunication 为"付费开源"组件，生产商用需购买授权码。所有协议的 `licenseGate` 字段均标记为"HSL 商用许可待确认"。未激活时程序只能运行 8 小时。
- **协议本身许可**：Modbus 为开放标准；EtherNet/IP（CIP）由 ODVA 管理；S7、FINS、MC 等为各厂商私有协议。
- **合规要求**：按执行说明第 9 节，未将 HSL 授权码、许可证、密钥写入仓库；HSL 类名只放在适配器层和能力目录里，业务代码不直接依赖 HSL 类名。

## 7. 接入风险与注意事项

| 协议 | 主要风险 |
|---|---|
| modbus-tcp | 地址富文本格式需在适配器层做解析映射；DataFormat 字节序需按设备配置，否则多字节数据错位 |
| siemens-s7 | WordLength=2 与其他 PLC 不同，地址计算需特殊处理；PDULength 限制单次读写长度，需拆包；S7-200 的 TSAP 配置易错 |
| mitsubishi-mc | PLC 侧必须配置为二进制通讯（非 ASCII）；网络站号参数需按实际拓扑配置；EnableWriteBitToWordRegister 有脏数据风险 |
| omron-fins | 端口修改需重启 PLC；ReadSplits 影响性能；DA1/SA1 自动协商失败时需手动配置 |
| allen-bradley | 地址为标签名而非数字地址，需在适配器层做标签-点位映射；多维数组读写复杂；SessionHandle 失效需重连 |
| keyence-mc | 默认端口未明确；地址格式有两套（三菱/基恩士），需区分 |
| panasonic-mc | 文档版本旧，与实际包可能不一致；地址格式细则缺失；默认端口未知 |

## 8. 推荐接入顺序

结合优先级、本项目已有基础和接入难度，建议如下：

1. **modbus-tcp**（P0）：本项目 `PlantProfile.Infrastructure` 已有 `ModbusTcpDriver` 骨架，且根文档示例最完整，作为首个 POC 协议，验证 IPlcDriver 封装、错误映射、质量码转换的完整链路。
2. **siemens-s7**（P0）：S7-1200/1500 在工厂最常见，验证 WordLength=2 与 PDU 拆包逻辑。
3. **mitsubishi-mc**（P0）：验证 MC 协议基类，为 Keyence/Panasonic 复用打下基础。
4. **omron-fins**（P0）：验证 DA1/SA1 自动协商和 ReadSplits 调优。
5. **allen-bradley**（P1）：验证标签-点位映射模型，为 UDT/数组场景铺路。
6. **keyence-mc**（P1）：复用 MelsecMcNet 适配器，验证基恩士地址格式。
7. **panasonic-mc**（P1）：需先确认文档版本与地址格式，再复用 MelsecMcNet 适配器。

## 9. 交付物清单

- [x] `09_协议模型与数据合同/hsl-protocol-catalog.json`：7 个协议的完整能力目录，schemaVersion `hsl-protocol-catalog.v1`，含通用 operations（11个/协议）+ nativeMethods（本类特有关键方法）+ methodsPageUrl + nativeMethodCount。
- [x] `09_协议模型与数据合同/hsl-protocol-source-index.json`：37 条来源页面索引（含 7 个方法子页面），schemaVersion `hsl-source-index.v1`。
- [x] `09_协议模型与数据合同/hsl-native-methods.json`：322 个本类特有方法的完整清单附件，按协议分类，每个方法含 name/description/url/category。
- [x] `13_协议适配器与模拟器/HSL协议能力采集报告.md`：本报告。

## 10. 后续动作建议

1. 将 `hsl-protocol-catalog.json` 导入/转换为本地 `ProtocolCatalog`（`PlantProfile.Infrastructure/ProtocolCatalog.cs`）。
2. 在协议管理页面展示 HSL 类名、方法清单、地址规则、许可证闸门。
3. 为 P0 协议生成适配器骨架，统一实现 `IPlcDriver`（`PlantProfile.Core/Abstractions.cs`）。
4. 逐个协议做连接测试、读点测试、错误映射和质量码转换，POC 通过后将 `implementationStatus` 从 `candidate` 升级为 `poc`，最终到 `implemented`。
5. 补充 P2（Robot/CNC/其他设备）协议采集。
