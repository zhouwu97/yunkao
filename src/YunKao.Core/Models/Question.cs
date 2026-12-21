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

    [JsonIgnore]
    public bool HasAnswer => !AnswerPolicy.IsPlaceholder(Answer);

    [JsonIgnore]
    public bool MissingChoiceOptions => Options.Count < 2 &&
        Regex.IsMatch(QuestionType ?? "", "单选|多选|选择|不定项");

    public void ApplyAiResult(AiResult result)
    {
        if (HasAnswer || AnswerPolicy.IsPlaceholder(result.Answer)) return;
        Answer = result.Answer;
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

    private static string Normalize(string? value)
    {
        return string.Join(" ", (value ?? "").Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Trim()
            .ToUpperInvariant();
    }
}
