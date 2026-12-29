using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PlantProfile.Contracts;

namespace PlantProfile.Console;

public partial class MainWindow : Window
{
    private readonly HttpClient _client = new() { BaseAddress = new Uri("http://127.0.0.1:5180") };
    private readonly Dictionary<string, PageMeta> _pages = new();

    public ObservableCollection<DeviceRow> Devices { get; } = new();
    public ObservableCollection<ProtocolRow> Protocols { get; } = new();
    public ObservableCollection<PointRow> Points { get; } = new();
    public ObservableCollection<OutboxRow> Outbox { get; } = new();
    public ObservableCollection<LogRow> Logs { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        RegisterPages();
        SeedData();
        LoadPoints("PLC-S7-001");
        _ = LoadProtocolsAsync();
        _ = LoadDevicesAsync();
        ShowPage("Overview");
        _ = RefreshHealthAsync();
        _ = LoadMqttAsync();
        _ = LoadOutboxAsync();
    }

    private void RegisterPages()
    {
        _pages["Overview"] = new(PageOverview, "总览仪表板", "本机边缘节点运行状态、采集链路健康度与上报概览");
        _pages["Protocols"] = new(PageProtocols, "协议管理", "维护协议能力、适配状态、连接参数模板、地址格式与点位类型");
        _pages["Devices"] = new(PageDevices, "边缘设备", "维护设备连接、厂商协议、启停状态和连接测试");
        _pages["Points"] = new(PagePoints, "点位配置", "维护点位地址、类型、周期、单位、缩放和最近值");
        _pages["Collect"] = new(PageCollect, "采集监控", "查看采集任务、质量码、采样计数和最近错误");
        _pages["Mqtt"] = new(PageMqtt, "MQTT 服务器", "配置 Broker、TLS、Topic、QoS 和连接测试");
        _pages["Outbox"] = new(PageOutbox, "数据上报", "查看待发、重试、死信和最近成功消息");
        _pages["Diag"] = new(PageDiag, "诊断日志", "实时查看 Agent 日志、采集异常和上报错误");
    }

