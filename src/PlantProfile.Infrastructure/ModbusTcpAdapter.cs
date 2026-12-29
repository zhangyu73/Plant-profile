using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

// Modbus TCP 适配器（原生实现，不依赖 HSL）。
// 覆盖 HSL 文档 ModbusTcpNet 的读方法(ReadBool/ReadInt16/ReadUInt16/ReadInt32/ReadFloat/ReadString/Read)
// 与写方法(WriteBool/WriteInt16/Write)，以及富文本地址解析。
public sealed class ModbusTcpAdapter : PlcAdapterBase, IProtocolAdapter
{
    private int _transactionId;
    public string Protocol => "modbus-tcp";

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
                var address = ParseAddress(point.Address);
                var quantity = IsTwoRegisterType(point.DataType) ? (ushort)2 : (ushort)1;
                var bytes = await ReadRegistersAsync(stream, address.Station, address.Function, address.Offset, quantity, cancellationToken);
                values[point.Code] = ConvertValue(bytes, point, address.Function);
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
                var address = ParseAddress(point.Address);
                var ok = await WriteSingleAsync(stream, address, point, cancellationToken);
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
            var parsed = ParseAddress(address);
            var dt = NormalizeDataType(dataType);
            if (dt == "string")
            {
                var len = 20;
                var bytes = await ReadRegistersAsync(stream, parsed.Station, parsed.Function, parsed.Offset, (ushort)len, cancellationToken);
                return new PlcValueReadResult(Encoding.ASCII.GetString(bytes).TrimEnd('\0', ' '), QualityCode.Good);
            }
            var quantity = IsTwoRegisterType(dataType) ? (ushort)2 : (ushort)1;
            var data = await ReadRegistersAsync(stream, parsed.Station, parsed.Function, parsed.Offset, quantity, cancellationToken);
            return new PlcValueReadResult(DecodeNumeric(data, dataType, "ABCD"), QualityCode.Good);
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
            var parsed = ParseAddress(address);
            var raw = Convert.ToDouble(value);
            var point = new PointWriteRequest("single", address, dataType, value);
            var ok = await WriteSingleAsync(stream, parsed, point, cancellationToken);
            return new PlcValueWriteResult(ok, ok ? QualityCode.Good : QualityCode.Bad, ok ? null : "Modbus 写入失败。");
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueWriteResult(false, QualityCode.Bad, ex.Message);
        }
    }

    // 读保持/输入寄存器(FC 03/04)或线圈/离散输入(FC 01/02)，返回原始字节
    private async Task<byte[]> ReadRegistersAsync(NetworkStream stream, byte station, byte function, ushort offset, ushort quantity, CancellationToken token)
    {
        var transaction = (ushort)Interlocked.Increment(ref _transactionId);
        var request = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0, 2), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2, 2), 0); // protocol id
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4, 2), 6); // length
        request[6] = station; // unit identifier
        request[7] = function;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8, 2), offset);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10, 2), quantity);
        await stream.WriteAsync(request, token);

        var header = await ReadExactlyAsync(stream, 7, token);
        if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2)) != transaction)
            throw new InvalidOperationException("Modbus 事务 ID 不匹配。");
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        if (length < 3 || length > 253) throw new InvalidOperationException("非法的 Modbus 响应长度。");
        var payload = await ReadExactlyAsync(stream, length - 1, token);
        if ((payload[0] & 0x80) != 0)
            throw new InvalidOperationException($"Modbus 异常码: {(payload.Length > 1 ? payload[1] : 0)}。");
        if (payload[0] != function) throw new InvalidOperationException("Modbus 功能码不匹配。");
        var byteCount = payload[1];
        if (byteCount > payload.Length - 2) throw new InvalidOperationException("非法的 Modbus 字节计数。");
        return payload[2..(2 + byteCount)];
    }

    // 单点位写入：线圈用 FC 05/0F，寄存器用 FC 06/10
    private async Task<bool> WriteSingleAsync(NetworkStream stream, ModbusAddress address, PointWriteRequest point, CancellationToken token)
    {
        var raw = Convert.ToDouble(point.Value ?? 0);
        var original = InvertScale(raw, point.Scale, point.Offset);

        if (address.Function is 1 or 2)
        {
            // 写线圈：FC 05 单线圈
            var transaction = (ushort)Interlocked.Increment(ref _transactionId);
            var request = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0, 2), transaction);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4, 2), 6);
            request[6] = address.Station;
            request[7] = 0x05;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8, 2), address.Offset);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10, 2), original != 0 ? (ushort)0xFF00 : (ushort)0x0000);
            await stream.WriteAsync(request, token);
            await ReadExactlyAsync(stream, 7 + 6, token); // header(7) + unit/fc/addr/value(6)
            return true;
        }

        // 写寄存器
        if (IsTwoRegisterType(point.DataType))
        {
            // FC 10 写多个寄存器
            var data = EncodeNumeric(original, point.DataType, "ABCD");
            return await WriteMultipleRegistersAsync(stream, address.Station, address.Offset, data, token);
        }
        else
        {
            // FC 06 写单个寄存器
            var data = EncodeNumeric(original, point.DataType, "ABCD");
            var value16 = (ushort)(data.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2)) : data[0]);
            var transaction = (ushort)Interlocked.Increment(ref _transactionId);
            var request = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0, 2), transaction);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4, 2), 6);
            request[6] = address.Station;
            request[7] = 0x06;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8, 2), address.Offset);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10, 2), value16);
            await stream.WriteAsync(request, token);
            await ReadExactlyAsync(stream, 7 + 6, token);
            return true;
        }
    }

    private async Task<bool> WriteMultipleRegistersAsync(NetworkStream stream, byte station, ushort offset, byte[] data, CancellationToken token)
    {
        var transaction = (ushort)Interlocked.Increment(ref _transactionId);
        var request = new byte[13 + data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(0, 2), transaction);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4, 2), (ushort)(7 + data.Length));
        request[6] = station;
        request[7] = 0x10;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8, 2), offset);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(10, 2), (ushort)(data.Length / 2));
        request[12] = (byte)data.Length;
        Buffer.BlockCopy(data, 0, request, 13, data.Length);
        await stream.WriteAsync(request, token);
        // 响应: header(7) + unit/fc/addr/qty(6)
        var resp = await ReadExactlyAsync(stream, 13, token);
        return resp[7] == 0x10;
    }

    private static object ConvertValue(byte[] bytes, PointDefinition point, byte function)
    {
        if (point.DataType.Equals("Bool", StringComparison.OrdinalIgnoreCase))
            return function is 1 or 2 ? (bytes.Length > 0 && (bytes[0] & 1) == 1) : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan()) != 0;
        var raw = DecodeNumeric(bytes, point.DataType, "ABCD");
        return raw * point.Scale + point.Offset;
    }

    private static bool IsTwoRegisterType(string dataType) => dataType.ToLowerInvariant() switch
    {
        "int32" or "uint32" or "float32" => true,
        _ => false
    };

    // 富文本地址解析，覆盖 HSL 文档列出的格式：100 / 0x100 / 1;100 / s=2;100 / x=4;100 / 100.10 / 0=1;100
    // 以及本项目历史格式：hr:100 / ir:100 / coil:100 / di:100
    private static ModbusAddress ParseAddress(string raw)
    {
        var address = raw.Trim();
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("Modbus 地址不能为空。");

        byte station = 1;
        var lower = address.ToLowerInvariant();

        // s=N 前缀指定从站号
        var stationMatch = System.Text.RegularExpressions.Regex.Match(lower, @"^s=(\d+);(.+)$");
        if (stationMatch.Success)
        {
            station = byte.Parse(stationMatch.Groups[1].Value);
            if (station == 0) station = 1;
            address = stationMatch.Groups[2].Value;
            lower = address.ToLowerInvariant();
        }

        // x=F 前缀指定功能码（1/2/3/4）
        var functionMatch = System.Text.RegularExpressions.Regex.Match(lower, @"^x=([1-4]);(.+)$");
        if (functionMatch.Success)
        {
            var function = byte.Parse(functionMatch.Groups[1].Value);
            var (offset, _) = ParseOffsetAndBit(functionMatch.Groups[2].Value);
            return new ModbusAddress(station, function, offset);
        }

        // 历史命名前缀
        if (lower.StartsWith("hr:")) return new ModbusAddress(station, 3, ParseOffset(lower[3..]));
        if (lower.StartsWith("ir:")) return new ModbusAddress(station, 4, ParseOffset(lower[3..]));
        if (lower.StartsWith("coil:")) return new ModbusAddress(station, 1, ParseOffset(lower[5..]));
        if (lower.StartsWith("di:")) return new ModbusAddress(station, 2, ParseOffset(lower[3..]));

        // 标准数字地址区间映射
        if (int.TryParse(lower, out var numeric))
        {
            if (numeric >= 40001 && numeric <= 49999) return new ModbusAddress(station, 3, (ushort)(numeric - 40001));
            if (numeric >= 30001 && numeric <= 39999) return new ModbusAddress(station, 4, (ushort)(numeric - 30001));
            if (numeric >= 10001 && numeric <= 19999) return new ModbusAddress(station, 2, (ushort)(numeric - 10001));
            if (numeric >= 1 && numeric <= 9999) return new ModbusAddress(station, 1, (ushort)(numeric - 1));
            return new ModbusAddress(station, 3, (ushort)numeric);
        }

        // 十六进制 0x100
        if (lower.StartsWith("0x") && int.TryParse(lower[2..], System.Globalization.NumberStyles.HexNumber, null, out var hex))
            return new ModbusAddress(station, 3, (ushort)hex);

        throw new InvalidOperationException($"无法解析 Modbus 地址 '{raw}'。");
    }

    private static (ushort offset, int bit) ParseOffsetAndBit(string raw)
    {
        var parts = raw.Split('.');
        var offset = ParseOffset(parts[0]);
        var bit = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : 0;
        return (offset, bit);
    }

    private static ushort ParseOffset(string raw) => ushort.TryParse(raw.Trim(), out var value) ? value : throw new InvalidOperationException($"非法的 Modbus 偏移 '{raw}'。");

    private sealed record ModbusAddress(byte Station, byte Function, ushort Offset);
}
