using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using PlantProfile.Contracts;
using PlantProfile.Core;

namespace PlantProfile.Infrastructure;

// Allen-Bradley EtherNet/IP CIP 适配器（POC）。
// 对应 HSL 文档 AllenBradleyNet，地址为标签名（如 MyTag / Program:Main.Tag / ArrayTag[0]）。
// 当前实现 RegisterSession + SendRRData 非连接消息，覆盖基础 CIP 标签读写：
// Bool / Int16 / UInt16 / Int32 / UInt32 / Float32。复杂 UDT、STRING、连接型大包和 ForwardOpen 后续现场联调补齐。
public sealed class AllenBradleyAdapter : PlcAdapterBase, IProtocolAdapter
{
    public string Protocol => "allen-bradley";

    private const ushort CommandRegisterSession = 0x0065;
    private const ushort CommandUnregisterSession = 0x0066;
    private const ushort CommandSendRrData = 0x006F;
    private const ushort CipItemNullAddress = 0x0000;
    private const ushort CipItemUnconnectedData = 0x00B2;

    public async Task<bool> CheckConnectionAsync(Device device, CancellationToken cancellationToken)
    {
        try
        {
            using var client = await ConnectAsync(device.Host, device.Port, 3000, cancellationToken);
            await using var stream = client.GetStream();
            var session = await RegisterSessionAsync(stream, cancellationToken);
            await UnregisterSessionAsync(stream, session, cancellationToken);
            return true;
        }
        catch { return false; }
    }

