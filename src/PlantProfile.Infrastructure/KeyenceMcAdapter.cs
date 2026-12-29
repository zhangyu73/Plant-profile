using System.Globalization;
using System.Text.RegularExpressions;

namespace PlantProfile.Infrastructure;

// 基恩士 MC (QnA 3E 帧二进制) 适配器。
// 对应 HSL 文档 KeyenceMcNet（继承自 MelsecMcNet）。
// 地址同时支持三菱格式(D/M/X/Y/B)与基恩士格式(DM/EM/R/ZR)。
// X/Y 地址为十六进制，其余为十进制。
public sealed class KeyenceMcAdapter : McBinaryAdapterBase
{
    public override string Protocol => "keyence-mc";

    protected override McAddress ParseAddress(string raw)
    {
        var upper = raw.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(upper)) throw new InvalidOperationException("MC 地址不能为空。");

        // 位设备：M/X/Y/B（X/Y 为十六进制）
        var bitMatch = Regex.Match(upper, @"^([MXYB])([0-9A-Fa-f]+)$");
        if (bitMatch.Success)
        {
            var prefix = bitMatch.Groups[1].Value;
            var isHex = prefix is "X" or "Y";
            var num = isHex
                ? int.Parse(bitMatch.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(bitMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            byte area = prefix switch { "M" => 0x90, "X" => 0x9C, "Y" => 0x9D, "B" => 0xA0, _ => (byte)0x90 };
            return new McAddress(area, true, num, -1);
        }

        // 字设备：DM/EM/R/ZR/D（基恩士风格 + 三菱兼容）
        var wordMatch = Regex.Match(upper, @"^(DM|EM|ZR|R|D)(\d+)$");
        if (wordMatch.Success)
        {
            var prefix = wordMatch.Groups[1].Value;
            byte area = prefix switch
            {
                "DM" => 0xA8,  // 数据内存，等同三菱 D
                "D" => 0xA8,
                "EM" => 0xB4,  // 扩展数据内存，映射到 W 区域（需现场确认）
                "R" => 0xAF,
                "ZR" => 0xB0,
                _ => (byte)0xA8
            };
            var addrValue = int.Parse(wordMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            return new McAddress(area, false, addrValue, -1);
        }

        throw new InvalidOperationException($"无法解析基恩士 MC 地址 '{raw}'。");
    }
}
