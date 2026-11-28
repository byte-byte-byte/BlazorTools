using System.Text;
using System.Text.RegularExpressions;

namespace BlazorTools.Client.Utils;

/// <summary>一次改写记录：类型 / 原文片段 / 汉语读法。</summary>
public sealed record NumberMark(string Kind, string Raw, string Spoken);

/// <summary>整段文本的转换结果：改写后的全文 + 逐处对照 + 数字个数。</summary>
public sealed record TextReading(string Text, List<NumberMark> Marks, int NumberCount);

/// <summary>
/// 把文本里的阿拉伯数字读成汉语口语（纯函数，不依赖 UI，便于单独验证）。
/// 口径：整数按 4 位一级（个 / 万 / 亿 / 万亿 / 亿亿）进位，小数「点」后逐位读，
/// 负数前置「负」，百分号读「百分之」，+ - * / = 读成加 减 乘 除 等于；
/// 千分位逗号只作分隔，前导零按编号逐位读。
/// </summary>
public static class ChineseNumberReader
{
    private static readonly string[] Dig = { "零", "一", "二", "三", "四", "五", "六", "七", "八", "九" };

    private static readonly string[] UUnit = { "", "十", "百", "千" };

    private static readonly string[] GUnit = { "", "万", "亿", "万亿", "亿亿" };

    // 数字主体：千分位写法优先，否则普通整数 + 可选小数
    private const string NumberPattern = @"\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?";

    private static readonly Regex RxPercent = new(
        $@"(?<![\d.])(?<sign>[+\-])?\s*(?<n>{NumberPattern})\s*%",
        RegexOptions.Compiled);

    private static readonly Regex RxNegative = new(
        $@"(?<![\d.])-\s*(?<n>{NumberPattern})",
        RegexOptions.Compiled);

    private static readonly Regex RxNumber = new(
        $@"(?<![\d.])(?<n>{NumberPattern})",
        RegexOptions.Compiled);

    // 两侧都是数字（阿拉伯数字或已转好的汉字数字）时才认作运算符，
    // 避免动到破折号、范围连字符之外的普通标点。
    private static readonly Regex RxOperator = new(
        @"(?<=[\d零一二三四五六七八九十百千万亿两])\s*(?<op>[+\-*/×÷=])\s*(?=[\d零一二三四五六七八九十百千万亿两])",
        RegexOptions.Compiled);

    /// <summary>把整段文本转成汉语口语。</summary>
    /// <param name="source">原文。</param>
    /// <param name="liang">位值 2 是否读「两」（两千 / 两万 / 两亿）；为 false 时读「二」。</param>
    /// <param name="symbols">是否把 + - * / = 读成中文。</param>
    public static TextReading ReadText(string? source, bool liang = true, bool symbols = true)
    {
        var marks = new List<NumberMark>();
        int numberCount = 0;

        if (string.IsNullOrWhiteSpace(source))
        {
            return new TextReading("", marks, 0);
        }

        // 全角数字与全角运算符先归一，后面只处理半角
        var s = Normalize(source);

        s = RxPercent.Replace(s, m =>
        {
            var spoken = (m.Groups["sign"].Value == "-" ? "负" : "") + "百分之" + ReadNumber(m.Groups["n"].Value, liang);
            marks.Add(new NumberMark("百分数", m.Value.Trim(), spoken));
            numberCount++;
            return spoken;
        });

        s = RxNegative.Replace(s, m =>
        {
            var spoken = "负" + ReadNumber(m.Groups["n"].Value, liang);
            marks.Add(new NumberMark("负数", m.Value.Trim(), spoken));
            numberCount++;
            return spoken;
        });

        s = RxNumber.Replace(s, m =>
        {
            var raw = m.Groups["n"].Value;
            var spoken = ReadNumber(raw, liang);
            marks.Add(new NumberMark(KindOf(raw), raw, spoken));
            numberCount++;
            return spoken;
        });

        // 运算符最后处理：此时两侧可能已经是汉字数字（如「一」+「一」）
        if (symbols)
        {
            s = RxOperator.Replace(s, m =>
            {
                var word = OperatorWord(m.Groups["op"].Value);
                marks.Add(new NumberMark("符号", m.Groups["op"].Value, word));
                return word;
            });
        }

        return new TextReading(s, marks, numberCount);
    }

