using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

// Omron FINS-Tcp 适配器（原生实现，不依赖 HSL）。
// 实现 FINS/TCP 节点注册握手 + FINS 读(0x0101)/写(0x0102) 命令，
// 覆盖 HSL 文档 OmronFinsNet 的读方法(ReadBool/ReadInt16/ReadInt32/ReadFloat/ReadString/Read)
// 与写方法(WriteBool/WriteInt16/Write)。
// POC 说明：当前按短连接+节点注册模型实现，默认客户端节点=1，服务端节点由注册响应自动捕获；
// 支持 D/DM/W/CIO/H/A 字区域；T/C/E 区域码需现场联调确认（见 hsl-protocol-catalog.json 备注）。
public sealed class OmronFinsAdapter : PlcAdapterBase, IProtocolAdapter
{
    private const byte ClientNode = 0x01; // SA1 源节点
    private const byte ClientUnit = 0x00; // SA2 源单元
    private const byte ServerUnit = 0x00; // DA2 目标单元(CPU)
    private const byte IcfResponseRequired = 0x80;
    private const byte Gct = 0x02;
    private int _serviceId;

    public string Protocol => "omron-fins";

    public async Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 3000, cancellationToken);
            await using var stream = client.GetStream();
            await RegisterNodeAsync(stream, cancellationToken);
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
            var serverNode = await RegisterNodeAsync(stream, cancellationToken);
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in points.Where(x => x.Enabled))
            {
                var spec = ParseAddress(point.Address);
                var data = await ReadAreaAsync(stream, serverNode, spec, point.DataType, cancellationToken);
                values[point.Code] = ConvertValue(data, point, spec);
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
            var serverNode = await RegisterNodeAsync(stream, cancellationToken);
            foreach (var point in points)
            {
                var ok = await WriteAreaAsync(stream, serverNode, point, cancellationToken);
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
            var serverNode = await RegisterNodeAsync(stream, cancellationToken);
            var spec = ParseAddress(address);
            var data = await ReadAreaAsync(stream, serverNode, spec, dataType, cancellationToken);
            var dt = NormalizeDataType(dataType);
            if (dt == "string") return new PlcValueReadResult(Encoding.ASCII.GetString(data).TrimEnd('\0', ' '), QualityCode.Good);
            if (dt == "bool") return new PlcValueReadResult(ExtractBit(data, spec.BitOffset), QualityCode.Good);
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
            var serverNode = await RegisterNodeAsync(stream, cancellationToken);
            var ok = await WriteAreaAsync(stream, serverNode, new PointWriteRequest("single", address, dataType, value), cancellationToken);
            return new PlcValueWriteResult(ok, ok ? QualityCode.Good : QualityCode.Bad, ok ? null : "FINS 写入失败。");
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueWriteResult(false, QualityCode.Bad, ex.Message);
        }
    }

    // FINS/TCP 节点注册握手，返回 PLC（服务端）FINS 节点地址 DA1
    private async Task<byte> RegisterNodeAsync(NetworkStream stream, CancellationToken token)
    {
        // 客户端→服务端：FINS(4) + cmd=0x0002 + reserved(2) + clientNode(1) + 0x00*3
        var request = new byte[] { 0x46, 0x49, 0x4E, 0x53, 0x00, 0x02, 0x00, 0x00, ClientNode, 0x00, 0x00, 0x00 };
        await stream.WriteAsync(request, token);
        var resp = await ReadFinsTcpFrameAsync(stream, token);
        if (resp.Length < 1) throw new InvalidOperationException("FINS 节点注册响应异常。");
        return resp[0]; // serverNode
    }

    private async Task<byte[]> ReadAreaAsync(NetworkStream stream, byte serverNode, FinsAddress spec, string dataType, CancellationToken token)
    {
        var wordCount = spec.IsBit ? (ushort)1 : (ushort)WordCountFor(dataType);
        // FINS 命令体(读 0x0101): area(1) + beginAddr(2) + bitOffset(1) + wordCount(2)
        var body = new byte[7];
        body[0] = spec.Area;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1, 2), (ushort)spec.WordOffset);
        body[3] = (byte)(spec.IsBit ? spec.BitOffset : 0);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), wordCount);

        var finsFrame = BuildFinsFrame(serverNode, 0x01, 0x01, body);
        await SendFinsCommandAsync(stream, finsFrame, token);
        var respFrame = await ReceiveFinsCommandAsync(stream, token);

        // respFrame: service(2) + responseCode(2) + data
        if (respFrame.Length < 4) throw new InvalidOperationException("FINS 读响应帧不完整。");
        var responseCode = BinaryPrimitives.ReadUInt16BigEndian(respFrame.AsSpan(2, 2));
        if (responseCode != 0) throw new InvalidOperationException($"FINS 读失败，响应码=0x{responseCode:X4}。");
        return respFrame[4..].ToArray();
    }

    private async Task<bool> WriteAreaAsync(NetworkStream stream, byte serverNode, PointWriteRequest point, CancellationToken token)
    {
        var spec = ParseAddress(point.Address);
        var dt = NormalizeDataType(point.DataType);
        byte[] payload;
        ushort wordCount;
        byte bitOffset;

        if (spec.IsBit || dt == "bool")
        {
            // 位写入：读改写所在字（避免需要位区域码）
            var current = await ReadAreaAsync(stream, serverNode, new FinsAddress(spec.Area, spec.WordOffset, 0, false), "UInt16", token);
            var word = current.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(current.AsSpan(0, 2)) : (ushort)0;
            var bitValue = Convert.ToBoolean(point.Value ?? false);
            if (bitValue) word |= (ushort)(1 << spec.BitOffset);
            else word &= (ushort)~(1 << spec.BitOffset);
            payload = BitConverter.IsLittleEndian ? BitConverter.GetBytes(word).Reverse().ToArray() : BitConverter.GetBytes(word);
            wordCount = 1;
            bitOffset = 0;
        }
        else if (dt == "string")
        {
            payload = Encoding.ASCII.GetBytes(Convert.ToString(point.Value) ?? string.Empty);
            // 字符串按字写入，需偶数长度
            if (payload.Length % 2 != 0) payload = payload.Append((byte)0).ToArray();
            wordCount = (ushort)(payload.Length / 2);
            bitOffset = 0;
        }
        else
        {
            var raw = InvertScale(Convert.ToDouble(point.Value ?? 0), point.Scale, point.Offset);
            payload = EncodeNumeric(raw, point.DataType, null);
            wordCount = (ushort)(payload.Length / 2);
            bitOffset = 0;
        }

        // FINS 命令体(写 0x0102): area(1) + beginAddr(2) + bitOffset(1) + wordCount(2) + data
        var body = new byte[7 + payload.Length];
        body[0] = spec.Area;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1, 2), (ushort)spec.WordOffset);
        body[3] = bitOffset;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4, 2), wordCount);
        Buffer.BlockCopy(payload, 0, body, 7, payload.Length);

        var finsFrame = BuildFinsFrame(serverNode, 0x01, 0x02, body);
        await SendFinsCommandAsync(stream, finsFrame, token);
        var respFrame = await ReceiveFinsCommandAsync(stream, token);
        if (respFrame.Length < 4) return false;
        var responseCode = BinaryPrimitives.ReadUInt16BigEndian(respFrame.AsSpan(2, 2));
        return responseCode == 0;
    }

    // 构造 FINS 帧：header(10) + service(2) + body
    private byte[] BuildFinsFrame(byte serverNode, byte serviceHi, byte serviceLo, byte[] body)
    {
        var frame = new byte[12 + body.Length];
        frame[0] = IcfResponseRequired;
        frame[1] = 0x00; // RSV
        frame[2] = Gct;
        frame[3] = 0x00; // DNA
        frame[4] = serverNode; // DA1
        frame[5] = ServerUnit; // DA2
        frame[6] = 0x00; // SNA
        frame[7] = ClientNode; // SA1
        frame[8] = ClientUnit; // SA2
        frame[9] = (byte)Interlocked.Increment(ref _serviceId); // SID
        frame[10] = serviceHi;
        frame[11] = serviceLo;
        Buffer.BlockCopy(body, 0, frame, 12, body.Length);
        return frame;
    }

    // FINS/TCP SEND 帧：FINS(4) + cmd=0x0000 + reserved(2) + length(4) + finsFrame
    private static async Task SendFinsCommandAsync(NetworkStream stream, byte[] finsFrame, CancellationToken token)
    {
        var packet = new byte[12 + finsFrame.Length];
        packet[0] = 0x46; packet[1] = 0x49; packet[2] = 0x4E; packet[3] = 0x53; // "FINS"
        packet[4] = 0x00; packet[5] = 0x00; // command = SEND
        packet[6] = 0x00; packet[7] = 0x00; // reserved
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), (uint)finsFrame.Length);
        Buffer.BlockCopy(finsFrame, 0, packet, 12, finsFrame.Length);
        await stream.WriteAsync(packet, token);
    }

    // 接收 FINS/TCP SEND 响应帧，返回去掉 FINS/TCP 头和 FINS 头(10) 后的内容(service+body)
    private static async Task<byte[]> ReceiveFinsCommandAsync(NetworkStream stream, CancellationToken token)
    {
        var data = await ReadFinsTcpFrameAsync(stream, token);
        if (data.Length < 10) throw new InvalidOperationException("FINS 响应帧过短。");
        return data[10..].ToArray(); // 跳过 FINS header(10)
    }

    // 读取 FINS/TCP 帧负载（已校验 "FINS" 魔数），返回命令数据部分
    private static async Task<byte[]> ReadFinsTcpFrameAsync(NetworkStream stream, CancellationToken token)
    {
        var header = await ReadExactlyAsync(stream, 8, token);
        if (header[0] != 0x46 || header[1] != 0x49 || header[2] != 0x4E || header[3] != 0x53)
            throw new InvalidOperationException("非法的 FINS/TCP 魔数。");
        // 不同命令的数据长度规则不同：SEND(cmd=0x0000) 带 4 字节长度前缀；注册响应(cmd=0x0003) 为 4 字节固定
        var command = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        if (command == 0x0000)
        {
            var lenBytes = await ReadExactlyAsync(stream, 4, token);
            var length = BinaryPrimitives.ReadUInt32BigEndian(lenBytes.AsSpan());
            return await ReadExactlyAsync(stream, (int)length, token);
        }
        // 节点注册响应(0x0003)：4 字节数据 (serverNode + 3 reserved)
        return await ReadExactlyAsync(stream, 4, token);
    }

    private static object ConvertValue(byte[] data, PointDefinition point, FinsAddress spec)
    {
        if (point.DataType.Equals("Bool", StringComparison.OrdinalIgnoreCase)) return ExtractBit(data, spec.BitOffset);
        if (NormalizeDataType(point.DataType) == "string") return Encoding.ASCII.GetString(data).TrimEnd('\0', ' ');
        var raw = DecodeNumeric(data, point.DataType, null);
        return raw * point.Scale + point.Offset;
    }

    private static bool ExtractBit(byte[] data, int bitOffset) => data.Length >= 2 && (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2)) & (1 << bitOffset)) != 0;

    private static int WordCountFor(string dataType) => NormalizeDataType(dataType) switch
    {
        "int16" or "uint16" or "bool" => 1,
        "int32" or "uint32" or "float32" => 2,
        "float64" or "int64" or "uint64" => 4,
        "string" or "bytes" => 10,
        _ => 1
    };

    // 解析 FINS 地址：D100 / DM100 / W0 / CIO0.0 / H0 / A0 / T0 / C0 / E0_0
    private static FinsAddress ParseAddress(string raw)
    {
        var address = raw.Trim();
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("FINS 地址不能为空。");
        var upper = address.ToUpperInvariant();

        // CIO 区域（可带位）：CIO0.0 / CIO100
        var cioMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^CIO(\d+)(?:\.(\d+))?$");
        if (cioMatch.Success)
        {
            var isBit = cioMatch.Groups[2].Success;
            var bit = isBit ? int.Parse(cioMatch.Groups[2].Value) : 0;
            return new FinsAddress(0xB0, int.Parse(cioMatch.Groups[1].Value), bit, isBit);
        }

        // DM / D 区域：D100 / DM100
        var dMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^D(?:M)?(\d+)$");
        if (dMatch.Success) return new FinsAddress(0x82, int.Parse(dMatch.Groups[1].Value), 0, false);

        // W / H / A 字区域（可带位）
        var whaMatch = System.Text.RegularExpressions.Regex.Match(upper, @"^([WHA])(\d+)(?:\.(\d+))?$");
        if (whaMatch.Success)
        {
            var areaChar = whaMatch.Groups[1].Value[0];
            byte area = areaChar switch { 'W' => 0xB1, 'H' => 0xB2, 'A' => 0xB3, _ => (byte)0xB1 };
            var isBit = whaMatch.Groups[3].Success;
            var bit = isBit ? int.Parse(whaMatch.Groups[3].Value) : 0;
            return new FinsAddress(area, int.Parse(whaMatch.Groups[2].Value), bit, isBit);
        }

        // T / C（定时器/计数器当前值）：区域码需现场确认，POC 暂不支持
        if (System.Text.RegularExpressions.Regex.IsMatch(upper, @"^[TC]\d+$"))
            throw new InvalidOperationException($"FINS 定时器/计数器区域(T/C)暂未实现，地址 '{raw}' 需现场联调确认区域码。");

        // E（扩展内存 EM）：E0_0
        if (upper.StartsWith("E"))
            throw new InvalidOperationException($"FINS EM 扩展内存区域暂未实现，地址 '{raw}' 需现场联调确认。");

        throw new InvalidOperationException($"无法解析 FINS 地址 '{raw}'。");
    }

    private sealed record FinsAddress(byte Area, int WordOffset, int BitOffset, bool IsBit);
}
