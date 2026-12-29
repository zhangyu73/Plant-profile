# 运行时与安装包

V0.1 目标平台为 Windows 10/11 或 Windows Server。采集服务以 Windows Service 运行，控制台按需启动；配置、日志和 Outbox 使用受限目录。V0.7 增加签名安装包、DPAPI 密钥、升级前备份、失败回滚和看门狗。

生产环境禁止使用开发默认密码；MQTT 凭据和 PLC 密码不得进入 Git、日志或导出的脱敏配置。

