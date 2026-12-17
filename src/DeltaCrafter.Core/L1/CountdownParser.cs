using System.Text;
using System.Text.RegularExpressions;

namespace DeltaCrafter.Core.L1;

/// <summary>
/// 游戏剩余时间文本解析。支持三类格式:
/// 1) 冒号计时 "HH:MM:SS"(含全角冒号;分/秒域校验 0-59,避免把杂散数字拼成时间);
/// 2) 带「剩余时间」标签的三数字组(OCR 允许把冒号读成顿号或空格);
/// 3) 中文计时 "X天X小时X分钟X秒"(至少出现一个单位)。
/// 解析前折算常见 OCR 形近误读(O→0、l/I/|→1、S→5、B→8、Z→2)。
/// 解析失败返回 false,由调用方判为步骤失败——绝不猜一个默认时长。
/// </summary>
public static partial class CountdownParser
{
    // 数字必须完整。不能把 05:23:75 的秒截成 7,也不能从四段数字中截取后三段。
    private const string EndOfTime = @"(?![ \t:、,.;·]*\d)";
    [GeneratedRegex(@"(?<!\d)(?<!\d[ \t]*:[ \t]*)([0-9]{1,3})[ \t]*:[ \t]*([0-5]?[0-9])[ \t]*:[ \t]*([0-5]?[0-9])" + EndOfTime)]
    private static partial Regex ColonPattern();

    // 2560×1440 实测「07:59:52」会被读成「剩 余 时 间 ： 07 、 59 52」。
    // 只有标签完整、恰好三个合法数字组且组间仅含已观察到的分隔符时才采信;
    // 不能把任意三个界面数字宽泛拼成倒计时。
    [GeneratedRegex(@"剩[ \t]*余[ \t]*时[ \t]*间[ \t]*[:、]?[ \t]*" +
        @"([0-9]{1,3})[ \t:、,.;·]+([0-5]?[0-9])[ \t:、,.;·]+([0-5]?[0-9])" + EndOfTime)]
    private static partial Regex LabelledSeparatedDigitsPattern();

    // 先确认至少一个带单位的数字,避免在普通物品名的每个字符上产生空匹配。
    [GeneratedRegex(@"(?<!\d)(?=[0-9]{1,3}\s*(?:天|小时|时|分|秒))" +
        @"(?:([0-9]{1,3})\s*天\s*)?(?:([0-9]{1,3})\s*(?:小时|时)\s*)?" +
        @"(?:([0-9]{1,3})\s*分钟?\s*)?(?:([0-9]{1,3})\s*秒)?")]
    private static partial Regex CjkPattern();

    public static bool TryParse(string? ocrText, out TimeSpan remaining)
    {
        remaining = default;
        if (string.IsNullOrWhiteSpace(ocrText)) return false;
        string folded = FoldDigitLookalikes(ocrText);

        var m = ColonPattern().Match(folded);
        if (!m.Success) m = LabelledSeparatedDigitsPattern().Match(folded);
        if (m.Success)
        {
            remaining = new TimeSpan(GroupValue(m, 1), GroupValue(m, 2), GroupValue(m, 3));
            return true;
        }

        m = CjkPattern().Match(folded);
        if (!m.Success) return false;
        remaining = new TimeSpan(GroupValue(m, 1), GroupValue(m, 2), GroupValue(m, 3), GroupValue(m, 4));
        return true;
    }

    private static int GroupValue(Match m, int index) =>
        m.Groups[index].Success ? int.Parse(m.Groups[index].ValueSpan) : 0;

    private static string FoldDigitLookalikes(string s)
    {
        // 「:0」两个字符常被 OCR 合并误读成摄氏度符号(实测 04:03:05 → 「04：03℃5」、
        // 「04℃3℃6」):先做字符串级还原,再逐字符折叠。℃ 不会出现在物品名里,无误伤面。
        s = s.Replace("℃", ":0");
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                'O' or 'o' or 'О' or 'о' => '0', // 含西里尔 O
                '口' or '囗' or '〇' or '○' => '0', // 中文 OCR 把 0 误读成口形字(实测「04」读作「口4」)
                'l' or 'I' or '|' => '1',
                'S' or 's' => '5',
                'B' => '8',
                'Z' or 'z' => '2',
                '：' => ':',
                '，' => ':', // 实测冒号被误读成全角逗号(11:31:48 → 「11：31，48」)
                _ => c,
            });
        }
        return sb.ToString();
    }
}
