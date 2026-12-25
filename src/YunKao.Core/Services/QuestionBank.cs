using System.Text.RegularExpressions;
using YunKao.Core.Models;

namespace YunKao.Core.Services;

// 每批只索引一次平台原题。索引和检索结果均不写入历史记录。
public sealed class QuestionBank
{
    private sealed record Entry(string Course, string Chapter, HashSet<string> Terms, string Text);
    private readonly List<Entry> _entries = [];

    public QuestionBank(IEnumerable<Question> questions)
    {
        foreach (var q in questions)
        {
            if (!q.HasAnswer || q.AnswerSource != "dom" || q.MissingChoiceOptions
                || string.IsNullOrWhiteSpace(q.Title) || q.Title == "未知题目") continue;
            string analysis = q.AnalysisSource == "dom" && !AnswerPolicy.IsPlaceholder(q.Analysis) ? q.Analysis : "";
            string answer = AiAnswerFormatter.Normalize(q, q.Answer);
            if (!AiAnswerFormatter.IsValid(q, answer)) continue;
            if (Regex.IsMatch(q.QuestionType, "单选|多选|选择|不定项") && Regex.IsMatch(answer, "^[A-H]+$"))
            {
                // 直接给出原题选项内容，避免题库随机换序后把字母当成知识点。
                var selected = q.Options.Where(o => Regex.IsMatch(o, $@"^\s*[{answer}][.．、:：)）]")).ToList();
                if (selected.Count == answer.Length) answer = string.Join(" | ", selected);
            }
            string text = $"{q.QuestionType} {q.Title}\n{string.Join(" | ", q.Options)}\n平台答案：{answer}";
            if (text.Contains("![img]<") || text.Length > 800) continue;
            if (analysis.Length is > 0 and <= 400 && !analysis.Contains("![img]<")) text += $"\n平台解析：{analysis}";
            _entries.Add(new(QuestionKeyBuilder.CourseName(q.Course), q.Chapter.Trim(), Terms(q.Title), text));
        }
    }

    internal static HashSet<string> Terms(string title)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(Regex.Replace(title, @"!\[img\]<[^>]*>", " "), @"[\u3400-\u9fff]+|[A-Za-z0-9]+"))
        {
            string word = match.Value;
            if (word[0] < 128) terms.Add(word);
            else for (int i = 1; i < word.Length; i++) terms.Add(word.Substring(i - 1, 2));
        }
        terms.ExceptWith(["下列", "以下", "正确", "错误", "的是", "说法", "关于", "哪些", "选项"]);
        return terms;
    }

    public string Find(Question q)
    {
        var terms = Terms(q.Title);
        string course = QuestionKeyBuilder.CourseName(q.Course), chapter = q.Chapter.Trim();
        var matches = from entry in _entries
                      where entry.Course == course
                      let sameChapter = chapter.Length > 0 && entry.Chapter == chapter
                      let overlap = terms.Count(entry.Terms.Contains)
                      let score = 2.0 * overlap / Math.Max(1, terms.Count + entry.Terms.Count)
                      where overlap >= 1 && score >= (course.Length > 0 || sameChapter ? 0.18 : 0.75)
                      orderby score + (sameChapter ? 0.15 : 0) descending
                      select entry.Text;
        return string.Join("\n\n", matches.Distinct().Take(3));
    }
}