    private void SeedData()
    {
        Protocols.Add(new("modbus-tcp", "Modbus TCP", "通用", 502, "已实现", "启用", "host, port, unitId", "Bool / Int16 / UInt16 / Int32 / UInt32 / Float32", "hr:0, ir:0, coil:0, di:0, 4xxxx", "V0.2"));
        Protocols.Add(new("siemens-s7", "Siemens S7", "西门子", 102, "POC", "模板可用", "host, port, rack, slot", "Bool / Int16 / UInt16 / Int32 / Float32", "DB1.DBX0.0, DB1.DBW4, DB1.DBD8", "V0.3"));
        Protocols.Add(new("omron-fins", "Omron FINS", "欧姆龙", 9600, "POC", "模板可用", "host, port, sa1, da1", "Bool / Int16 / UInt16 / Int32 / Float32", "D100, CIO0.00, W10", "V0.3"));
        Protocols.Add(new("mitsubishi-mc", "Mitsubishi MC", "三菱", 5000, "计划中", "禁用", "host, port, network, station", "Bool / Int16 / UInt16 / Int32 / Float32", "D100, M100, X0, Y0", "V1.1"));
        Protocols.Add(new("allen-bradley", "Allen-Bradley EtherNet/IP", "罗克韦尔", 44818, "计划中", "禁用", "host, port, slot", "Bool / Int16 / Int32 / Float32 / String", "tag name / array index", "V1.1"));
        Protocols.Add(new("keyence-mc", "Keyence MC", "基恩士", 5000, "计划中", "禁用", "host, port", "Bool / Int16 / UInt16 / Int32 / Float32", "DM100, MR0", "V1.1"));
        Protocols.Add(new("none", "模拟/空驱动", "测试", 0, "已实现", "启用", "无", "示例值", "任意", "V0.1"));
        Devices.Add(new("PLC-S7-001", "1#注塑机主控", "Siemens", "SiemensS7", "192.168.10.11", 102, "是", "在线", "运行中", "2026-08-05 14:32:18", "12,841", "98%", 8, ""));
        Devices.Add(new("PLC-MB-002", "2#空压机仪表", "通用 Modbus", "ModbusTcp", "192.168.10.21", 502, "是", "在线", "运行中", "2026-08-05 14:32:18", "9,302", "95%", 6, ""));
        Devices.Add(new("PLC-FINS-003", "3#包装线 PLC", "Omron", "OmronFins", "192.168.10.31", 9600, "是", "在线", "不确定", "2026-08-05 14:31:50", "6,118", "72%", 12, "read timeout on D100"));
        Devices.Add(new("PLC-MB-004", "能源计量电表", "Schneider", "ModbusTcp", "192.168.10.41", 502, "是", "在线", "运行中", "2026-08-05 14:32:17", "3,508", "99%", 4, ""));
        Devices.Add(new("PLC-S7-005", "5#注塑机主控", "Siemens", "SiemensS7", "192.168.10.51", 102, "否", "离线", "已停止", "--", "0", "--", 7, "disabled by operator"));
        Devices.Add(new("PLC-MC-006", "6#机械手三菱", "Mitsubishi", "MitsubishiMc", "192.168.10.61", 5000, "是", "离线", "连接失败", "--", "0", "--", 5, "Connection refused"));

        Outbox.Add(new("...:12841", "PLC-S7-001", "Temperature_01", "14:32:18", "186.42", "Good", "待发送", 0, ""));
        Outbox.Add(new("...:12842", "PLC-S7-001", "Pressure_01", "14:32:19", "72", "Good", "待发送", 0, ""));
        Outbox.Add(new("...:9302", "PLC-MB-002", "Current_A", "14:32:18", "15.8", "Good", "待发送", 0, ""));
        Outbox.Add(new("...:6118", "PLC-FINS-003", "Speed_Main", "14:31:50", "1200", "Uncertain", "重试中", 2, "MQTT publish timeout"));
        Outbox.Add(new("...:6119", "PLC-FINS-003", "Temp_Head", "14:31:51", "68.2", "Uncertain", "重试中", 1, "broker disconnected"));
        Outbox.Add(new("...:5990", "PLC-MC-006", "Grip_State", "14:08:12", "1", "Bad", "死信", 5, "schema validation failed: unit missing"));

        Logs.Add(new("14:32:18.412", "[INFO]", "[PLC-S7-001] read 8 points in 42ms quality=Good seq=12841"));
        Logs.Add(new("14:32:18.108", "[INFO]", "[PLC-MB-002] read 6 points in 38ms quality=Good seq=9302"));
        Logs.Add(new("14:32:17.500", "[INFO]", "[MQTT] published batch=64 qos=1 topic=sme/edge/F-HEFEI-01/telemetry"));
        Logs.Add(new("14:31:55.221", "[WARN]", "[PLC-FINS-003] read timeout on D100, retry 1/3"));
        Logs.Add(new("14:31:20.118", "[ERR ]", "[PLC-MC-006] connect failed: Connection refused 192.168.10.61:5000"));
        Logs.Add(new("14:30:00.000", "[INFO]", "[Agent] heartbeat ok uptime=12m configVersion=128"));
    }

    private void LoadPoints(string deviceCode)
    {
        Points.Clear();
        if (deviceCode == "PLC-MB-002")
        {
            Points.Add(new("Current_A", "hr:0", "UInt16", "1000ms", "A", 0.1, 0, "15.8", "Good"));
            Points.Add(new("Voltage_AB", "hr:2", "UInt16", "1000ms", "V", 0.1, 0, "380.5", "Uncertain"));
            Points.Add(new("Power_Total", "hr:4", "Float32", "2000ms", "kW", 1, 0, "42.3", "Good"));
            return;
        }

        Points.Add(new("Temperature_01", "DB1.DBD0", "Float32", "1000ms", "℃", 0.1, 0, "186.42", "Good"));
        Points.Add(new("Pressure_01", "DB1.DBW4", "Int16", "1000ms", "bar", 1, 0, "72", "Good"));
        Points.Add(new("Cycle_Count", "DB1.DBD8", "UInt32", "5000ms", "次", 1, 0, "12841", "Good"));
        Points.Add(new("Status_Main", "DB1.DBX12.0", "Bool", "500ms", "", 1, 0, "1", "Good"));
    }



