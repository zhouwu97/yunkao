using System.Text.RegularExpressions;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>
/// 把 AI 返回的答案整理成与平台抓取的原始答案相同的格式：
/// 选择题只留字母（"B"、"ABD"），判断题为“对/错”，填空题各空用中文分号连接，其余题型保留正文。
/// 规则与 Python 端 modules/answer_format.py 保持一致。
/// </summary>
public static partial class AiAnswerFormatter
{
    private const string ImageMarker = "![img]<";
    private static readonly string[] LongTypeKeywords =
        ["计算", "综合", "分析", "简答", "论述", "证明", "设计", "应用", "编程", "写作", "作文", "翻译", "材料", "合成", "案例"];
    private static readonly HashSet<string> JudgeFalse =
        ["不正确", "不对", "错误", "错", "×", "✗", "✘", "X", "FALSE", "F", "否", "NO", "N"];

    [GeneratedRegex(@"^\s*(?:正确答案|参考答案|标准答案|答案|(?i:correct\s+answer|answer))\s*(?:应该?|是|为|is)?\s*[:：]?\s*")]
    private static partial Regex AnswerPrefix();

    [GeneratedRegex(@"^(不正确|不对|错误|错|×|✗|✘|X|FALSE|F|否|NO|N|正确|对|√|✓|✔|TRUE|T|是|YES|Y)(?![A-Z])")]
    private static partial Regex JudgeWord();

    [GeneratedRegex(@"^\s*([A-Ha-h])\s*[.．、:：)）]\s*")]
    private static partial Regex OptionLabel();

    [GeneratedRegex(@"^\s*(?:第?\s*\d{1,2}\s*空|空\s*\d{1,2}|[（(]\s*\d{1,2}\s*[)）]|\d{1,2}\s*[.．、:：)）](?!\d)|[①-⑳])\s*[:：]?\s*")]
    private static partial Regex BlankLabel();

    [GeneratedRegex(@"\s*(?:[（(]\s*\d{1,2}\s*[)）]|[①-⑳]|第?\s*\d{1,2}\s*空\s*[:：]?|空\s*\d{1,2}\s*[:：]?)\s*")]
    private static partial Regex InlineBlank();

    [GeneratedRegex(@"^(?:选|选择)?[A-H]+[。.]?$|^[A-H](?:[,，、;；/和与及][A-H])+$")]
    private static partial Regex LetterList();

    [GeneratedRegex(@"(?:^|[\s;；,，、])([A-Ha-h])\s*[.．、:：)）]")]
    private static partial Regex LabelledLetter();

    [GeneratedRegex(@"^(?:选|选择)?\s*([A-H])(?![A-Za-z])")]
    private static partial Regex LeadingLetter();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static string Normalize(Question question, string? answer)
    {
        ArgumentNullException.ThrowIfNull(question);
        string text = (answer ?? "").Trim();
        if (text.Length == 0) return text;
        text = AnswerPrefix().Replace(text, "", 1).Trim();
        if (text.Contains(ImageMarker, StringComparison.Ordinal)) return text;

        return Kind(question) switch
        {
            "judge" => NormalizeJudge(text, question.Options),
            "choice" => NormalizeChoice(text, question.Options),
            "fill" => NormalizeFill(text),
            _ => text,
        };
    }

    private static string Kind(Question question)
    {
        string type = question.QuestionType ?? "";
        if (type.Contains("判断", StringComparison.Ordinal)) return "judge";
        if (type.Contains("填空", StringComparison.Ordinal)) return "fill";
        if (type.Contains('选') || (question.Options.Count > 0 && !LongTypeKeywords.Any(type.Contains))) return "choice";
        return "open";
    }

    private static List<(string Letter, string Body)> OptionBodies(IReadOnlyList<string> options)
    {
        var bodies = new List<(string, string)>();
        for (int index = 0; index < options.Count; index++)
        {
            string option = options[index] ?? "";
            Match label = OptionLabel().Match(option);
            string letter = label.Success ? label.Groups[1].Value.ToUpperInvariant() : ((char)('A' + index)).ToString();
            bodies.Add((letter, label.Success ? option[label.Length..].Trim() : option.Trim()));
        }
        return bodies;
    }

