# 协议适配器与模拟器

适配器目录按协议拆分：`ModbusTcp`、`SiemensS7`、`OmronFins`、`MitsubishiMc`、`AllenBradley`。每个适配器实现统一接口并提供连接、批量读、单点读、可选写入和诊断能力声明。

POC 阶段优先 Modbus TCP、Siemens S7、Omron FINS；没有仿真器或真实设备证明的协议不得标记为“已支持”。