    private async Task LoadDevicesAsync()
    {
        try
        {
            var apiDevices = await _client.GetFromJsonAsync<List<Device>>("/api/devices");
            if (apiDevices is null) return;

            Devices.Clear();
            foreach (var device in apiDevices)
            {
                var protocol = Protocols.FirstOrDefault(x => string.Equals(x.Code, device.Protocol, StringComparison.OrdinalIgnoreCase));
                Devices.Add(new(
                    device.Code,
                    device.Name,
                    protocol?.Vendor ?? "未识别",
                    device.Protocol,
                    device.Host,
                    device.Port,
                    device.Enabled ? "是" : "否",
                    "未测试",
                    device.Enabled ? "已启用" : "已停用",
                    "--",
                    "0",
                    "--",
                    0,
                    "") { Id = device.Id });
            }

            await RefreshCollectorStatusesAsync(false);
            ToastText.Text = $"已从 Agent 加载 {apiDevices.Count} 台设备";
        }
        catch
        {
            ToastText.Text = "设备列表当前使用前端模拟数据，等待 Agent API 连接";
        }
    }
    private async Task LoadProtocolsAsync()
    {
        try
        {
            var protocols = await _client.GetFromJsonAsync<List<ProtocolCapability>>("/api/protocols");
            if (protocols is null || protocols.Count == 0) return;

            Protocols.Clear();
            foreach (var protocol in protocols)
            {
                Protocols.Add(new(
                    protocol.Code,
                    protocol.Name,
                    protocol.Vendor,
                    protocol.DefaultPort,
                    protocol.ImplementationStatus,
                    protocol.Enabled ? "启用" : "禁用",
                    string.Join(", ", protocol.Parameters.Select(x => x.Name)),
                    string.Join(" / ", protocol.DataTypes),
                    string.Join(", ", protocol.AddressFormats),
                    protocol.TargetVersion,
                    protocol.Category,
                    protocol.LicenseGate ?? string.Empty,
                    protocol.Notes ?? string.Empty,
                    string.Join("; ", (protocol.Operations ?? Array.Empty<ProtocolOperation>()).Select(x => $"{x.Code}({x.Direction}) {x.Input}->{x.Output}")),
                    protocol.Hsl?.ClassName ?? string.Empty,
                    protocol.Hsl?.Namespace ?? string.Empty,
                    protocol.Hsl?.ConstructorSummary ?? string.Empty,
                    protocol.Hsl?.SourceUrl ?? string.Empty,
                    (protocol.NativeMethodCount ?? protocol.NativeMethods?.Count ?? 0).ToString(),
                    string.Join("; ", (protocol.NativeMethods ?? Array.Empty<ProtocolNativeMethod>()).Take(12).Select(x => $"{x.Name}({x.Category ?? "-"})"))));
            }

            UpdateProtocolSummary(protocols);
            if (ProtocolGrid is not null && Protocols.Count > 0) ProtocolGrid.SelectedIndex = 0;
            ToastText.Text = $"已从 Agent 加载 {protocols.Count} 个协议模板";
        }
        catch
        {
            ToastText.Text = "协议管理当前使用前端模拟数据，等待 Agent API 连接";
        }
    }
    private void UpdateProtocolSummary(IReadOnlyCollection<ProtocolCapability> protocols)
    {
        ProtocolTotalText.Text = protocols.Count.ToString();
        ProtocolEnabledText.Text = protocols.Count(x => x.Enabled).ToString();
        ProtocolLicenseText.Text = protocols.Count(x => !string.IsNullOrWhiteSpace(x.LicenseGate)).ToString();
        ProtocolStatusSummaryText.Text = $"{protocols.Count(x => x.ImplementationStatus == "implemented")} 已实现 / {protocols.Count(x => x.ImplementationStatus == "poc")} POC / {protocols.Count(x => x.ImplementationStatus == "candidate")} 候选 / {protocols.Count(x => x.ImplementationStatus == "planned")} 计划中";
    }

