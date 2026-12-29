using System.Text.Json;
using System.Text.RegularExpressions;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

public sealed class ProtocolCatalog : IProtocolCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<IReadOnlyList<ProtocolCapability>> Capabilities = new(LoadCapabilities);

    private static readonly IReadOnlyDictionary<string, (string Status, bool Enabled, string NotesPrefix)> LocalOverrides =
        new Dictionary<string, (string, bool, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["modbus-tcp"] = ("implemented", true, "已落地原生 ModbusTcpAdapter：支持读/写/单值读写与富地址解析。"),
            ["siemens-s7"] = ("poc", true, "已落地原生 SiemensS7Adapter：TPKT/COTP/S7 读+写 POC，默认 rack0/slot2，待现场联调。"),
            ["omron-fins"] = ("poc", true, "已落地原生 OmronFinsAdapter：FINS-Tcp 节点注册+读/写 POC，支持 D/W/CIO/H/A，T/C/E 待联调。"),
            ["mitsubishi-mc"] = ("poc", true, "已落地原生 MitsubishiMcAdapter：MC Binary 3E 帧读+写 POC，支持 D/M/X/Y/B/W/R/ZR/Z/SD/T/C，待现场联调。"),
            ["keyence-mc"] = ("poc", true, "已落地原生 KeyenceMcAdapter：继承 MC 3E 帧，支持 DM/EM/R/ZR/D/M/X/Y/B，待现场联调。"),
            ["panasonic-mc"] = ("poc", true, "已落地原生 PanasonicMcAdapter：继承 MC 3E 帧，支持 DT/LD/SD/D/R/X/Y/M，待现场联调。"),
            ["allen-bradley"] = ("poc", true, "已落地 AllenBradleyAdapter POC：支持 EtherNet/IP RegisterSession + SendRRData 基础标签读写，复杂 UDT/STRING/ForwardOpen 待现场联调。")
        };

    private static readonly ProtocolCapability[] LocalCapabilities =
    {
        new(
            "hugong-iot",
            "胡工物联",
            "胡工物联",
            "iot-sdk-gateway",
            443,
            "poc",
            true,
            new[]
            {
                new ProtocolParameter("endpoint", "服务地址", "string", true, null, "胡工物联平台/API/网关地址"),
                new ProtocolParameter("appKey", "AppKey", "string", true, null, "平台分配的应用标识，不保存明文密钥"),
                new ProtocolParameter("appSecret", "AppSecret", "password", true, null, "平台分配的应用密钥，后续进入凭据保险箱"),
                new ProtocolParameter("productKey", "产品 Key", "string", false, null, "设备所属产品或模型标识"),
                new ProtocolParameter("deviceSn", "设备 SN", "string", false, null, "用于单设备测试和点位解析"),
                new ProtocolParameter("timeoutMs", "超时时间(ms)", "int", false, "5000", "SDK/API 调用超时")
            },
            new[] { "Bool", "Int16", "UInt16", "Int32", "UInt32", "Float32", "String", "Json" },
            new[] { "method:getDeviceStatus", "method:readProperty", "method:writeCommand", "property:temperature", "telemetry:payload.value", "event:alarm", "json:$.data.value" },
            "V0.6",
            "待确认胡工物联 SDK/API 授权、版本与凭据存储策略",
            "已纳入协议管理能力模板；真实连接、调用和解析适配器需依据用户提供的 SDK/方法签名继续封装。",
            new[]
            {
                new ProtocolOperation("connect", "建立平台/网关连接", "connection", "request", "endpoint/appKey/appSecret", "connectionStatus", "用于测试凭据和服务可达性"),
                new ProtocolOperation("getDeviceStatus", "读取设备在线状态", "device", "read", "deviceSn/productKey", "online/status/rawPayload", "适合设备管理页连接测试"),
                new ProtocolOperation("readProperty", "读取物模型属性", "telemetry", "read", "deviceSn/propertyCode", "typedValue/rawPayload", "适合采集点位读取"),
                new ProtocolOperation("writeCommand", "下发控制命令", "command", "write", "deviceSn/commandCode/arguments", "ack/result/rawPayload", "当前只登记能力，默认不开放写入"),
                new ProtocolOperation("parsePayload", "解析上报报文", "parser", "parse", "rawPayload/jsonPath", "normalizedValue/quality", "用于把胡工物联返回体转换成内部 TelemetrySample"),
                new ProtocolOperation("subscribeEvent", "订阅设备事件", "event", "subscribe", "productKey/eventCode", "eventPayload", "后续可用于报警和状态事件")
            }),
        new(
            "none",
            "模拟/空驱动",
            "测试",
            "simulation",
            0,
            "implemented",
            true,
            Array.Empty<ProtocolParameter>(),
            new[] { "Demo" },
            new[] { "any" },
            "V0.1",
            null,
            "用于无 PLC 环境下验证运行时链路。")
    };

    public IReadOnlyCollection<ProtocolCapability> List() => Capabilities.Value;

    public ProtocolSummary Summary()
    {
        var list = Capabilities.Value;
        return new ProtocolSummary(
            list.Count,
            list.Count(x => x.Enabled),
            list.Count(x => IsStatus(x, "implemented")),
            list.Count(x => IsStatus(x, "poc")),
            list.Count(x => IsStatus(x, "planned")),
            list.Count(x => !x.Enabled),
            list.Count(x => !string.IsNullOrWhiteSpace(x.LicenseGate)),
            list.GroupBy(x => x.Category).ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase),
            list.GroupBy(x => x.TargetVersion).ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase),
            list.Count(x => IsStatus(x, "candidate")));
    }

    public ProtocolCapability? Get(string code) => Capabilities.Value.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));

    public ProtocolAddressValidationResult ValidateAddress(string code, ProtocolAddressValidationRequest request)
    {
        var protocol = Get(code);
        var address = request.Address?.Trim() ?? string.Empty;
        if (protocol is null)
        {
            return new ProtocolAddressValidationResult(code, address, false, "protocol-not-found", null, "协议不存在。", Array.Empty<string>());
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            return Invalid(protocol, address, "地址不能为空。");
        }

        if (!string.IsNullOrWhiteSpace(request.DataType) && !protocol.DataTypes.Any(x => string.Equals(x, request.DataType, StringComparison.OrdinalIgnoreCase)))
        {
            return new ProtocolAddressValidationResult(protocol.Code, address, false, "invalid-data-type", null, $"{protocol.Name} 不支持数据类型 {request.DataType}。", protocol.DataTypes);
        }

        var matched = MatchAddress(protocol, address);
        return matched is null
            ? Invalid(protocol, address, $"地址不符合 {protocol.Name} 的格式要求。")
            : new ProtocolAddressValidationResult(protocol.Code, address, true, "valid", matched, null, protocol.AddressFormats);
    }

    private static IReadOnlyList<ProtocolCapability> LoadCapabilities()
    {
        var merged = new Dictionary<string, ProtocolCapability>(StringComparer.OrdinalIgnoreCase);
        foreach (var protocol in LoadHslCapabilities())
        {
            merged[protocol.Code] = ApplyLocalOverride(Normalize(protocol));
        }

        foreach (var local in LocalCapabilities)
        {
            if (!merged.ContainsKey(local.Code))
            {
                merged[local.Code] = Normalize(local);
            }
        }

        return merged.Values
            .OrderBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.TargetVersion, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<ProtocolCapability> LoadHslCapabilities()
    {
        var path = FindWorkspaceFile(Path.Combine("09_协议模型与数据合同", "hsl-protocol-catalog.json"));
        if (path is null) return Array.Empty<ProtocolCapability>();

        try
        {
            var json = File.ReadAllText(path);
            var catalog = JsonSerializer.Deserialize<HslProtocolCatalogDocument>(json, JsonOptions);
            return catalog?.Protocols ?? Array.Empty<ProtocolCapability>();
        }
        catch
        {
            return Array.Empty<ProtocolCapability>();
        }
    }

    private static string? FindWorkspaceFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        var cwdCandidate = Path.GetFullPath(relativePath);
        return File.Exists(cwdCandidate) ? cwdCandidate : null;
    }

    private static ProtocolCapability ApplyLocalOverride(ProtocolCapability protocol)
    {
        if (!LocalOverrides.TryGetValue(protocol.Code, out var ov)) return protocol;
        var notes = string.IsNullOrWhiteSpace(protocol.Notes) ? ov.NotesPrefix : ov.NotesPrefix + " " + protocol.Notes;
        return protocol with { ImplementationStatus = ov.Status, Enabled = ov.Enabled || protocol.Enabled, Notes = notes };
    }

    private static ProtocolCapability Normalize(ProtocolCapability protocol) => protocol with
    {
        Parameters = protocol.Parameters ?? Array.Empty<ProtocolParameter>(),
        DataTypes = protocol.DataTypes ?? Array.Empty<string>(),
        AddressFormats = protocol.AddressFormats ?? Array.Empty<string>(),
        Operations = protocol.Operations ?? Array.Empty<ProtocolOperation>(),
        NativeMethods = protocol.NativeMethods ?? Array.Empty<ProtocolNativeMethod>(),
        Examples = protocol.Examples ?? Array.Empty<ProtocolExample>(),
        TargetVersion = string.IsNullOrWhiteSpace(protocol.TargetVersion) ? "V1.1" : protocol.TargetVersion,
        ImplementationStatus = string.IsNullOrWhiteSpace(protocol.ImplementationStatus) ? "documented" : protocol.ImplementationStatus,
        Vendor = string.IsNullOrWhiteSpace(protocol.Vendor) ? "未知" : protocol.Vendor,
        Category = string.IsNullOrWhiteSpace(protocol.Category) ? "industrial-ethernet" : protocol.Category
    };

    private static bool IsStatus(ProtocolCapability protocol, string status) => string.Equals(protocol.ImplementationStatus, status, StringComparison.OrdinalIgnoreCase);

    private static ProtocolAddressValidationResult Invalid(ProtocolCapability protocol, string address, string error) =>
        new(protocol.Code, address, false, "invalid-address", null, error, protocol.AddressFormats);

    private static string? MatchAddress(ProtocolCapability protocol, string address)
    {
        var value = address.Trim();
        if (protocol.AddressFormats.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)))
        {
            return value;
        }

        return protocol.Code.ToLowerInvariant() switch
        {
            "modbus-tcp" when Regex.IsMatch(value, @"^(hr|ir|coil|di):\d+$", RegexOptions.IgnoreCase) => value.Split(':')[0].ToLowerInvariant() + ":n",
            "modbus-tcp" when Regex.IsMatch(value, @"^([xsd]=\d+;)?(0x[0-9a-f]+|\d+)(\.\d+)?$", RegexOptions.IgnoreCase) => "modbus-rich-address",
            "modbus-tcp" when Regex.IsMatch(value, @"^[0134]=\d+;\d+$", RegexOptions.IgnoreCase) => "modbus-function-address",
            "siemens-s7" when Regex.IsMatch(value, @"^DB\d+\.DB[XBWD]\d+(\.\d+)?$", RegexOptions.IgnoreCase) => "DBn.DBX/DBW/DBD",
            "siemens-s7" when Regex.IsMatch(value, @"^[MIQ]\d+(\.\d+)?$", RegexOptions.IgnoreCase) => "M/I/Q area",
            "omron-fins" when Regex.IsMatch(value, @"^(D|CIO|W|H|A|EM)\d+(\.\d+)?$", RegexOptions.IgnoreCase) => "D/CIO/W/H/A/EM",
            "mitsubishi-mc" when Regex.IsMatch(value, @"^(ZR|SD|SB|D|W|R|Z|T|C|M|L|F|V|B|S|X|Y)\d+(\.\d+)?$", RegexOptions.IgnoreCase) => "D/M/X/Y/ZR/R/B/W/SD/T/C + 字位",
            "keyence-mc" when Regex.IsMatch(value, @"^(DM|EM|ZR|R|D|M|X|Y|B)\d+$", RegexOptions.IgnoreCase) => "DM/EM/R/ZR/D/M/X/Y/B",
            "panasonic-mc" when Regex.IsMatch(value, @"^(DT|LD|SD|D|R|M|X|Y)\d+$", RegexOptions.IgnoreCase) => "DT/LD/SD/D/R/X/Y/M",
            "hugong-iot" when Regex.IsMatch(value, @"^(method|property|telemetry|event):[A-Za-z_][A-Za-z0-9_.-]*$", RegexOptions.IgnoreCase) => "method/property/telemetry/event:name",
            "hugong-iot" when Regex.IsMatch(value, @"^json:\$\..+", RegexOptions.IgnoreCase) => "json:$.path",
            "allen-bradley" when Regex.IsMatch(value, @"^(Program:[A-Za-z_][A-Za-z0-9_]*\.)?[A-Za-z_][A-Za-z0-9_]*(\[\d+(,\d+){0,2}\])?$", RegexOptions.IgnoreCase) => "tag name / array[index]",
            "none" => "any",
            _ when protocol.AddressFormats.Any(x => x.Equals("any", StringComparison.OrdinalIgnoreCase)) => "any",
            _ => null
        };
    }

    private sealed record HslProtocolCatalogDocument(string SchemaVersion, HslSourceMetadata? Source, IReadOnlyList<ProtocolCapability> Protocols);
    private sealed record HslSourceMetadata(string? Name, string? RootUrl, DateTimeOffset? CapturedAt, string? HslPackageVersion);
}
