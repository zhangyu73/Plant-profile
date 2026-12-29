# ADR-001：采用 HslCommunication 与 .NET 10

- 状态：Proposed（V0.2 POC 前需批准）
- 日期：2026-08-05

## 背景

项目需要在工厂现场解析多个 PLC 厂家的协议，并上报 MQTT。用户已提供 HslCommunication API 资料。HSL 的优势是 .NET 生态、较多厂家协议封装和统一的 `OperateResult` 风格；风险是当前 NuGet 商用许可需要单独核验。

## 决策

使用 .NET 10 LTS Worker Service 作为采集运行时，以自有 `IPlcDriver` 接口隔离 HSL；WPF 作为 Windows 控制台。协议适配器采用模块化单体，不按协议拆微服务。

## 后果

- 优点：减少跨语言桥接，便于 Windows Service 部署，驱动诊断和类型安全较好。
- 代价：桌面端首期绑定 Windows；必须维护 HSL 版本和许可证清单；协议能力需逐项 POC。
- 约束：不得直接把 HSL 类型暴露给数据治理或数字工厂 API。

## 退出条件

若许可证不能覆盖商业分发，或关键协议 POC 不满足稳定性，则保留 `IPlcDriver` 契约，替换具体驱动实现，不改上层标准化和 MQTT 链路。