    private void ProtocolSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProtocolGrid?.SelectedItem is ProtocolRow protocol)
        {
            RefreshProtocolDetail(protocol);
        }
    }

    private void RefreshProtocolDetail(ProtocolRow protocol)
    {
        ProtocolDetailText.Text = $"{protocol.Name}（{protocol.Code}）\n厂家/类型：{protocol.Vendor} / {(string.IsNullOrWhiteSpace(protocol.Category) ? "-" : protocol.Category)}\n默认端口：{protocol.DefaultPort}\n状态：{protocol.Status}，{protocol.Enabled}，版本：{protocol.Version}\n连接参数：{protocol.Parameters}\n数据类型：{protocol.DataTypes}\n地址格式：{protocol.AddressFormats}\n许可证：{(string.IsNullOrWhiteSpace(protocol.LicenseGate) ? "无特殊限制" : protocol.LicenseGate)}\n说明：{(string.IsNullOrWhiteSpace(protocol.Notes) ? "-" : protocol.Notes)}\nHSL 类：{(string.IsNullOrWhiteSpace(protocol.HslClassName) ? "未绑定" : $"{protocol.HslNamespace}.{protocol.HslClassName}")}\nHSL 构造摘要：{(string.IsNullOrWhiteSpace(protocol.HslConstructorSummary) ? "-" : protocol.HslConstructorSummary)}\nHSL 来源：{(string.IsNullOrWhiteSpace(protocol.HslSourceUrl) ? "-" : protocol.HslSourceUrl)}\n通用方法清单：{(string.IsNullOrWhiteSpace(protocol.Operations) ? "暂无方法清单" : protocol.Operations)}\n本类特有方法：{protocol.NativeMethodCount} 个；{(string.IsNullOrWhiteSpace(protocol.NativeMethods) ? "暂无本类特有方法" : protocol.NativeMethods)}";
        var formats = protocol.AddressFormats.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ProtocolAddressText.Text = formats.FirstOrDefault() ?? "";
        ProtocolDataTypeCombo.ItemsSource = protocol.DataTypes.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ProtocolDataTypeCombo.SelectedIndex = ProtocolDataTypeCombo.Items.Count > 0 ? 0 : -1;
        ProtocolValidationResultText.Text = "等待校验。";
    }

    private async void ValidateSelectedProtocolAddress(object sender, RoutedEventArgs e)
    {
        if (ProtocolGrid?.SelectedItem is not ProtocolRow protocol)
        {
            ProtocolValidationResultText.Text = "请先选择协议。";
            return;
        }

        try
        {
            var request = new ProtocolAddressValidationRequest(ProtocolAddressText.Text, ProtocolDataTypeCombo.SelectedItem?.ToString());
            var response = await _client.PostAsJsonAsync($"/api/protocols/{Uri.EscapeDataString(protocol.Code)}/validate-address", request);
            var result = await response.Content.ReadFromJsonAsync<ProtocolAddressValidationResult>();
            ProtocolValidationResultText.Text = result?.Valid == true
                ? $"地址有效，匹配格式：{result.MatchedFormat}"
                : $"地址无效：{result?.Error ?? "未知错误"}；建议：{string.Join(", ", result?.Suggestions ?? Array.Empty<string>())}";
        }
        catch (Exception ex)
        {
            ProtocolValidationResultText.Text = "地址校验失败：" + ex.Message;
        }
    }
    private void NavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string key)
        {
            ShowPage(key);
            if (key == "Mqtt") _ = LoadMqttAsync();
            if (key == "Outbox") _ = LoadOutboxAsync();
        }
    }

    private void ShowPage(string key)
    {
        foreach (var item in _pages.Values)
        {
            item.Element.Visibility = Visibility.Collapsed;
        }

        if (!_pages.TryGetValue(key, out var page)) return;
        page.Element.Visibility = Visibility.Visible;
        PageTitle.Text = page.Title;
        PageDesc.Text = page.Description;

        foreach (var button in SideNav.Children.OfType<Button>())
        {
            var active = Equals(button.Tag, key);
            button.Background = active ? new SolidColorBrush(Color.FromRgb(30, 41, 59)) : Brushes.Transparent;
            button.Foreground = active ? Brushes.White : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        }

        ToastText.Text = $"已切换到：{page.Title}";
    }


    private async Task LoadPointsAsync(DeviceRow device)
    {
        if (string.IsNullOrWhiteSpace(device.Id))
        {
            LoadPoints(device.Code);
            return;
        }

        try
        {
            var apiPoints = await _client.GetFromJsonAsync<List<PointDefinition>>($"/api/devices/{device.Id}/points");
            Points.Clear();
            foreach (var point in apiPoints ?? new())
            {
                Points.Add(new(point.Code, point.Address, point.DataType, point.ScanIntervalMs + "ms", point.Unit ?? "", point.Scale, point.Offset, "--", point.Enabled ? "Good" : "Disabled"));
            }
            ToastText.Text = $"已加载 {device.Code} 的 {Points.Count} 个后端点位";
        }
        catch
        {
            LoadPoints(device.Code);
            ToastText.Text = $"已加载 {device.Code} 的模拟点位";
        }
    }
    private void DeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is DeviceRow device)
        {
            _ = LoadPointsAsync(device);
        }
    }


    private void DeviceProtocolSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceProtocolCombo?.SelectedItem is ProtocolRow protocol && DevicePortText is not null)
        {
            DevicePortText.Text = protocol.DefaultPort.ToString();
            ToastText.Text = $"已选择协议模板：{protocol.Code}，默认端口 {protocol.DefaultPort}";
        }
    }

    private async void TestDeviceConnection(object sender, RoutedEventArgs e)
    {
        if (DeviceProtocolCombo.SelectedItem is not ProtocolRow protocol)
        {
            ToastText.Text = "请先选择协议";
            return;
        }

        if (!int.TryParse(DevicePortText.Text, out var port))
        {
            ToastText.Text = "端口必须是数字";
            return;
        }

        var request = new DeviceConnectionTestRequest(
            string.IsNullOrWhiteSpace(DeviceCodeText.Text) ? "DEVICE-TEST" : DeviceCodeText.Text,
            string.IsNullOrWhiteSpace(DeviceNameText.Text) ? "连接测试设备" : DeviceNameText.Text,
            protocol.Code,
            DeviceHostText.Text,
            port);

        try
        {
            ToastText.Text = "正在测试设备连接...";
            var response = await _client.PostAsJsonAsync("/api/devices/test-connection", request);
            var result = await response.Content.ReadFromJsonAsync<ProtocolConnectionTestResult>();
            ToastText.Text = result?.Connected == true
                ? $"连接成功，延迟 {result.ElapsedMs}ms"
                : $"连接未成功：{result?.Error ?? "协议驱动暂不可用"}";
        }
        catch (Exception ex)
        {
            ToastText.Text = "连接测试失败：" + ex.Message;
        }
    }
    private async void RefreshHealth(object sender, RoutedEventArgs e)
    {
        await RefreshHealthAsync();
    }

    private async Task RefreshHealthAsync()
    {
        try
        {
            var health = await _client.GetFromJsonAsync<HealthSnapshot>("/api/health");
            AgentPill.Text = $"Agent {health?.Status ?? "unknown"}";
            ConfigText.Text = $"配置版本 {health?.ConfigVersion ?? 0}";
            ToastText.Text = $"已连接 Agent，存储 {health?.Storage}，MQTT {health?.Mqtt}";
        }
        catch (Exception ex)
        {
            AgentPill.Text = "Agent 未连接";
            ConfigText.Text = "配置版本 --";
            ToastText.Text = "当前为前端预览模式：" + ex.Message;
        }
    }



    private async Task LoadMqttAsync()
    {
        try
        {
            var config = await _client.GetFromJsonAsync<MqttConfig>("/api/mqtt/config");
            var status = await _client.GetFromJsonAsync<MqttStatus>("/api/mqtt/status");
            if (config is not null)
            {
                MqttHostText.Text = config.BrokerHost;
                MqttPortText.Text = config.Port.ToString();
                MqttClientText.Text = config.ClientId;
                MqttTopicText.Text = config.TopicPrefix;
                MqttQosText.Text = config.Qos.ToString();
                MqttBatchText.Text = config.BatchSize.ToString();
                MqttFlushText.Text = config.FlushIntervalSeconds.ToString();
                MqttEnabledCheck.IsChecked = config.Enabled;
                MqttTlsCheck.IsChecked = config.Tls;
                MqttOutboxCheck.IsChecked = config.OutboxEnabled;
                MqttUsernameText.Text = config.Username ?? string.Empty;
                MqttPasswordText.Password = string.Empty;
                MqttClearPasswordCheck.IsChecked = false;
                MqttAllowlistText.Text = string.Join(", ", config.AllowedBrokerHosts ?? Array.Empty<string>());
            }

            if (status is not null)
            {
                MqttStatusText.Text = $"状态：{StatusText(status.State)}；Broker：{status.Broker ?? "--"}；待发：{status.PendingOutbox}；QoS：{status.Qos}；最后发布：{(status.LastPublishedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "--")}";
                if (config is not null) MqttStatusText.Text += $"；认证：{(config.PasswordConfigured ? "已保存密码（不回显）" : "未保存密码")}";
            }
        }
        catch (Exception ex)
        {
            MqttStatusText.Text = "加载 MQTT 状态失败：" + ex.Message;
        }
    }

    private MqttConfigUpdate ReadMqttConfig()
    {
        if (!int.TryParse(MqttPortText.Text, out var port)) port = 1883;
        if (!int.TryParse(MqttQosText.Text, out var qos)) qos = 1;
        if (!int.TryParse(MqttBatchText.Text, out var batch)) batch = 64;
        if (!int.TryParse(MqttFlushText.Text, out var flush)) flush = 5;
        var password = string.IsNullOrEmpty(MqttPasswordText.Password) ? null : MqttPasswordText.Password;
        return new MqttConfigUpdate(
            MqttHostText.Text.Trim(),
            port,
            MqttClientText.Text.Trim(),
            MqttTopicText.Text.Trim(),
            MqttEnabledCheck.IsChecked == true,
            MqttTlsCheck.IsChecked == true,
            qos,
            false,
            batch,
            flush,
            MqttOutboxCheck.IsChecked == true,
            string.IsNullOrWhiteSpace(MqttUsernameText.Text) ? null : MqttUsernameText.Text.Trim(),
            password,
            MqttClearPasswordCheck.IsChecked == true,
            SplitAllowedBrokerHosts(MqttAllowlistText.Text));
    }

    private static IReadOnlyList<string> SplitAllowedBrokerHosts(string value) => value
        .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
    private async void SaveMqttConfig(object sender, RoutedEventArgs e)
    {
        try
        {
            var response = await _client.PostAsJsonAsync("/api/console/mqtt/config", ReadMqttConfig());
            response.EnsureSuccessStatusCode();
            ToastText.Text = "MQTT 配置已保存";
            await LoadMqttAsync();
        }
        catch (Exception ex)
        {
            ToastText.Text = "保存 MQTT 配置失败：" + ex.Message;
        }
    }

    private async void TestMqttConnection(object sender, RoutedEventArgs e)
    {
        try
        {
            var response = await _client.PostAsJsonAsync("/api/mqtt/test-connection", ReadMqttConfig());
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<MqttConnectionTestResult>();
            ToastText.Text = result is null ? "MQTT 测试无返回" : $"MQTT 测试：{(result.Connected ? "可用" : "不可用")}，状态 {StatusText(result.State)}，耗时 {result.ElapsedMs}ms，{result.Error ?? "无错误"}";
        }
        catch (Exception ex)
        {
            ToastText.Text = "MQTT 测试失败：" + ex.Message;
        }
    }

    private async void RefreshOutbox(object sender, RoutedEventArgs e)
    {
        await LoadOutboxAsync();
    }

    private async void FlushOutbox(object sender, RoutedEventArgs e)
    {
        try
        {
            var response = await _client.PostAsync("/api/outbox/flush", null);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<OutboxFlushResult>();
            ToastText.Text = result is null ? "Flush 无返回" : $"Flush 完成：请求 {result.Requested}，发布 {result.Published}，失败 {result.Failed}，状态 {StatusText(result.State)}{(string.IsNullOrWhiteSpace(result.Error) ? "" : "，" + result.Error)}";
            await LoadOutboxAsync();
            await LoadMqttAsync();
        }
        catch (Exception ex)
        {
            ToastText.Text = "Outbox flush 失败：" + ex.Message;
        }
    }

    private async Task LoadOutboxAsync()
    {
        try
        {
            var summary = await _client.GetFromJsonAsync<OutboxSummary>("/api/outbox/summary");
            var messages = await _client.GetFromJsonAsync<List<OutboxMessage>>("/api/outbox/messages") ?? new();
            if (summary is not null)
            {
                OutboxPendingText.Text = summary.Pending.ToString("N0");
                OutboxPublishedText.Text = summary.Published.ToString("N0");
                OutboxRetryText.Text = summary.Retry.ToString("N0");
                OutboxDeadText.Text = summary.Dead.ToString("N0");
            }

            Outbox.Clear();
            foreach (var message in messages.OrderByDescending(x => x.CreatedAtUtc).Take(300))
            {
                Outbox.Add(new(
                    message.IdempotencyKey.Length > 42 ? message.IdempotencyKey[..42] : message.IdempotencyKey,
                    message.DeviceCode,
                    message.PointCode,
                    message.EventTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    message.Value?.ToString() ?? "",
                    message.Quality.ToString(),
                    StatusText(message.State),
                    message.RetryCount,
                    message.Error ?? ""));
            }

            ToastText.Text = $"已加载 Outbox：{messages.Count} 条";
        }
        catch (Exception ex)
        {
            ToastText.Text = "加载 Outbox 失败：" + ex.Message;
        }
    }

    private static string StatusText(string? state) => state switch
    {
        "local-simulated" => "本地模拟",
        "configured" => "已配置",
        "disabled" => "未启用",
        "tcp-connected" => "TCP 可达",
        "tcp-failed" => "TCP 失败",
        "mqtt-published" => "MQTT 已发布",
        "mqtt-partial" => "部分发布",
        "mqtt-failed" => "发布失败",
        "mqtt-blocked" => "外部发布已阻断",
        "pending" => "待发送",
        "published" => "已上报",
        "retry" => "重试中",
        "dead" => "死信",
        _ => state ?? "--"
    };
    private async void SaveDevice(object sender, RoutedEventArgs e)
    {
        if (DeviceProtocolCombo.SelectedItem is not ProtocolRow protocol)
        {
            ToastText.Text = "请先选择协议";
            return;
        }

        if (!int.TryParse(DevicePortText.Text, out var port))
        {
            ToastText.Text = "端口必须是数字";
            return;
        }

        var request = new CreateDeviceRequest(
            DeviceCodeText.Text.Trim(),
            DeviceNameText.Text.Trim(),
            protocol.Code,
            DeviceHostText.Text.Trim(),
            port,
            DeviceEnabledCheck.IsChecked == true);

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Host))
        {
            ToastText.Text = "请填写设备编码、名称和主机/IP";
            return;
        }

        try
        {
            ToastText.Text = "正在保存设备...";
            var response = await _client.PostAsJsonAsync("/api/console/devices", request);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                ToastText.Text = "保存设备失败：" + error;
                return;
            }

            var device = await response.Content.ReadFromJsonAsync<Device>();
            ToastText.Text = $"设备 {device?.Code ?? request.Code} 已保存，正在刷新列表";
            await LoadDevicesAsync();
        }
        catch (Exception ex)
        {
            ToastText.Text = "保存设备失败：" + ex.Message;
        }
    }


    private async void RefreshCollectorStatuses(object sender, RoutedEventArgs e)
    {
        await RefreshCollectorStatusesAsync(true);
    }

    private async Task RefreshCollectorStatusesAsync(bool notify)
    {
        try
        {
            var statuses = await _client.GetFromJsonAsync<List<CollectorStatus>>("/api/collectors") ?? new();
            var statusByDevice = statuses.ToDictionary(x => x.DeviceId, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < Devices.Count; i++)
            {
                var row = Devices[i];
                if (string.IsNullOrWhiteSpace(row.Id) || !statusByDevice.TryGetValue(row.Id, out var status)) continue;

                var state = status.State switch
                {
                    "running" => "运行中",
                    "faulted" => "故障",
                    "stopped" => "已停止",
                    _ => status.State
                };
                var quality = status.State switch
                {
                    "running" => "Good",
                    "faulted" => "Bad",
                    _ => "--"
                };

                Devices[i] = row with
                {
                    State = state,
                    LastSample = status.LastSampleAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? row.LastSample,
                    Samples = status.SamplesRead.ToString("N0"),
                    Quality = quality,
                    LastError = status.LastError ?? string.Empty
                };
            }

            if (notify) ToastText.Text = $"已刷新 {statuses.Count} 个采集任务状态";
        }
        catch (Exception ex)
        {
            if (notify) ToastText.Text = "刷新采集状态失败：" + ex.Message;
        }
    }

    private async void StartSelectedCollector(object sender, RoutedEventArgs e)
    {
        if (CollectorDeviceGrid.SelectedItem is not DeviceRow device || string.IsNullOrWhiteSpace(device.Id))
        {
            ToastText.Text = "请先选择一台已保存到后端的设备";
            return;
        }

        try
        {
            var response = await _client.PostAsync($"/api/collectors/{Uri.EscapeDataString(device.Id)}/start", null);
            response.EnsureSuccessStatusCode();
            ToastText.Text = $"已启动采集任务：{device.Code}";
            await Task.Delay(800);
            await RefreshCollectorStatusesAsync(false);
        }
        catch (Exception ex)
        {
            ToastText.Text = "启动采集失败：" + ex.Message;
        }
    }

    private async void StopSelectedCollector(object sender, RoutedEventArgs e)
    {
        if (CollectorDeviceGrid.SelectedItem is not DeviceRow device || string.IsNullOrWhiteSpace(device.Id))
        {
            ToastText.Text = "请先选择一台已保存到后端的设备";
            return;
        }

        try
        {
            var response = await _client.PostAsync($"/api/collectors/{Uri.EscapeDataString(device.Id)}/stop", null);
            response.EnsureSuccessStatusCode();
            ToastText.Text = $"已停止采集任务：{device.Code}";
            await RefreshCollectorStatusesAsync(false);
        }
        catch (Exception ex)
        {
            ToastText.Text = "停止采集失败：" + ex.Message;
        }
    }
    private async void SavePoint(object sender, RoutedEventArgs e)
    {
        if (PointDeviceList.SelectedItem is not DeviceRow device || string.IsNullOrWhiteSpace(device.Id))
        {
            ToastText.Text = "请先选择一台已保存到后端的设备";
            return;
        }

        if (!int.TryParse(PointScanText.Text, out var scanIntervalMs))
        {
            ToastText.Text = "扫描周期必须是数字";
            return;
        }
        if (!double.TryParse(PointScaleText.Text, out var scale)) scale = 1;
        if (!double.TryParse(PointOffsetText.Text, out var offset)) offset = 0;

        var dataType = (PointDataTypeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Float32";
        var request = new CreatePointRequest(
            PointCodeText.Text.Trim(),
            PointAddressText.Text.Trim(),
            dataType,
            scanIntervalMs,
            string.IsNullOrWhiteSpace(PointUnitText.Text) ? null : PointUnitText.Text.Trim(),
            scale,
            offset,
            PointEnabledCheck.IsChecked == true);

        if (string.IsNullOrWhiteSpace(request.Code) || string.IsNullOrWhiteSpace(request.Address))
        {
            ToastText.Text = "请填写点位编码和地址";
            return;
        }

        try
        {
            ToastText.Text = "正在保存点位...";
            var response = await _client.PostAsJsonAsync($"/api/console/devices/{device.Id}/points", request);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                ToastText.Text = "保存点位失败：" + error;
                return;
            }

            var point = await response.Content.ReadFromJsonAsync<PointDefinition>();
            ToastText.Text = $"点位 {point?.Code ?? request.Code} 已保存，正在刷新列表";
            await LoadPointsAsync(device);
        }
        catch (Exception ex)
        {
            ToastText.Text = "保存点位失败：" + ex.Message;
        }
    }
    private void ShowToast(object sender, RoutedEventArgs e)
    {
        var label = sender is Button button ? button.Content?.ToString() : "操作";
        ToastText.Text = $"{label}：前端交互已就绪，后续接入 Agent API";
    }

    private void OpenWebViewShell(object sender, RoutedEventArgs e)
    {
        // 用 WebView2 (Chromium 内核) 打开 HTML 设计原型,渲染效果与浏览器一致
        var shell = new WebViewShell();
        shell.Show();
        ToastText.Text = "已用 WebView2 (Chromium 内核) 打开 HTML 设计原型";
    }

    private sealed record PageMeta(FrameworkElement Element, string Title, string Description);
}

public sealed record ProtocolRow(string Code, string Name, string Vendor, int DefaultPort, string Status, string Enabled, string Parameters, string DataTypes, string AddressFormats, string Version, string Category = "", string LicenseGate = "", string Notes = "", string Operations = "", string HslClassName = "", string HslNamespace = "", string HslConstructorSummary = "", string HslSourceUrl = "", string NativeMethodCount = "0", string NativeMethods = "");
public sealed record DeviceRow(string Code, string Name, string Vendor, string Protocol, string Host, int Port, string Enabled, string Online, string State, string LastSample, string Samples, string Quality, int PointCount, string LastError) { public string Id { get; init; } = string.Empty; }
public sealed record PointRow(string Code, string Address, string DataType, string ScanInterval, string Unit, double Scale, double Offset, string LatestValue, string Quality);
public sealed record OutboxRow(string Key, string Device, string Point, string EventTime, string Value, string Quality, string State, int Retry, string Error);
public sealed record LogRow(string Time, string Level, string Message);
