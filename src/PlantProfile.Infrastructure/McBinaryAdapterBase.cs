using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

// MC Binary 3E 帧协议适配器基类（原生实现，不依赖 HSL）。
// 三菱 MelsecMcNet / 基恩士 KeyenceMcNet / 松下 PanasonicMcNet 均继承自 MC 3E 帧二进制协议，
// 共享相同的报文组帧、握手、读写命令，仅地址解析（区域码、进制）不同。
// 子类只需实现 ParseAddress 返回 (AreaCode, IsBitDevice, AddressValue, BitOffset)。
// 覆盖 HSL 文档的 ReadBool/ReadInt16/ReadInt32/ReadFloat/ReadString/Read 与 WriteBool/WriteInt16/Write。
public abstract class McBinaryAdapterBase : PlcAdapterBase, IProtocolAdapter
{
    // 3E 帧固定请求头（子头+网络号+PC号+模块IO号+模块站号），共 7 字节
    private static readonly byte[] FrameHeader =
    {
        0x50, 0x00,             // 子头：QnA 3E 二进制
        0x00,                   // 网络号
        0xFF,                   // PC 号（本站）
        0xFF, 0x03,             // 请求目标模块 IO 号（0x03FF，LE）
        0x00                    // 请求目标模块站号
    };
    private const ushort MonitoringTimer = 0x0010; // CPU 监视定时器 ~4s

    public abstract string Protocol { get; }

    protected abstract McAddress ParseAddress(string raw);

