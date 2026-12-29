using System.Globalization;
using System.Text.RegularExpressions;

namespace PlantProfile.Infrastructure;

// 松下 MC (QnA 3E 帧二进制) 适配器。
// 对应 HSL 文档 PanasonicMcNet（继承自 MelsecMcNet）。
// 地址支持 DT/LD/SD/D/R/X/Y 等松下风格及三菱兼容格式。
// X/Y 地址为十六进制，其余为十进制。
public sealed class PanasonicMcAdapter : McBinaryAdapterBase
{
    public override string Protocol => "panasonic-mc";

    protected override McAddress ParseAddress(string raw)
    {
        var upper = raw.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(upper)) throw new InvalidOperationException("MC 地址不能为空。");

        // 位设备：X/Y（十六进制）/M
        var bitMatch = Regex.Match(upper, @"^([XYM])([0-9A-Fa-f]+)$");
        if (bitMatch.Success)
        {
            var prefix = bitMatch.Groups[1].Value;
            var isHex = prefix is "X" or "Y";
            var num = isHex
                ? int.Parse(bitMatch.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(bitMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            byte area = prefix switch { "X" => 0x9C, "Y" => 0x9D, "M" => 0x90, _ => (byte)0x90 };
            return new McAddress(area, true, num, -1);
        }

        // 字设备：DT/LD/SD/D/R（松下风格 + 三菱兼容）
        var wordMatch = Regex.Match(upper, @"^(DT|LD|SD|D|R)(\d+)$");
        if (wordMatch.Success)
        {
            var prefix = wordMatch.Groups[1].Value;
            byte area = prefix switch
            {
                "DT" => 0xA8,  // 数据表，等同三菱 D
                "D" => 0xA8,
                "LD" => 0xB4,  // 链接数据，映射到 W 区域（需现场确认）
                "SD" => 0xA9,  // 特殊数据
                "R" => 0xAF,
                _ => (byte)0xA8
            };
            var addrValue = int.Parse(wordMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            return new McAddress(area, false, addrValue, -1);
        }

        throw new InvalidOperationException($"无法解析松下 MC 地址 '{raw}'。");
    }
}