    public async Task<PlcReadResult> ReadAsync(Device device, IReadOnlyCollection<PointDefinition> points, CancellationToken cancellationToken)
    {
        if (points.Count == 0) return new PlcReadResult(new Dictionary<string, object?>(), QualityCode.Uncertain, "没有启用的点位。");
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var point in points.Where(x => x.Enabled))
            {
                var result = await ReadValueAsync(device, point.Address, point.DataType, cancellationToken);
                if (result.Quality != QualityCode.Good) return new PlcReadResult(values, result.Quality, result.Error);
                values[point.Code] = ApplyPointScale(result.Value, point);
            }
            return new PlcReadResult(values, QualityCode.Good);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcReadResult(values, QualityCode.Bad, ex.Message);
        }
    }

    public async Task<PlcWriteResult> WriteAsync(Device device, IReadOnlyCollection<PointWriteRequest> points, CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (points.Count == 0) return new PlcWriteResult(results, QualityCode.Uncertain, "没有待写点位。");
        try
        {
            foreach (var point in points)
            {
                var result = await WriteValueAsync(device, point.Address, point.Value ?? 0, point.DataType, cancellationToken);
                results[point.Code] = result.Success;
                if (!result.Success) return new PlcWriteResult(results, result.Quality, result.Error);
            }
            return new PlcWriteResult(results, QualityCode.Good);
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
            var session = await RegisterSessionAsync(stream, cancellationToken);
            try
            {
                var path = EncodeSymbolicPath(address);
                var request = BuildCipRequest(0x4C, path, Array.Empty<byte>()); // Read Tag Service
                var response = await SendRrDataAsync(stream, session, request, cancellationToken);
                var payload = ParseCipResponse(response, 0x4C);
                if (payload.Length < 2) throw new InvalidOperationException("Allen-Bradley 读响应缺少类型码。");
                var typeCode = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(0, 2));
                var value = DecodeCipValue(typeCode, payload[2..], dataType);
                return new PlcValueReadResult(value, QualityCode.Good);
            }
            finally
            {
                await UnregisterSessionAsync(stream, session, cancellationToken);
            }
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
            var session = await RegisterSessionAsync(stream, cancellationToken);
            try
            {
                var path = EncodeSymbolicPath(address);
                var (typeCode, raw) = EncodeCipValue(value, dataType);
                var data = new byte[4 + raw.Length];
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0, 2), typeCode);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2, 2), 1); // element count
                Buffer.BlockCopy(raw, 0, data, 4, raw.Length);
                var request = BuildCipRequest(0x4D, path, data); // Write Tag Service
                var response = await SendRrDataAsync(stream, session, request, cancellationToken);
                ParseCipResponse(response, 0x4D);
                return new PlcValueWriteResult(true, QualityCode.Good);
            }
            finally
            {
                await UnregisterSessionAsync(stream, session, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            return new PlcValueWriteResult(false, QualityCode.Bad, ex.Message);
        }
    }

    private static async Task<uint> RegisterSessionAsync(NetworkStream stream, CancellationToken token)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(0, 2), 1);
        await WriteEncapsulationAsync(stream, CommandRegisterSession, 0, payload, token);
        var response = await ReadEncapsulationAsync(stream, token);
        if (response.Command != CommandRegisterSession) throw new InvalidOperationException("EtherNet/IP 注册会话响应命令不匹配。");
        if (response.Status != 0) throw new InvalidOperationException($"EtherNet/IP 注册会话失败: 0x{response.Status:X8}。");
        if (response.Session == 0) throw new InvalidOperationException("EtherNet/IP 注册会话未返回有效 Session。");
        return response.Session;
    }

    private static async Task UnregisterSessionAsync(NetworkStream stream, uint session, CancellationToken token)
    {
        if (session == 0) return;
        try { await WriteEncapsulationAsync(stream, CommandUnregisterSession, session, Array.Empty<byte>(), token); }
        catch { }
    }

    private static async Task<byte[]> SendRrDataAsync(NetworkStream stream, uint session, byte[] cipRequest, CancellationToken token)
    {
        var payload = new byte[16 + cipRequest.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), 0); // interface handle
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4, 2), 0); // timeout
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6, 2), 2); // item count
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(8, 2), CipItemNullAddress);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), CipItemUnconnectedData);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(14, 2), (ushort)cipRequest.Length);
        Buffer.BlockCopy(cipRequest, 0, payload, 16, cipRequest.Length);

        await WriteEncapsulationAsync(stream, CommandSendRrData, session, payload, token);
        var response = await ReadEncapsulationAsync(stream, token);
        if (response.Command != CommandSendRrData) throw new InvalidOperationException("EtherNet/IP SendRRData 响应命令不匹配。");
        if (response.Status != 0) throw new InvalidOperationException($"EtherNet/IP SendRRData 失败: 0x{response.Status:X8}。");
        return ExtractUnconnectedData(response.Payload);
    }

    private static async Task WriteEncapsulationAsync(NetworkStream stream, ushort command, uint session, byte[] payload, CancellationToken token)
    {
        var header = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0, 2), command);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), session);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), 0);
        await stream.WriteAsync(header, token);
        if (payload.Length > 0) await stream.WriteAsync(payload, token);
    }

    private static async Task<EncapsulationFrame> ReadEncapsulationAsync(NetworkStream stream, CancellationToken token)
    {
        var header = await ReadExactlyAsync(stream, 24, token);
        var command = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2));
        var length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2, 2));
        var session = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        var status = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var payload = length > 0 ? await ReadExactlyAsync(stream, length, token) : Array.Empty<byte>();
        return new EncapsulationFrame(command, session, status, payload);
    }

    private static byte[] ExtractUnconnectedData(byte[] payload)
    {
        if (payload.Length < 8) throw new InvalidOperationException("SendRRData 响应过短。");
        var itemCount = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6, 2));
        var offset = 8;
        for (var i = 0; i < itemCount; i++)
        {
            if (offset + 4 > payload.Length) throw new InvalidOperationException("SendRRData CPF 项越界。");
            var itemType = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset, 2));
            var itemLength = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset + 2, 2));
            offset += 4;
            if (offset + itemLength > payload.Length) throw new InvalidOperationException("SendRRData CPF 数据越界。");
            if (itemType == CipItemUnconnectedData) return payload[offset..(offset + itemLength)];
            offset += itemLength;
        }
        throw new InvalidOperationException("SendRRData 响应未包含 CIP 数据项。");
    }

    private static byte[] ParseCipResponse(byte[] response, byte requestService)
    {
        if (response.Length < 4) throw new InvalidOperationException("CIP 响应过短。");
        var expected = (byte)(requestService | 0x80);
        if (response[0] != expected) throw new InvalidOperationException($"CIP 响应服务码不匹配: 0x{response[0]:X2}。");
        var generalStatus = response[2];
        var additionalSize = response[3];
        var dataOffset = 4 + additionalSize * 2;
        if (generalStatus != 0)
        {
            var detail = response.Length >= dataOffset ? BitConverter.ToString(response[4..dataOffset]) : string.Empty;
            throw new InvalidOperationException($"CIP 服务返回错误: 0x{generalStatus:X2} {detail}。");
        }
        if (dataOffset > response.Length) throw new InvalidOperationException("CIP 附加状态长度异常。");
        return response[dataOffset..];
    }

    private static byte[] BuildCipRequest(byte service, byte[] path, byte[] data)
    {
        if (path.Length % 2 != 0) throw new InvalidOperationException("CIP 路径长度必须为偶数字节。");
        var request = new byte[2 + path.Length + data.Length];
        request[0] = service;
        request[1] = (byte)(path.Length / 2);
        Buffer.BlockCopy(path, 0, request, 2, path.Length);
        if (data.Length > 0) Buffer.BlockCopy(data, 0, request, 2 + path.Length, data.Length);
        return request;
    }

    private static byte[] EncodeSymbolicPath(string rawAddress)
    {
        var address = rawAddress.Trim();
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("Allen-Bradley 标签地址不能为空。");
        var bytes = new List<byte>();
        foreach (var segment in SplitTagPath(address))
        {
            var text = segment.Name;
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException($"Allen-Bradley 标签地址 '{rawAddress}' 包含空段。");
            var nameBytes = Encoding.ASCII.GetBytes(text);
            if (nameBytes.Length > 255) throw new InvalidOperationException($"Allen-Bradley 标签段过长: {text}。");
            bytes.Add(0x91);
            bytes.Add((byte)nameBytes.Length);
            bytes.AddRange(nameBytes);
            if (nameBytes.Length % 2 == 1) bytes.Add(0x00);
            foreach (var index in segment.Indices) AddLogicalIndex(bytes, index);
        }
        if (bytes.Count % 2 == 1) bytes.Add(0x00);
        return bytes.ToArray();
    }

    private static IReadOnlyList<TagPathSegment> SplitTagPath(string address)
    {
        return address.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseTagSegment)
            .ToArray();
    }

    private static TagPathSegment ParseTagSegment(string segment)
    {
        var indices = new List<int>();
        var name = Regex.Replace(segment, @"\[(\d+)\]", match =>
        {
            indices.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            return string.Empty;
        });
        if (name.Contains('[', StringComparison.Ordinal) || name.Contains(']', StringComparison.Ordinal))
            throw new InvalidOperationException($"Allen-Bradley 数组下标格式无效: {segment}。");
        return new TagPathSegment(name, indices);
    }

    private static void AddLogicalIndex(List<byte> bytes, int index)
    {
        if (index < 0) throw new InvalidOperationException("Allen-Bradley 数组下标不能为负数。");
        if (index <= byte.MaxValue)
        {
            bytes.Add(0x28); bytes.Add((byte)index);
        }
        else if (index <= ushort.MaxValue)
        {
            bytes.Add(0x29); bytes.Add(0x00);
            Span<byte> tmp = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, (ushort)index);
            bytes.Add(tmp[0]); bytes.Add(tmp[1]);
        }
        else
        {
            bytes.Add(0x2A); bytes.Add(0x00);
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, (uint)index);
            bytes.AddRange(tmp.ToArray());
        }
    }

    private static object DecodeCipValue(ushort typeCode, byte[] data, string requestedDataType)
    {
        var dt = NormalizeDataType(requestedDataType);
        if (dt == "bool" || typeCode == 0x00C1) return data.Length > 0 && data[0] != 0;
        return typeCode switch
        {
            0x00C2 => data.Length >= 1 ? (sbyte)data[0] : 0,
            0x00C3 => Require(data, 2, "INT") is var d ? BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(0, 2)) : 0,
            0x00C4 => Require(data, 4, "DINT") is var d ? BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0, 4)) : 0,
            0x00C5 => Require(data, 8, "LINT") is var d ? BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(0, 8)) : 0,
            0x00C6 => data.Length >= 1 ? data[0] : 0,
            0x00C7 => Require(data, 2, "UINT") is var d ? BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(0, 2)) : 0,
            0x00C8 => Require(data, 4, "UDINT") is var d ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(0, 4)) : 0,
            0x00CA => Require(data, 4, "REAL") is var d ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0, 4))) : 0,
            _ => throw new InvalidOperationException($"暂不支持 CIP 类型码 0x{typeCode:X4} 的解析。")
        };
    }

    private static (ushort TypeCode, byte[] Data) EncodeCipValue(object value, string dataType)
    {
        var dt = NormalizeDataType(dataType);
        return dt switch
        {
            "bool" => (0x00C1, new[] { ToBool(value) ? (byte)1 : (byte)0 }),
            "int16" => (0x00C3, WriteInt16(Convert.ToInt16(value, CultureInfo.InvariantCulture))),
            "uint16" => (0x00C7, WriteUInt16(Convert.ToUInt16(value, CultureInfo.InvariantCulture))),
            "int32" => (0x00C4, WriteInt32(Convert.ToInt32(value, CultureInfo.InvariantCulture))),
            "uint32" => (0x00C8, WriteUInt32(Convert.ToUInt32(value, CultureInfo.InvariantCulture))),
            "float32" => (0x00CA, WriteSingle(Convert.ToSingle(value, CultureInfo.InvariantCulture))),
            _ => throw new InvalidOperationException($"Allen-Bradley POC 暂不支持写入数据类型 '{dataType}'。")
        };
    }

    private static bool ToBool(object value)
    {
        if (value is bool b) return b;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return bool.TryParse(text, out var parsed) ? parsed : Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0;
    }

    private static byte[] Require(byte[] data, int length, string typeName)
    {
        if (data.Length < length) throw new InvalidOperationException($"CIP {typeName} 数据长度不足。");
        return data;
    }

    private static byte[] WriteInt16(short value) { var b = new byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, value); return b; }
    private static byte[] WriteUInt16(ushort value) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, value); return b; }
    private static byte[] WriteInt32(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, value); return b; }
    private static byte[] WriteUInt32(uint value) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, value); return b; }
    private static byte[] WriteSingle(float value) { var b = BitConverter.GetBytes(value); return BitConverter.IsLittleEndian ? b : b.Reverse().ToArray(); }

    private static object? ApplyPointScale(object? value, PointDefinition point)
    {
        if (value is null || value is bool || value is string) return value;
        if (double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var n))
            return n * point.Scale + point.Offset;
        return value;
    }

    private sealed record EncapsulationFrame(ushort Command, uint Session, uint Status, byte[] Payload);
    private sealed record TagPathSegment(string Name, IReadOnlyList<int> Indices);
}

