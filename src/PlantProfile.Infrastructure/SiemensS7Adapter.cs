using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

// Siemens S7 适配器（原生实现，不依赖 HSL）。
// 实现 ISO-on-TCP(RFC1006): TPKT + COTP + S7 协议，覆盖 HSL 文档 SiemensS7Net 的
// 读方法(ReadBool/ReadInt16/ReadInt32/ReadFloat/ReadString/Read)与写方法(WriteBool/WriteInt16/Write)。
// POC 说明：当前按短连接+握手模型实现，默认 rack=0/slot=2/连接类型=3(S7Basic)，适配 S7-1200/1500；
// S7-300/400 及 S7-200 Smart 的 TSAP/PDU 差异需现场联调确认（见 hsl-protocol-catalog.json 备注）。
public sealed class SiemensS7Adapter : PlcAdapterBase, IProtocolAdapter
{
    public string Protocol => "siemens-s7";

    // 默认 TSAP：src=0x0100，dst=0x0302（rack0 slot2，连接类型 3）
    private const byte SrcTsapHi = 0x01;
    private const byte DstTsapHi = 0x03;
    private const byte DefaultSlot = 2;

    public async Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 3000, cancellationToken);
            await using var stream = client.GetStream();
            await HandshakeAsync(stream, cancellationToken);
            return true;
        }
        catch { return false; }
    }

    public async Task<PlcReadResult> ReadAsync(Device device, IReadOnlyCollection<PointDefinition> points, CancellationToken cancellationToken)
    {
        if (points.Count == 0) return new PlcReadResult(new Dictionary<string, object?>(), QualityCode.Uncertain, "没有启用的点位。");
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 5000, cancellationToken);
            await using var stream = client.GetStream();
            await HandshakeAsync(stream, cancellationToken);
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in points.Where(x => x.Enabled))
            {
                var (data, isBit) = await ReadItemAsync(stream, point.Address, point.DataType, cancellationToken);
                values[point.Code] = ConvertValue(data, isBit, point);
            }
            return new PlcReadResult(values, QualityCode.Good);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcReadResult(new Dictionary<string, object?>(), QualityCode.Bad, ex.Message);
        }
    }

    public async Task<PlcWriteResult> WriteAsync(Device device, IReadOnlyCollection<PointWriteRequest> points, CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (points.Count == 0) return new PlcWriteResult(results, QualityCode.Uncertain, "没有待写点位。");
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 5000, cancellationToken);
            await using var stream = client.GetStream();
            await HandshakeAsync(stream, cancellationToken);
            foreach (var point in points)
            {
                var ok = await WriteItemAsync(stream, point.Address, point.DataType, point.Value, point.Scale, point.Offset, cancellationToken);
                results[point.Code] = ok;
            }
            return new PlcWriteResult(results, results.Values.All(x => x) ? QualityCode.Good : QualityCode.Uncertain);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcWriteResult(results, QualityCode.Bad, ex.Message);
        }
    }

    public async Task<PlcValueReadResult> ReadValueAsync(Device device, string address, string dataType, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 5000, cancellationToken);
            await using var stream = client.GetStream();
            await HandshakeAsync(stream, cancellationToken);
            var (data, isBit) = await ReadItemAsync(stream, address, dataType, cancellationToken);
            var dt = NormalizeDataType(dataType);
            if (dt == "string") return new PlcValueReadResult(Encoding.ASCII.GetString(data).TrimEnd('\0', ' '), QualityCode.Good);
            if (dt == "bool") return new PlcValueReadResult(data.Length > 0 && data[0] != 0, QualityCode.Good);
            return new PlcValueReadResult(DecodeNumeric(data, dataType, null), QualityCode.Good);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueReadResult(null, QualityCode.Bad, ex.Message);
        }
    }

    public async Task<PlcValueWriteResult> WriteValueAsync(Device device, string address, object value, string dataType, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 5000, cancellationToken);
            await using var stream = client.GetStream();
            await HandshakeAsync(stream, cancellationToken);
            var ok = await WriteItemAsync(stream, address, dataType, value, 1, 0, cancellationToken);
            return new PlcValueWriteResult(ok, ok ? QualityCode.Good : QualityCode.Bad, ok ? null : "S7 写入失败。");
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueWriteResult(false, QualityCode.Bad, ex.Message);
        }
    }

    // TPKT/COTP 连接请求 + S7 通信建立握手，返回协商后的 PDU 长度（当前实现忽略后续使用，仅校验成功）
    private async Task HandshakeAsync(NetworkStream stream, CancellationToken token)
    {
        // 1) COTP CR
        var cr = new byte[]
        {
            0x03, 0x00, 0x00, 0x16, // TPKT: length 22
            0x11, 0xE0,              // COTP header len=17, CR
            0x00, 0x00, 0x00, 0x00,  // dst ref, src ref
            0x00,                    // class
            0xC0, 0x01, 0x0A,        // TPDU size = 1024
            0xC1, 0x02, SrcTsapHi, 0x00, // src TSAP
            0xC2, 0x02, DstTsapHi, DefaultSlot // dst TSAP (rack0 slot2)
        };
        await stream.WriteAsync(cr, token);
        await ReadTpktPayloadAsync(stream, token); // CC

        // 2) S7 setup communication
        var setup = new byte[]
        {
            0x03, 0x00, 0x00, 0x19, // TPKT: length 25
            0x02, 0xF0, 0x80,       // COTP DT
            0x32, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, // S7 header: Job, paramLen=8, dataLen=0
            0xF0, 0x00,             // function=setup, reserved
            0x00, 0x01, 0x00, 0x01, // AMQ caller=1, AMQ callee=1
            0x01, 0xE0              // requested PDU length = 480
        };
        await stream.WriteAsync(setup, token);
        var setupResp = await ReadTpktPayloadAsync(stream, token);
        // 跳过 COTP DT(3) + S7 header(10) = 13 字节后为 param(8)；最后两字节为协商 PDU 长度
        if (setupResp.Length < 13 + 8) throw new InvalidOperationException("S7 通信建立响应异常。");
    }

    // 读取 S7 单个变量，返回原始字节负载（bit 类型时 isBit=true 且 data 含位状态字节）
    private async Task<(byte[] data, bool isBit)> ReadItemAsync(NetworkStream stream, string address, string dataType, CancellationToken token)
    {
        var spec = ParseAddress(address);
        var dt = NormalizeDataType(dataType);
        var isBit = dt == "bool";
        int byteCount = ByteCountFor(dataType);
        var transportSize = isBit ? (byte)0x03 : (byte)0x04; // BIT / BYTE
        var length = isBit ? (ushort)1 : (ushort)byteCount;

        var param = BuildItemParam(spec, transportSize, length);
        var request = BuildS7Pdu(param, Array.Empty<byte>());
        await WriteCotpDtAsync(stream, request, token);
        var resp = await ReadTpktPayloadAsync(stream, token);

        // resp = COTP DT(3) + S7 header(10) + param(itemCount 1) + data(item header 4 + payload)
        const int H = 3; // 跳过 COTP DT 头
        var errClass = ReadU16(resp, H + 2);
        var errCode = ReadU16(resp, H + 4);
        if (errClass != 0 || errCode != 0) throw new InvalidOperationException($"S7 读失败: class={errClass} code={errCode}。");

        var paramLen = ReadU16(resp, H + 6);
        var dataLen = ReadU16(resp, H + 8);
        var dataStart = H + 10 + paramLen;
        // data per item: returnCode(1) transportSize(1) lengthOfData(2) + data
        var returnCode = resp[dataStart];
        if (returnCode != 0xFF) throw new InvalidOperationException($"S7 读返回错误码: 0x{returnCode:X2}（地址可能越界或不支持）。");
        var itemLen = ReadU16(resp, dataStart + 2);
        var payload = resp[(dataStart + 4)..(dataStart + 4 + itemLen)];
        return (payload, isBit);
    }

    // 在 byte[] 指定偏移读取大端 UInt16（避免在 async 方法中声明 Span 局部变量）
    private static ushort ReadU16(byte[] buffer, int offset) => BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(offset, 2));

    private async Task<bool> WriteItemAsync(NetworkStream stream, string address, string dataType, object? value, double scale, double offset, CancellationToken token)
    {
        var spec = ParseAddress(address);
        var dt = NormalizeDataType(dataType);
        var isBit = dt == "bool";
        byte[] payload;
        ushort length;
        byte transportSize;
        var writeValue = NormalizeWriteValue(value);

        if (isBit)
        {
            payload = new byte[] { ToBooleanValue(writeValue) ? (byte)1 : (byte)0 };
            transportSize = 0x03;
            length = 1;
        }
        else if (dt == "string")
        {
            payload = Encoding.ASCII.GetBytes(Convert.ToString(writeValue, CultureInfo.InvariantCulture) ?? string.Empty);
            transportSize = 0x04;
            length = (ushort)payload.Length;
        }
        else
        {
            var raw = InvertScale(Convert.ToDouble(writeValue ?? 0, CultureInfo.InvariantCulture), scale, offset);
            payload = EncodeNumeric(raw, dataType, null);
            transportSize = 0x04;
            length = (ushort)payload.Length;
        }

        var param = BuildItemParam(spec, transportSize, length);
        // write data per item: returnCode(0x00) transportSize lengthOfData + payload
        var data = new byte[4 + payload.Length];
        data[0] = 0x00;
        data[1] = transportSize;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2, 2), (ushort)payload.Length);
        Buffer.BlockCopy(payload, 0, data, 4, payload.Length);

        var request = BuildS7Pdu(param, data);
        await WriteCotpDtAsync(stream, request, token);
        var resp = await ReadTpktPayloadAsync(stream, token);
        const int H = 3; // 跳过 COTP DT 头
        var errCode = ReadU16(resp, H + 4);
        if (errCode != 0) return false;
        var paramLen = ReadU16(resp, H + 6);
        var dataLen = ReadU16(resp, H + 8);
        if (dataLen < 1) return false;
        var returnCode = resp[H + 10 + paramLen];
        return returnCode == 0xFF;
    }

    // 构造 S7 变量项参数（12 字节）：0x12 0x0A 0x10 transportSize length(2) dbno(2) area addr(3)
    private static byte[] BuildItemParam(S7Address spec, byte transportSize, ushort length)
    {
        var param = new byte[12];
        param[0] = 0x12;
        param[1] = 0x0A;
        param[2] = 0x10; // syntaxId = Any
        param[3] = transportSize;
        BinaryPrimitives.WriteUInt16BigEndian(param.AsSpan(4, 2), length);
        BinaryPrimitives.WriteUInt16BigEndian(param.AsSpan(6, 2), (ushort)spec.DbNumber);
        param[8] = spec.Area;
        var addr = (spec.ByteOffset << 3) | (spec.BitOffset & 0x07);
        param[9] = (byte)((addr >> 16) & 0xFF);
        param[10] = (byte)((addr >> 8) & 0xFF);
        param[11] = (byte)(addr & 0xFF);
        return param;
    }

    // 构造 S7 读/写 Job PDU（不含 COTP/TPKT）：S7 header(10) + itemCount(1) + item + data
    // 读写由调用方在 param(data) 中区分；ROSCTR 固定为 Job(0x01)。
    private static byte[] BuildS7Pdu(byte[] param, byte[] data)
    {
        // param 区前置 1 字节 itemCount=1
        var fullParam = new byte[1 + param.Length];
        fullParam[0] = 0x01;
        Buffer.BlockCopy(param, 0, fullParam, 1, param.Length);

        var result = new byte[10 + fullParam.Length + data.Length];
        result[0] = 0x32;   // protocol id
        result[1] = 0x01;   // ROSCTR = Job
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2, 2), 0); // redid
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), 0); // pdu ref
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6, 2), (ushort)fullParam.Length);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8, 2), (ushort)data.Length);
        Buffer.BlockCopy(fullParam, 0, result, 10, fullParam.Length);
        Buffer.BlockCopy(data, 0, result, 10 + fullParam.Length, data.Length);
        return result;
    }

    private static async Task WriteCotpDtAsync(NetworkStream stream, byte[] s7Pdu, CancellationToken token)
    {
        // COTP DT header: 02 F0 80
        var cotp = new byte[3 + s7Pdu.Length];
        cotp[0] = 0x02;
        cotp[1] = 0xF0;
        cotp[2] = 0x80;
        Buffer.BlockCopy(s7Pdu, 0, cotp, 3, s7Pdu.Length);
        // TPKT
        var total = 4 + cotp.Length;
        var packet = new byte[total];
        packet[0] = 0x03;
        packet[1] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)total);
        Buffer.BlockCopy(cotp, 0, packet, 4, cotp.Length);
        await stream.WriteAsync(packet, token);
    }

    // 读取一个 TPKT 包负载（含 COTP/S7 全部内容），不含 TPKT 4 字节头
    private static async Task<byte[]> ReadTpktPayloadAsync(NetworkStream stream, CancellationToken token)
    {
        var header = await ReadExactlyAsync(stream, 4, token);
        if (header[0] != 0x03) throw new InvalidOperationException("非法的 TPKT 版本号。");
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
        if (length < 4) throw new InvalidOperationException("非法的 TPKT 长度。");
        return await ReadExactlyAsync(stream, length - 4, token);
    }

    private static object ConvertValue(byte[] data, bool isBit, PointDefinition point)
    {
        if (point.DataType.Equals("Bool", StringComparison.OrdinalIgnoreCase)) return isBit && data.Length > 0 && data[0] != 0;
        if (NormalizeDataType(point.DataType) == "string") return Encoding.ASCII.GetString(data).TrimEnd('\0', ' ');
        var raw = DecodeNumeric(data, point.DataType, null);
        return raw * point.Scale + point.Offset;
    }


    private static object? NormalizeWriteValue(object? value)
    {
        if (value is not JsonElement json) return value;
        return json.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => json.TryGetInt64(out var integer) ? integer : json.GetDouble(),
            JsonValueKind.String => json.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => json.ToString()
        };
    }

    private static bool ToBooleanValue(object? value)
    {
        value = NormalizeWriteValue(value);
        if (value is bool b) return b;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (bool.TryParse(text, out var parsed)) return parsed;
        return Convert.ToDouble(value ?? 0, CultureInfo.InvariantCulture) != 0;
    }
    private static int ByteCountFor(string dataType) => NormalizeDataType(dataType) switch
    {
        "bool" => 1,
        "int16" or "uint16" => 2,
        "int32" or "uint32" or "float32" => 4,
        "float64" or "int64" or "uint64" => 8,
        "string" or "bytes" => 20,
        _ => 2
    };

    // 解析 S7 地址：DB1.DBX0.0 / DB1.DBW4 / DB1.DBD8 / M0.0 / M0 / MW0 / MD0 / I0.0 / Q0.0 / T0 / C0
    private static S7Address ParseAddress(string raw)
    {
        var address = raw.Trim();
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("S7 地址不能为空。");
        var upper = address.ToUpperInvariant();

        // DB 块：DB1.DBX0.0 / DB1.DBW4 / DB1.DBD8 / DB1.DBB0
        var dbMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^DB(\d+)\.DB([BWD])(\d+)(?:\.(\d+))?$");
        if (dbMatch.Success)
        {
            var dbNo = int.Parse(dbMatch.Groups[1].Value);
            var byteOffset = int.Parse(dbMatch.Groups[3].Value);
            var bit = dbMatch.Groups[4].Success ? int.Parse(dbMatch.Groups[4].Value) : 0;
            return new S7Address(dbNo, 0x84, byteOffset, bit);
        }

        // M / I / Q 区域：M0.0 / MW0 / MD0 / I0.0 / Q0
        var areaMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^([MIQ])([BWD])?(\d+)(?:\.(\d+))?$");
        if (areaMatch.Success)
        {
            var areaChar = areaMatch.Groups[1].Value[0];
            var byteOffset = int.Parse(areaMatch.Groups[3].Value);
            var bit = areaMatch.Groups[4].Success ? int.Parse(areaMatch.Groups[4].Value) : 0;
            byte area = areaChar switch { 'M' => 0x83, 'I' => 0x81, 'Q' => 0x82, _ => (byte)0x83 };
            return new S7Address(0, area, byteOffset, bit);
        }

        // T / C（定时器/计数器）
        var tcMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^([TC])(\d+)$");
        if (tcMatch.Success)
        {
            var areaChar = tcMatch.Groups[1].Value[0];
            var byteOffset = int.Parse(tcMatch.Groups[2].Value);
            byte area = areaChar == 'T' ? (byte)0x1D : (byte)0x1E;
            return new S7Address(0, area, byteOffset, 0);
        }

        throw new InvalidOperationException($"无法解析 S7 地址 '{raw}'。");
    }

    private sealed record S7Address(int DbNumber, byte Area, int ByteOffset, int BitOffset);
}



