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

    [GeneratedRegex(@"^(不正确|不对|错误|错|×|✗|✘|X|FALSE|F|否|NO|N|正确|对|√|✓|✔|TRUE|T|是|YES|Y)$")]
    private static partial Regex JudgeWord();

    [GeneratedRegex(@"^\s*([A-Ha-h])\s*[.．、:：)）]\s*")]
    private static partial Regex OptionLabel();

    [GeneratedRegex(@"^\s*(?:第?\s*\d{1,2}\s*空|空\s*\d{1,2}|[（(]\s*\d{1,2}\s*[)）]|\d{1,2}\s*[.．、:：)）](?!\d)|[①-⑳])\s*[:：]?\s*")]
    private static partial Regex BlankLabel();

    [GeneratedRegex(@"\s*(?:[（(]\s*\d{1,2}\s*[)）]|[①-⑳]|第?\s*\d{1,2}\s*空\s*[:：]?|空\s*\d{1,2}\s*[:：]?)\s*")]
    private static partial Regex InlineBlank();

    [GeneratedRegex(@"^(?:选|选择)?[A-H]+[。.]?$|^[A-H](?:[,，、;；/和与及][A-H])+$")]
    private static partial Regex LetterList();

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

    public static bool IsValid(Question question, string answer)
    {
        switch (Kind(question))
        {
            case "judge": return answer is "对" or "错";
            case "correction": return !Regex.IsMatch(answer, @"^(?:错[误]?|不正确|不对|×|[A-H]|FALSE|否)[。.!！]?$", RegexOptions.IgnoreCase);
            case "choice":
                var labels = OptionBodies(question.Options).Select(x => x.Letter).ToHashSet();
                return answer.Length > 0 && answer.All(c => labels.Contains(c.ToString()))
                    && (!Regex.IsMatch(question.QuestionType, "单选|单项选择") || answer.Length == 1);
            default: return true;
        }
    }

    /// <summary>简答、计算等需要写出过程的题。</summary>
    internal static bool IsOpenQuestion(Question question) => Kind(question) == "open";

    private static string Kind(Question question)
    {
        string type = question.QuestionType ?? "";
        if (Regex.IsMatch(type, "改错|纠错|辨析")) return "correction";
        if (type.Contains("判断", StringComparison.Ordinal)) return "judge";
        if (type.Contains("填空", StringComparison.Ordinal)) return "fill";
        if (type.Contains("不定项") || type.Contains('选') || (question.Options.Count >= 2 && !LongTypeKeywords.Any(type.Contains))) return "choice";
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

        if (LetterList().IsMatch(compact))
        {
            var letters = compact.Where(ch => ch is >= 'A' and <= 'H').Select(ch => ch.ToString()).ToList();
            if (letters.All(allowed.Contains)) return string.Concat(letters.Distinct().Order(StringComparer.Ordinal));
        }
        var exact = compactBodies.Where(item => item.Body == compact).ToArray();
        if (exact.Length == 1) return exact[0].Letter;
        // 仅解析独立的选项列表，不从解释中的“排除 A、B”猜答案。
        var selected = new HashSet<string>();
        foreach (string part in Regex.Split(text, @"[；;\n]"))
        {
            var label = OptionLabel().Match(part);
            if (!label.Success) { selected.Clear(); break; }
            string letter = label.Groups[1].Value.ToUpperInvariant();
            string body = Compact(part[label.Length..]);
            if (!compactBodies.Any(item => item.Letter == letter && (body == "" || body == item.Body)))
                return text;
            selected.Add(letter);
        }
        if (selected.Count > 0) return string.Concat(selected.Order(StringComparer.Ordinal));
        var lead = Regex.Match(text, @"^(?:选择?)?([A-H])[,，]\s*因为");
        return lead.Success && allowed.Contains(lead.Groups[1].Value) ? lead.Groups[1].Value : text;
    }

    private static string NormalizeJudge(string text, IReadOnlyList<string> options)
    {
        string compact = Regex.Replace(text, @"[\s。．.!！]", "").ToUpperInvariant();
        Match label = Regex.Match(text.Trim(), @"^([A-Ha-h])\s*(?:[.．、:：)）].*)?$", RegexOptions.Singleline);
        if (label.Success)
        {
            string letter = label.Groups[1].Value.ToUpperInvariant();
            (string Letter, string Body) option = OptionBodies(options).FirstOrDefault(item => item.Letter == letter);
            if (option.Letter is not null) compact = Compact(option.Body);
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
