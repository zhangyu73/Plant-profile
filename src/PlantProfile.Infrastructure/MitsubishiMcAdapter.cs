using System.Globalization;
using System.Text.RegularExpressions;

namespace PlantProfile.Infrastructure;

// 三菱 MC (QnA 3E 帧二进制) 适配器。
// 对应 HSL 文档 MelsecMcNet，覆盖 D/M/X/Y/B/W/R/ZR/Z/SD 等地址格式。
// X/Y 地址为十六进制，其余为十进制；支持 D100.1 字位访问。
public sealed class MitsubishiMcAdapter : McBinaryAdapterBase
{
    public override string Protocol => "mitsubishi-mc";

    protected override McAddress ParseAddress(string raw)
    {
        var upper = raw.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(upper)) throw new InvalidOperationException("MC 地址不能为空。");

        // 字位访问：D100.1 / W10.3 / R5.7
        var bitMatch = Regex.Match(upper, @"^([DWRZ]|ZR|SD|T|C)(\d+)\.(\d+)$");
        if (bitMatch.Success)
        {
            var (area, _) = MapWordDevice(bitMatch.Groups[1].Value);
            var addrValue = int.Parse(bitMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            var bit = int.Parse(bitMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            if (bit is < 0 or > 15) throw new InvalidOperationException($"MC 位偏移必须在 0-15 范围内: '{raw}'。");
            return new McAddress(area, false, addrValue, bit);
        }

        // 位设备：M/L/F/V/B/S/SB/X/Y（X/Y 为十六进制）
        var bitDeviceMatch = Regex.Match(upper, @"^([MLFVBS]|SB|X|Y)([0-9A-Fa-f]+)$");
        if (bitDeviceMatch.Success)
        {
            var prefix = bitDeviceMatch.Groups[1].Value;
            var isHex = prefix is "X" or "Y";
            var num = isHex
                ? int.Parse(bitDeviceMatch.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(bitDeviceMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            var area = prefix switch
            {
                "M" => (byte)0x90,
                "L" => (byte)0x92,
                "F" => (byte)0x93,
                "V" => (byte)0x94,
                "B" => (byte)0xA0,
                "S" => (byte)0x98,
                "SB" => (byte)0x91,
                "X" => (byte)0x9C,
                "Y" => (byte)0x9D,
                _ => (byte)0x90
            };
            return new McAddress(area, true, num, -1);
        }

        // 字设备：D/W/R/ZR/Z/SD/T/C
        var wordMatch = Regex.Match(upper, @"^(ZR|SD|D|W|R|Z|T|C)(\d+)$");
        if (wordMatch.Success)
        {
            var (area, _) = MapWordDevice(wordMatch.Groups[1].Value);
            var addrValue = int.Parse(wordMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            return new McAddress(area, false, addrValue, -1);
        }

        throw new InvalidOperationException($"无法解析三菱 MC 地址 '{raw}'。");
    }

    private static (byte area, bool isWord) MapWordDevice(string prefix) => prefix switch
    {
        "D" => ((byte)0xA8, true),
        "W" => ((byte)0xB4, true),
        "R" => ((byte)0xAF, true),
        "ZR" => ((byte)0xB0, true),
        "Z" => ((byte)0xCC, true),
        "SD" => ((byte)0xA9, true),
        "T" => ((byte)0xC0, true),
        "C" => ((byte)0xC2, true),
        _ => throw new InvalidOperationException($"未知的三菱 MC 字设备 '{prefix}'。")
    };
}
