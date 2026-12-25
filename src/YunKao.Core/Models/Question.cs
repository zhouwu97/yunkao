using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YunKao.Core.Models;

public sealed class Question
{
    [JsonPropertyName("question_id")]
    public string QuestionId { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("options")]
    public List<string> Options { get; set; } = [];

    [JsonPropertyName("question_type")]
    public string QuestionType { get; set; } = "";

    [JsonPropertyName("answer")]
    public string Answer { get; set; } = "";

    [JsonPropertyName("diagram_svg")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DiagramSvg { get; set; }

    [JsonPropertyName("analysis")]
    public string Analysis { get; set; } = "";

    [JsonPropertyName("page_info")]
    public string PageInfo { get; set; } = "";

    [JsonPropertyName("marker")]
    public string Marker { get; set; } = "";

    [JsonPropertyName("answer_source")]
    public string AnswerSource { get; set; } = "dom";

    [JsonPropertyName("analysis_source")]
    public string AnalysisSource { get; set; } = "dom";

    [JsonPropertyName("answer_confidence")]
    public double? AnswerConfidence { get; set; }

    [JsonPropertyName("course")]
    public string Course { get; set; } = "";

    [JsonPropertyName("chapter")]
    public string Chapter { get; set; } = "";

    /// <summary>AI 作答的资料依据。null 表示没有查资料，或答案来自平台。</summary>
    [JsonPropertyName("evidence")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnswerEvidence? Evidence { get; set; }

    /// <summary>重新作答前的 AI 答案，供用户比较。</summary>
    [JsonPropertyName("previous_answer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousAnswer { get; set; }

    [JsonIgnore]
    public string BankContext { get; set; } = "";

    [JsonIgnore]
    public ResearchContext? Research { get; set; }

    /// <summary>模型因题目表述不严谨而留空后，允许它按教材通行理解补充假设再答一次。</summary>
    [JsonIgnore]
    public bool AllowAssumption { get; set; }

    [JsonIgnore]
    public bool HasAnswer => !AnswerPolicy.IsPlaceholder(Answer);

    [JsonIgnore]
    public bool MissingChoiceOptions => Options.Count < 2 && !Regex.IsMatch(QuestionType ?? "", "改错|纠错|辨析") &&
        Regex.IsMatch(QuestionType ?? "", "单选|多选|选择|不定项");

    /// <summary>可以重新作答的题。平台答案不在此列。</summary>
    [JsonIgnore]
    public bool CanRedoAnswer => HasAnswer && AnswerSource == "ai" && !MissingChoiceOptions;

    /// <param name="replaceAi">重新作答时替换旧的 AI 答案。平台答案在任何情况下都不会被覆盖。</param>
    public void ApplyAiResult(AiResult result, bool replaceAi = false)
    {
        if (AnswerPolicy.IsPlaceholder(result.Answer)) return;
        if (HasAnswer)
        {
            if (!replaceAi || AnswerSource != "ai") return;
            PreviousAnswer = Answer == result.Answer ? null : Answer;
            if (AnalysisSource == "ai") Analysis = "";
        }
        Answer = result.Answer;
        Evidence = result.Evidence;
        DiagramSvg = result.DiagramSvg;
        AnswerSource = "ai";
        AnswerConfidence = result.Confidence;
        if (AnswerPolicy.IsPlaceholder(Analysis) && !AnswerPolicy.IsPlaceholder(result.Analysis))
        {
            Analysis = result.Analysis;
            AnalysisSource = "ai";
        }
    }

    public Question Clone()
    {
        return new Question
        {
            QuestionId = QuestionId,
            Title = Title,
            Options = [.. Options],
            QuestionType = QuestionType,
            Answer = Answer,
            DiagramSvg = DiagramSvg,
            Analysis = Analysis,
            PageInfo = PageInfo,
            Marker = Marker,
            AnswerSource = AnswerSource,
            AnalysisSource = AnalysisSource,
            AnswerConfidence = AnswerConfidence,
            Course = Course,
            Chapter = Chapter,
            Evidence = Evidence,
            PreviousAnswer = PreviousAnswer,
        };
    }
}

// 也用于旧版快照。与 modules/answer_format.py 一样，只认整条占位语。
public static partial class AnswerPolicy
{
    [GeneratedRegex(@"[\s\u200b\ufeff()（）【】\[\]]")]
    private static partial Regex Decoration();

    [GeneratedRegex(@"^(?:(?:正确|参考|标准)?答案|解答|答|解|解析|证明|过程)?[:：]?(?:略|省略|略去|见解析|详见解析|暂无(?:答案)?|未知|未提供(?:答案)?|无(?:答案)?|待补充|未填写)$")]
    private static partial Regex Placeholder();

    public static bool IsPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (text.Contains("![img]<", StringComparison.Ordinal)) return false;
        string compact = Decoration().Replace(text, "").TrimEnd('。', '．', '.', '！', '!', '；', ';', '…');
        return compact.Length == 0 || Placeholder().IsMatch(compact);
    }
}

public static class QuestionKeyBuilder
{
    public static string Build(Question question)
    {
        ArgumentNullException.ThrowIfNull(question);
        string source;
        if (!string.IsNullOrWhiteSpace(question.QuestionId))
        {
            source = $"id|{question.QuestionId.Trim()}";
        }
        else
        {
            source = string.Join(
                "|",
                Normalize(question.Course),
                Normalize(question.Chapter),
                Normalize(question.QuestionType),
                Normalize(question.Title),
                string.Join("|", question.Options.Select(Normalize)));
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// 题目内容相同则相同，不看题号和章节。选项顺序也必须一致，答案字母才能直接沿用。
    /// 保留大小写和图片原文：N 与 n、MPa 与 mPa、不同的图都是不同的题。
    /// </summary>
    public static string BuildContent(Question question)
    {
        string title = CollapseSpaces(question.Title);
        if (title.Length == 0 || title == "未知题目") return "";
        return string.Join("\n", new[] { CourseName(question.Course), CollapseSpaces(question.QuestionType), title }
            .Concat(question.Options.Select(CollapseSpaces)));
    }

    /// <summary>平台把练习名当作课程名。去掉“_正考练习2”这类后缀，与 answer_format.course_name 一致。</summary>
    public static string CourseName(string? course)
    {
        string text = Regex.Replace(course ?? "", @"\s+", "");
        string name = Regex.Replace(text, @"[_\-—]+[^_\-—]*(?:练习|测试|测验|作业|试卷|模拟|自测|考试)[^_\-—]*$", "");
        return name.Length == 0 ? text : name;
    }

    private static string Normalize(string? value) => CollapseSpaces(value).ToUpperInvariant();

    internal static string CollapseSpaces(string? value)
        => string.Join(" ", (value ?? "").Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