    public async Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 3000, cancellationToken);
            return client.Connected;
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
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in points.Where(x => x.Enabled))
            {
                var addr = ParseAddress(point.Address);
                var dt = NormalizeDataType(point.DataType);
                var isBitRead = dt == "bool" || addr.BitOffset >= 0;
                var data = await ReadCommandAsync(stream, addr, isBitRead, GetReadLength(point.DataType, addr), cancellationToken);
                values[point.Code] = ConvertValue(data, point, addr);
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
            foreach (var point in points)
            {
                var addr = ParseAddress(point.Address);
                var ok = await WriteItemAsync(stream, addr, point, cancellationToken);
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
            var addr = ParseAddress(address);
            var dt = NormalizeDataType(dataType);
            if (dt == "string")
            {
                var data = await ReadCommandAsync(stream, addr, false, 20, cancellationToken);
                return new PlcValueReadResult(Encoding.ASCII.GetString(data).TrimEnd('\0', ' '), QualityCode.Good);
            }
            if (dt == "bool" || addr.BitOffset >= 0)
            {
                var data = await ReadCommandAsync(stream, addr, true, 1, cancellationToken);
                return new PlcValueReadResult(data.Length > 0 && (data[0] & 1) == 1, QualityCode.Good);
            }
            var wordData = await ReadCommandAsync(stream, addr, false, GetWordCount(dataType), cancellationToken);
            return new PlcValueReadResult(DecodeNumeric(PadToType(wordData, dataType), dataType, null), QualityCode.Good);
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
            var addr = ParseAddress(address);
            var point = new PointWriteRequest("single", address, dataType, value);
            var ok = await WriteItemAsync(stream, addr, point, cancellationToken);
            return new PlcValueWriteResult(ok, ok ? QualityCode.Good : QualityCode.Bad, ok ? null : "MC 写入失败。");
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueWriteResult(false, QualityCode.Bad, ex.Message);
        }
    }

    // 读命令：0x0401。bit 用子命令 0x0000，word 用 0x0001
    private async Task<byte[]> ReadCommandAsync(NetworkStream stream, McAddress addr, bool asBit, ushort count, CancellationToken token)
    {
        var subcommand = (ushort)(asBit ? 0x0000 : 0x0001);
        var request = new byte[21]; // 头(7) + 长度(2) + 监视(2) + 命令(2) + 子命令(2) + 区域(1) + 地址(3) + 长度(2)
        Buffer.BlockCopy(FrameHeader, 0, request, 0, 7);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(7, 2), 12); // 请求数据长度：命令+子命令+区域+地址+长度 = 10 + 监视2 = 12
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(9, 2), MonitoringTimer);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(11, 2), 0x0401); // 读命令
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(13, 2), subcommand);
        request[15] = addr.AreaCode;
        WriteAddress3(request, 16, addr.AddressValue);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(19, 2), count);
        await stream.WriteAsync(request, token);

        var resp = await ReadExactlyAsync(stream, 11, token); // 头(7) + 数据长度(2) + 结束码(2)
        if (resp[0] != 0xD0) throw new InvalidOperationException("MC 响应子头不匹配。");
        var dataLen = BinaryPrimitives.ReadUInt16LittleEndian(resp.AsSpan(7, 2));
        var endCode = BinaryPrimitives.ReadUInt16LittleEndian(resp.AsSpan(9, 2));
        if (endCode != 0) throw new InvalidOperationException($"MC 读失败: 结束码=0x{endCode:X4}。");
        if (dataLen == 0) return Array.Empty<byte>();
        return await ReadExactlyAsync(stream, dataLen, token);
    }

    private async Task<bool> WriteItemAsync(NetworkStream stream, McAddress addr, PointWriteRequest point, CancellationToken token)
    {
        var dt = NormalizeDataType(point.DataType);
        var raw = Convert.ToDouble(point.Value ?? 0);
        var original = InvertScale(raw, point.Scale, point.Offset);

        if (dt == "bool" || addr.BitOffset >= 0)
        {
            var bitVal = (byte)(original != 0 ? 1 : 0);
            return await WriteCommandAsync(stream, addr, true, 1, new byte[] { bitVal }, token);
        }

        var data = EncodeNumeric(original, point.DataType, null);
        var count = (ushort)(GetWordCount(point.DataType));
        return await WriteCommandAsync(stream, addr, false, count, data, token);
    }

    // 写命令：0x1401
    private async Task<bool> WriteCommandAsync(NetworkStream stream, McAddress addr, bool asBit, ushort count, byte[] data, CancellationToken token)
    {
        var subcommand = (ushort)(asBit ? 0x0000 : 0x0001);
        var requestDataLen = 10 + data.Length; // 命令(2)+子命令(2)+区域(1)+地址(3)+长度(2)+数据
        var totalLen = (ushort)(requestDataLen + 2); // + 监视定时器 2 字节
        var request = new byte[9 + totalLen];
        Buffer.BlockCopy(FrameHeader, 0, request, 0, 7);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(7, 2), totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(9, 2), MonitoringTimer);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(11, 2), 0x1401); // 写命令
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(13, 2), subcommand);
        request[15] = addr.AreaCode;
        WriteAddress3(request, 16, addr.AddressValue);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(19, 2), count);
        Buffer.BlockCopy(data, 0, request, 21, data.Length);
        await stream.WriteAsync(request, token);

        var resp = await ReadExactlyAsync(stream, 11, token);
        if (resp[0] != 0xD0) throw new InvalidOperationException("MC 写响应子头不匹配。");
        var endCode = BinaryPrimitives.ReadUInt16LittleEndian(resp.AsSpan(9, 2));
        if (endCode != 0) throw new InvalidOperationException($"MC 写失败: 结束码=0x{endCode:X4}。");
        var dataLen = BinaryPrimitives.ReadUInt16LittleEndian(resp.AsSpan(7, 2));
        if (dataLen > 0) await ReadExactlyAsync(stream, dataLen, token);
        return true;
    }

    // 3 字节小端地址写入
    private static void WriteAddress3(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
    }

    private static ushort GetWordCount(string dataType) => NormalizeDataType(dataType) switch
    {
        "bool" or "int16" or "uint16" => 1,
        "int32" or "uint32" or "float32" => 2,
        "int64" or "uint64" or "float64" => 4,
        _ => 1
    };

    private static ushort GetReadLength(string dataType, McAddress addr)
    {
        if (NormalizeDataType(dataType) == "bool" || addr.BitOffset >= 0) return 1;
        return GetWordCount(dataType);
    }

    private static byte[] PadToType(byte[] data, string dataType)
    {
        var need = GetWordCount(dataType) * 2;
        if (data.Length >= need) return data;
        var padded = new byte[need];
        Buffer.BlockCopy(data, 0, padded, 0, data.Length);
        return padded;
    }

    private static object ConvertValue(byte[] data, PointDefinition point, McAddress addr)
    {
        var dt = NormalizeDataType(point.DataType);
        if (dt == "bool" || addr.BitOffset >= 0)
        {
            if (addr.BitOffset >= 0 && data.Length >= 2)
            {
                var word = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2));
                return ((word >> addr.BitOffset) & 1) == 1;
            }
            return data.Length > 0 && (data[0] & 1) == 1;
        }
        var raw = DecodeNumeric(PadToType(data, point.DataType), point.DataType, null);
        return raw * point.Scale + point.Offset;
    }

    // MC 地址解析结果：区域码、是否位设备、地址值、位偏移（-1 表示无位偏移）
    protected sealed record McAddress(byte AreaCode, bool IsBitDevice, int AddressValue, int BitOffset);
}
