using System.Text;
using System.Text.Json;
using PlantProfile.Contracts;

namespace PlantProfile.Agent;

public static class ProtocolMethodHelpers
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static ProtocolMethodTemplate ToProtocolMethodTemplate(string protocolCode, string methodCode, ProtocolNativeMethod nativeMethod)
    {
        var direction = InferNativeDirection(nativeMethod);
        return new ProtocolMethodTemplate(
            methodCode,
            nativeMethod.Name ?? methodCode,
            string.IsNullOrWhiteSpace(nativeMethod.Category) ? "native" : nativeMethod.Category,
            direction,
            "signature",
            "OperateResult",
            nativeMethod.Description,
            nativeMethod.Name,
            BuildSampleRequest(nativeMethod, protocolCode),
            BuildSampleResponse(nativeMethod));
    }

    public static IReadOnlyList<HslNativeProtocolInfo> LoadProtocolNativeProtocolInfos()
    {
        var document = LoadNativeMethodsDocument();
        return document?.Protocols ?? Array.Empty<HslNativeProtocolInfo>();
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<ProtocolNativeMethod>> LoadProtocolNativeMethodCatalog()
    {
        var map = new Dictionary<string, IReadOnlyList<ProtocolNativeMethod>>(StringComparer.OrdinalIgnoreCase);
        var document = LoadNativeMethodsDocument();
        if (document?.Protocols is null) return map;

        foreach (var protocol in document.Protocols)
        {
            if (string.IsNullOrWhiteSpace(protocol.Code)) continue;
            map[protocol.Code] = (protocol.NativeMethods ?? Array.Empty<ProtocolNativeMethod>()).ToArray();
        }

        return map;
    }

    public static ProtocolNativeMethod? FindNativeMethod(string protocolCode, string methodCode, IReadOnlyDictionary<string, IReadOnlyList<ProtocolNativeMethod>> catalog)
    {
        if (string.IsNullOrWhiteSpace(protocolCode)) return null;
        if (!catalog.TryGetValue(protocolCode, out var nativeMethods) || nativeMethods.Count == 0) return null;
        return nativeMethods.FirstOrDefault(x => string.Equals(NormalizeMethodCode(x.Name), methodCode, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeMethodCode(string? method)
    {
        if (string.IsNullOrWhiteSpace(method)) return string.Empty;

        var normalized = method.Trim();
        var p = normalized.IndexOf('(');
        if (p > 0) normalized = normalized[..p].Trim();
        return normalized;
    }

    public static bool IsReadLikeNativeMethod(string method)
    {
        return method.StartsWith("read", StringComparison.OrdinalIgnoreCase) || method.StartsWith("get", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWriteLikeNativeMethod(string method)
    {
        return method.StartsWith("write", StringComparison.OrdinalIgnoreCase);
    }

    public static string InferNativeDirection(ProtocolNativeMethod x)
    {
        return x.Category?.ToLowerInvariant() switch
        {
            "read" => "read",
            "write" => "write",
            "parser" => "parse",
            "utility" => "utility",
            "connection" => "request",
            _ => "native"
        };
    }

    public static Dictionary<string, object?> BuildNativeInvocationResult(string protocolCode, string methodCode, ProtocolNativeMethod nativeMethod)
    {
        return new Dictionary<string, object?>
        {
            ["protocol"] = protocolCode,
            ["method"] = methodCode,
            ["nativeCategory"] = nativeMethod.Category,
            ["description"] = nativeMethod.Description,
            ["url"] = nativeMethod.Url,
            ["output"] = "No direct adapter binding in this version; execution is a local simulation."
        };
    }

    public static IReadOnlyDictionary<string, string> BuildSampleRequest(ProtocolNativeMethod x, string protocolCode)
    {
        var sample = BuildDefaultInvocation(protocolCode, x.Name, null, x.Category);
        return new Dictionary<string, string>
        {
            ["protocol"] = protocolCode,
            ["method"] = x.Name ?? string.Empty,
            ["signature"] = x.Name ?? "native method",
            ["host"] = sample.Host,
            ["port"] = sample.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["address"] = sample.Address,
            ["dataType"] = sample.DataType,
            ["value"] = sample.Value,
            ["sampleData"] = $"{{ \"address\": \"{sample.Address}\", \"dataType\": \"{sample.DataType}\", \"value\": \"{sample.Value}\" }}"
        };
    }

    private static ProtocolDefaultInvocation BuildDefaultInvocation(string protocolCode, string? method, string? localDataType, string? direction)
    {
        var normalizedMethod = NormalizeMethodCode(method).ToLowerInvariant();
        var dataType = InferDataType(normalizedMethod, localDataType);
        var address = DefaultAddress(protocolCode, dataType, normalizedMethod);
        var port = DefaultPort(protocolCode);
        var value = dataType.Equals("Bool", StringComparison.OrdinalIgnoreCase) ? "true" : dataType.Equals("String", StringComparison.OrdinalIgnoreCase) ? "payload" : "123";
        return new ProtocolDefaultInvocation("127.0.0.1", port, address, dataType, value);
    }

    private static string InferDataType(string normalizedMethod, string? localDataType)
    {
        if (!string.IsNullOrWhiteSpace(localDataType)) return localDataType.Trim();
        if (normalizedMethod.Contains("bool")) return "Bool";
        if (normalizedMethod.Contains("int16") || normalizedMethod.Contains("short")) return "Int16";
        if (normalizedMethod.Contains("uint16") || normalizedMethod.Contains("ushort")) return "UInt16";
        if (normalizedMethod.Contains("int32")) return "Int32";
        if (normalizedMethod.Contains("uint32")) return "UInt32";
        if (normalizedMethod.Contains("float") || normalizedMethod.Contains("single")) return "Float32";
        if (normalizedMethod.Contains("double")) return "Float64";
        if (normalizedMethod.Contains("string")) return "String";
        if (normalizedMethod.Contains("byte") || normalizedMethod == "read" || normalizedMethod == "write") return "Bytes";
        return "UInt16";
    }

    private static string DefaultAddress(string protocolCode, string dataType, string normalizedMethod)
    {
        var isBool = dataType.Equals("Bool", StringComparison.OrdinalIgnoreCase) || normalizedMethod.Contains("bool") || normalizedMethod.Contains("coil");
        var isFloat = dataType.Equals("Float32", StringComparison.OrdinalIgnoreCase) || dataType.Equals("Float64", StringComparison.OrdinalIgnoreCase);
        return protocolCode.ToLowerInvariant() switch
        {
            "modbus-tcp" => isBool ? "coil:0" : "hr:0",
            "siemens-s7" => isBool ? "M0.0" : isFloat ? "MD0" : "M0",
            "omron-fins" => isBool ? "CIO0.0" : "D0",
            "mitsubishi-mc" => isBool ? "M0" : "D0",
            "melsec-mc" => isBool ? "M0" : "D0",
            "keyence-mc" => isBool ? "M0" : "DM0",
            "panasonic-mc" => isBool ? "X0" : "DT0",
            "allen-bradley" => isBool ? "MyBoolTag" : "MyTag",
            "hugong-iot" => "property:temperature",
            _ => "example"
        };
    }

    private static int DefaultPort(string protocolCode) => protocolCode.ToLowerInvariant() switch
    {
        "modbus-tcp" => 502,
        "siemens-s7" => 1102,
        "omron-fins" => 9600,
        "mitsubishi-mc" => 6000,
        "melsec-mc" => 6000,
        "keyence-mc" => 7000,
        "panasonic-mc" => 6000,
        "allen-bradley" => 44818,
        "hugong-iot" => 443,
        _ => 0
    };

    private sealed record ProtocolDefaultInvocation(string Host, int Port, string Address, string DataType, string Value);
    public static IReadOnlyDictionary<string, string> BuildSampleResponse(ProtocolNativeMethod x)
    {
        return new Dictionary<string, string>
        {
            ["protocol"] = "native",
            ["output"] = "OperateResult",
            ["sample"] = "{ \"success\": true, \"quality\": \"Unknown\" }"
        };
    }

    public static IReadOnlyDictionary<string, string> BuildSampleRequest(string protocolCode, ProtocolOperation x)
    {
        var sample = BuildDefaultInvocation(protocolCode, x.Code, x.LocalDataType, x.Direction);
        return new Dictionary<string, string>
        {
            ["protocol"] = protocolCode,
            ["method"] = x.Code,
            ["direction"] = x.Direction,
            ["input"] = x.Input,
            ["host"] = sample.Host,
            ["port"] = sample.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["address"] = sample.Address,
            ["dataType"] = sample.DataType,
            ["value"] = sample.Value,
            ["sampleData"] = x.Direction.Equals("read", StringComparison.OrdinalIgnoreCase)
                ? $"{{ \"address\": \"{sample.Address}\", \"dataType\": \"{sample.DataType}\" }}"
                : $"{{ \"address\": \"{sample.Address}\", \"dataType\": \"{sample.DataType}\", \"value\": \"{sample.Value}\" }}"
        };
    }

    public static IReadOnlyDictionary<string, string> BuildSampleResponse(ProtocolOperation x)
    {
        return new Dictionary<string, string>
        {
            ["protocol"] = x.Code,
            ["direction"] = x.Direction,
            ["output"] = x.Output,
            ["sample"] = x.Direction.Equals("read", StringComparison.OrdinalIgnoreCase)
                ? "{ \"value\": 123, \"quality\": \"Good\" }"
                : "{ \"success\": true, \"quality\": \"Good\" }"
        };
    }

    public static Dictionary<string, object?> BuildInvocationInput(ProtocolOperation x, ProtocolMethodInvocationRequest request)
    {
        return new Dictionary<string, object?>
        {
            ["operation"] = x.Code,
            ["direction"] = x.Direction,
            ["method"] = x.HslMethod,
            ["address"] = request.Address,
            ["dataType"] = request.DataType,
            ["value"] = request.Value
        };
    }

    public static Dictionary<string, object?> BuildInvocationOutput(ProtocolOperation x)
    {
        return new Dictionary<string, object?>
        {
            ["operation"] = x.Code,
            ["direction"] = x.Direction,
            ["output"] = x.Output,
            ["mocked"] = true
        };
    }

    private static HslNativeMethodsDocument? LoadNativeMethodsDocument()
    {
        var path = FindWorkspaceFile(Path.Combine("09_协议模型与数据合同", "hsl-native-methods.json"));
        if (path is null) return null;

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<HslNativeMethodsDocument>(json, JsonOptions);
        }
        catch
        {
            return null;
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

    private sealed record HslNativeMethodsDocument(IReadOnlyList<HslNativeProtocolInfo>? Protocols);
}

public sealed record HslNativeProtocolInfo(string? Code, string? ClassName, string? MethodsPageUrl, int? NativeMethodCount, IReadOnlyList<ProtocolNativeMethod>? NativeMethods);


