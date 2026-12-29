using System.Buffers.Binary;
using System.Net.Sockets;
using PlantProfile.Contracts;

namespace PlantProfile.Infrastructure;

// 协议适配器执行层共享基类：统一 TCP 连接/读取、字节序编解码、缩放。
// 各协议适配器只需实现本协议的报文组帧、地址解析与值映射。
public abstract class PlcAdapterBase
{
    private const int DefaultConnectTimeoutMs = 3000;
    private const int DefaultReadTimeoutMs = 5000;

    protected static async Task<TcpClient> ConnectAsync(string host, int port, int connectTimeoutMs, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromMilliseconds(connectTimeoutMs <= 0 ? DefaultConnectTimeoutMs : connectTimeoutMs));
        await client.ConnectAsync(host, port, linked.Token);
        return client;
    }

    protected static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken token)
    {
        var read = 0;
        while (read < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), token);
            if (n == 0) throw new IOException("PLC 连接已被对端关闭。");
            read += n;
        }
    }

    protected static async Task ReadExactlyAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken token)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[read..], token);
            if (n == 0) throw new IOException("PLC 连接已被对端关闭。");
            read += n;
        }
    }

    protected static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int length, CancellationToken token)
    {
        var buffer = new byte[length];
        await ReadExactlyAsync(stream, buffer, 0, length, token);
        return buffer;
    }

    protected static double ApplyScale(double raw, double scale, double offset) => raw * scale + offset;

    // 逆缩放：把写入的工程值还原为 PLC 原始数值（value - offset）/ scale
    protected static double InvertScale(double engineered, double scale, double offset) =>
        scale == 0 ? engineered : (engineered - offset) / scale;

    // 把外部数据类型名标准化为小写
    protected static string NormalizeDataType(string dataType) => (dataType ?? string.Empty).Trim().ToLowerInvariant();

    // 4 字节负载按 DataFormat 字节序重排后返回；dataFormat 默认 ABCD（大端原序）
    // ABCD: 大端原序；BADC: 字内字节交换；CDAB: 字交换；DCBA: 全反序
    protected static byte[] ApplyDataFormat(byte[] data, int offset, int length, string? dataFormat)
    {
        if (length != 4 || data is null) return data is null ? Array.Empty<byte>() : data;
        var f = (dataFormat ?? "ABCD").Trim().ToUpperInvariant();
        var b0 = data[offset];
        var b1 = data[offset + 1];
        var b2 = data[offset + 2];
        var b3 = data[offset + 3];
        return f switch
        {
            "ABCD" => new[] { b0, b1, b2, b3 },
            "BADC" => new[] { b1, b0, b3, b2 },
            "CDAB" => new[] { b2, b3, b0, b1 },
            "DCBA" => new[] { b3, b2, b1, b0 },
            _ => new[] { b0, b1, b2, b3 }
        };
    }

    // 把 2/4 字节大端负载解析为 double（已应用字节序），供 Modbus/FINS 等使用
    protected static double DecodeNumeric(byte[] data, string dataType, string? dataFormat)
    {
        var dt = NormalizeDataType(dataType);
        return dt switch
        {
            "bool" => data.Length > 0 ? (data[0] != 0 ? 1 : 0) : 0,
            "int16" => BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(0, 2)),
            "uint16" => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2)),
            "int32" => BinaryPrimitives.ReadInt32BigEndian(ApplyDataFormat(data, 0, 4, dataFormat).AsSpan()),
            "uint32" => BinaryPrimitives.ReadUInt32BigEndian(ApplyDataFormat(data, 0, 4, dataFormat).AsSpan()),
            "float32" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(ApplyDataFormat(data, 0, 4, dataFormat).AsSpan())),
            "float64" => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(0, 8))),
            "int64" => BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(0, 8)),
            "uint64" => BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(0, 8)),
            _ => throw new InvalidOperationException($"不支持的数据类型 '{dataType}'。")
        };
    }

    // 把 double 工程值编码为指定类型的大端字节数组（4 字节类型应用字节序）
    protected static byte[] EncodeNumeric(double value, string dataType, string? dataFormat)
    {
        var dt = NormalizeDataType(dataType);
        return dt switch
        {
            "bool" => new byte[] { value != 0 ? (byte)1 : (byte)0 },
            "int16" => ToBytes(BitConverter.GetBytes((short)Math.Round(value)), true),
            "uint16" => ToBytes(BitConverter.GetBytes((ushort)Math.Round(value)), true),
            "int32" => ToBytes(BitConverter.GetBytes((int)Math.Round(value)), true, dataFormat),
            "uint32" => ToBytes(BitConverter.GetBytes((uint)Math.Round(value)), true, dataFormat),
            "float32" => ToBytes(BitConverter.GetBytes((float)value), true, dataFormat),
            "float64" => ToBytes(BitConverter.GetBytes(value), true),
            "int64" => ToBytes(BitConverter.GetBytes((long)Math.Round(value)), true),
            "uint64" => ToBytes(BitConverter.GetBytes((ulong)Math.Round(value)), true),
            _ => throw new InvalidOperationException($"不支持的数据类型 '{dataType}'。")
        };
    }

    // 把小端字节数组转换为大端（bigEndian=true 时反序），4 字节类型再按 dataFormat 重排
    private static byte[] ToBytes(byte[] littleEndian, bool bigEndian, string? dataFormat = null)
    {
        if (bigEndian) littleEndian = littleEndian.Reverse().ToArray();
        if (littleEndian.Length == 4) return ApplyDataFormat(littleEndian, 0, 4, dataFormat);
        return littleEndian;
    }
}