    private static string Compact(string value) => Whitespace().Replace(value, "").ToUpperInvariant();

    private static string NormalizeChoice(string text, IReadOnlyList<string> options)
    {
        List<(string Letter, string Body)> bodies = OptionBodies(options);
        HashSet<string> allowed = bodies.Count > 0
            ? bodies.Select(item => item.Letter).ToHashSet()
            : ["A", "B", "C", "D", "E", "F", "G", "H"];
        string compact = Compact(text);
        var compactBodies = bodies.Select(item => (item.Letter, Body: Compact(item.Body))).ToList();

        // 依次尝试；某一步得到的字母不在选项范围内（如选项正文就是 "g"）就继续下一步
        Func<List<string>>[] stages =
        [
            () => LetterList().IsMatch(compact)
                ? compact.Where(ch => ch is >= 'A' and <= 'H').Select(ch => ch.ToString()).ToList()
                : [],
            () => LabelledLetter().Matches(text).Select(m => m.Groups[1].Value.ToUpperInvariant()).ToList(),
            () => LeadingLetter().Match(text) is { Success: true } lead ? [lead.Groups[1].Value] : [],
            () => compactBodies.Where(item => item.Body.Length > 0 && item.Body == compact).Select(item => item.Letter).ToList(),
            () =>
            {
                var hits = compactBodies.Where(item => item.Body.Length >= 2 && compact.Contains(item.Body, StringComparison.Ordinal)).ToList();
                // 一个选项文字包含另一个（had lived ⊃ lived）时只保留较长的
                return hits
                    .Where(hit => !hits.Any(other => other.Body != hit.Body && other.Body.Contains(hit.Body, StringComparison.Ordinal)))
                    .Select(hit => hit.Letter)
                    .ToList();
            },
        ];
        foreach (Func<List<string>> stage in stages)
        {
            List<string> letters = stage();
            if (letters.Count > 0 && letters.All(allowed.Contains))
            {
                return string.Concat(letters.Distinct().Order(StringComparer.Ordinal));
            }
        }
        return text;
    }

    private static string NormalizeJudge(string text, IReadOnlyList<string> options)
    {
        string compact = Regex.Replace(text, @"[\s。．.!！]", "").ToUpperInvariant();
        Match label = Regex.Match(text.Trim(), @"^([A-Ha-h])\s*(?:[.．、:：)）].*)?$", RegexOptions.Singleline);
        if (label.Success)
        {
            string letter = label.Groups[1].Value.ToUpperInvariant();
            (string Letter, string Body) option = OptionBodies(options).FirstOrDefault(item => item.Letter == letter);
            if (option.Letter is null) return text;
            compact = Compact(option.Body);
        }

        Match word = JudgeWord().Match(compact);
        if (!word.Success) return text;
        return JudgeFalse.Contains(word.Groups[1].Value) ? "错" : "对";
    }

    private static string NormalizeFill(string text)
    {
        string[] parts;
        if (text.IndexOfAny([';', '；']) >= 0) parts = Regex.Split(text, @"\s*[；;]\s*");
        else if (text.Contains('\n')) parts = text.Split('\n');
        else if (Regex.IsMatch(text, @"\S {2,}\S")) parts = Regex.Split(text, " {2,}");
        else if (InlineBlank().Matches(text).Count >= 2 && InlineBlank().Match(text).Index == 0) parts = InlineBlank().Split(text);
        else return BlankLabel().IsMatch(text) ? BlankLabel().Replace(text, "", 1).Trim() : text;

        string[] cleaned = parts
            .Select(part => BlankLabel().Replace(part, "", 1).Trim())
            .Where(part => part.Length > 0)
            .ToArray();
        return cleaned.Length > 0 ? string.Join("；", cleaned) : text;
    }
}
