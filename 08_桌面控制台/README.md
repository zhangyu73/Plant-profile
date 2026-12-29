# WPF 桌面控制台（规划）

页面：工作台、工厂/边缘节点、设备连接、采集点、标准化规则、MQTT 通道、实时诊断、日志与导入导出。

控制台不直接连接 PLC，所有操作调用本机 `PlantProfile.Agent` REST API；运行状态通过 WebSocket 推送。敏感配置只显示掩码，保存时使用 Windows DPAPI。


## 设计稿映射

当前控制台视觉和交互原型位于 `08_桌面控制台/design/edge-console-prototype.html`。该原型覆盖总览、边缘设备、点位配置、采集监控、MQTT 服务器、数据上报和诊断日志。详细版本拆分与后端能力映射见 `01_产品规划/版本功能完善设计.md`。
