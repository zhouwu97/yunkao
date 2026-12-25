namespace YunKao.Core.Models;

// 任务按提取顺序追加题目。打开筛选框时固定范围，重新导出时仍可读取后来补全的答案。
public sealed record ExportFilter(int SourceCount, string[] Chapters, string[] QuestionTypes)
{
    public int? SelectedCount { get; init; }

    public static string ChapterOf(Question question) => question.Chapter?.Trim() ?? "";
    public static string TypeOf(Question question) => question.QuestionType?.Trim() ?? "";

    private IEnumerable<Question> InSelectedChapters(IEnumerable<Question> questions)
    {
        var chapters = Chapters.ToHashSet();
        return questions.Take(SourceCount).Where(q => chapters.Contains(ChapterOf(q)));
    }

    // 题型栏统计所有候选题型，保留未勾选项的可选题数。
    public Dictionary<string, int> CountByType(IEnumerable<Question> questions) =>
        InSelectedChapters(questions).CountBy(TypeOf).ToDictionary();

    public Question[] Apply(IEnumerable<Question> questions) =>
        InSelectedChapters(questions).Where(q => QuestionTypes.Contains(TypeOf(q))).ToArray();

    public HashSet<Task> SelectAnswerTasks(IEnumerable<Question> questions, IReadOnlyDictionary<Task, Question> pending)
    {
        var selected = Apply(questions).Select(QuestionKeyBuilder.Build).ToHashSet();
        return pending.Where(pair => selected.Contains(QuestionKeyBuilder.Build(pair.Value)))
            .Select(pair => pair.Key).ToHashSet();
    }
}