    /// <summary>读一个数字字面量（可含千分位与小数），如 12345.67 → 一万两千三百四十五点六七。</summary>
    public static string ReadNumber(string raw, bool liang = true)
    {
        var n = raw.Replace(",", "");
        int dot = n.IndexOf('.');
        var intPart = dot >= 0 ? n[..dot] : n;
        var decPart = dot >= 0 ? n[(dot + 1)..] : "";

        // 前导零（订单号、编号）逐位读：007 → 零零七
        var head = intPart.Length > 1 && intPart[0] == '0'
            ? ReadDigits(intPart)
            : ReadInteger(intPart, liang);

        return decPart.Length == 0 ? head : head + "点" + ReadDigits(decPart);
    }

    /// <summary>逐位读，如 "0712" → 零七一二。</summary>
    public static string ReadDigits(string digits)
    {
        var sb = new StringBuilder(digits.Length);
        foreach (var c in digits)
        {
            sb.Append(Dig[c - '0']);
        }
        return sb.ToString();
    }

    /// <summary>读整数，按 4 位一级拼装，跨级空位只补一个「零」。</summary>
    public static string ReadInteger(string digits, bool liang = true)
    {
        digits = digits.TrimStart('0');
        if (digits.Length == 0) return "零";
        if (digits.Length > 20) return ReadDigits(digits);   // 超出「亿亿」能表达的范围，退回逐位读

        int pad = (4 - digits.Length % 4) % 4;
        var padded = new string('0', pad) + digits;

        var sb = new StringBuilder();
        bool zeroPending = false;
        bool tailZero = false;   // 上一级末位为零：本级与上级之间隔着空位，要补「零」

        for (int i = 0; i < padded.Length; i += 4)
        {
            var g = padded.Substring(i, 4);
            int gi = (padded.Length - i) / 4 - 1;   // 0=个 1=万 2=亿 3=万亿 4=亿亿

            if (g == "0000")
            {
                if (sb.Length > 0) zeroPending = true;   // 整级为零：留一个「零」待补
                continue;
            }

            // 三种空位都只读一个「零」：上级整级为零、本级首位为零、上级末位为零
            if (sb.Length > 0 && (zeroPending || g[0] == '0' || tailZero)) sb.Append('零');
            zeroPending = false;

            var body = g.TrimStart('0');
            var word = ReadGroup(body, liang);
            if (liang && body == "2" && gi > 0) word = "两";   // 两万 / 两亿
            sb.Append(word).Append(GUnit[gi]);
            tailZero = body.EndsWith('0');
        }

        var s = sb.ToString();
        if (s.StartsWith("一十")) s = s[1..];   // 一十二 → 十二、一十万 → 十万
        return s;
    }

    /// <summary>读一级内的 1~4 位（无前导零），如 "2345" → 两千三百四十五。</summary>
    private static string ReadGroup(string g, bool liang)
    {
        var sb = new StringBuilder();
        bool zeroPending = false;

        for (int i = 0; i < g.Length; i++)
        {
            int d = g[i] - '0';
            int pos = g.Length - 1 - i;   // 3=千 2=百 1=十 0=个

            if (d == 0)
            {
                if (sb.Length > 0) zeroPending = true;
                continue;
            }

            if (zeroPending)
            {
                sb.Append('零');
                zeroPending = false;
            }

            bool useLiang = liang && d == 2 && pos == 3;   // 两千 / 二千
            sb.Append(useLiang ? "两" : Dig[d]).Append(UUnit[pos]);
        }

        return sb.ToString();
    }

    private static string KindOf(string raw)
    {
        if (raw.Contains('.')) return "小数";
        if (raw.Contains(',')) return "千分位";
        if (raw.Length > 1 && raw[0] == '0') return "编号";
        return "整数";
    }

    private static string OperatorWord(string op) => op switch
    {
        "+" => "加",
        "-" => "减",
        "*" or "×" => "乘",
        "/" or "÷" => "除",
        "=" => "等于",
        _ => op,
    };

    /// <summary>全角数字与全角运算符归一成半角，避免同一段文本两种写法读不出来。</summary>
    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                >= '０' and <= '９' => (char)('0' + (c - '０')),
                '．' => '.',
                '％' => '%',
                '＋' => '+',
                '－' => '-',
                '＊' => '*',
                '／' => '/',
                '＝' => '=',
                _ => c,
            });
        }
        return sb.ToString();
    }
}
