using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class ExportFilterTests
{
    private static readonly Question[] Questions =
    [
        new() { Title = "A", Chapter = " 第一章 ", QuestionType = "单选题" },
        new() { Title = "B", Chapter = "第一章", QuestionType = " 判断题 " },
        new() { Title = "C", Chapter = "第二章", QuestionType = "单选题" },
        new() { Title = "D", QuestionType = "判断题" },
        new() { Title = "E", Chapter = "第二章" },
    ];

    [Fact]
    public void Either_dimension_can_be_left_fully_selected()
    {
        var all = new ExportFilter(Questions.Length, ["第一章", "第二章", ""], ["单选题", "判断题", ""]);
        Assert.Equal(Questions, all.Apply(Questions));
        Assert.Equal(["A", "B"], (all with { Chapters = ["第一章"] }).Apply(Questions).Select(q => q.Title));
        Assert.Equal(["B", "D"], (all with { QuestionTypes = ["判断题"] }).Apply(Questions).Select(q => q.Title));
        Assert.Empty((all with { Chapters = [] }).Apply(Questions));
        Assert.Empty((all with { QuestionTypes = [] }).Apply(Questions));
    }

    [Fact]
    public void Type_counts_follow_chapters_and_snapshot_even_for_unchecked_types()
    {
        var filter = new ExportFilter(4, ["第二章", "第一章"], ["判断题"]);
        var counts = filter.CountByType(Questions);
        Assert.Equal(2, counts["单选题"]);
        Assert.Equal(1, counts["判断题"]);
        Assert.DoesNotContain("", counts.Keys);
        var second = filter with { Chapters = ["第二章"] };
        Assert.Equal(0, second.CountByType(Questions).GetValueOrDefault("判断题"));
        Assert.Empty(second.Apply(Questions));
        Assert.Empty((filter with { Chapters = [] }).CountByType(Questions));
        Assert.Equal(1, (filter with { Chapters = [""] }).CountByType(Questions)["判断题"]);
    }

    [Fact]
    public void Multi_select_intersects_dimensions_and_keeps_unlabelled_questions_distinct()
    {
        var filter = new ExportFilter(5, ["第二章", "第一章"], ["单选题", ""]);
        Assert.Equal(["A", "C", "E"], filter.Apply(Questions).Select(q => q.Title));
        Assert.Empty(new ExportFilter(5, ["第二章"], ["判断题"]).Apply(Questions));
        Assert.Equal("D", Assert.Single(new ExportFilter(5, [""], ["判断题"]).Apply(Questions)).Title);
    }

    [Fact]
    public async Task Filter_freezes_range_before_confirmation_but_keeps_answer_updates()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        foreach (var question in Questions) session.TryAddQuestion(id, question);
        var filter = new ExportFilter(session.SavedCount, ["第二章"], ["单选题"]);
        var later = new Question { Title = "F", Chapter = "第二章", QuestionType = "单选题" };
        session.TryAddQuestion(id, later);
        var wait = new TaskCompletionSource();
        var tasks = filter.SelectAnswerTasks(session.Questions, new Dictionary<Task, Question>
        {
            [wait.Task] = Questions[2],
            [new TaskCompletionSource().Task] = Questions[0],
            [new TaskCompletionSource().Task] = later,
        });
        Assert.Same(wait.Task, Assert.Single(tasks));
        var export = session.GetExportQuestionsAsync(id, Task.WhenAll(tasks), CancellationToken.None, filter);
        session.TryUpdateQuestion(id, Questions[2], q => q.Answer = "B");
        wait.SetResult();
        var selected = Assert.Single(await export);
        Assert.Equal("C", selected.Title);
        Assert.Equal("B", selected.Answer);
        Assert.Equal(6, (await session.GetExportQuestionsAsync(id, Task.CompletedTask, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Old_exports_remain_unfiltered_and_new_filters_survive_database_reopen()
    {
        string path = Path.Combine(Path.GetTempPath(), $"yunkao-filter-{Guid.NewGuid():N}.db");
        try
        {
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE exports (id INTEGER PRIMARY KEY, format TEXT, file_path TEXT,
                        question_count INTEGER, created_at TEXT, status TEXT);
                    INSERT INTO exports VALUES (1, 'PDF', 'old.pdf', 5, '2025-01-01', 'completed');
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var session = new ExtractionSession();
            Guid id = session.Start();
            foreach (var question in Questions) session.TryAddQuestion(id, question);
            await using (var store = new HistoryStore(path))
            {
                Assert.Null(Assert.Single(await store.GetExportsAsync()).Filter);
                await store.SaveSessionAsync(session, "课程");
                await store.SaveExportAsync(new ExportRecord(0, "MD", "filtered.md", 1, DateTimeOffset.Now,
                    "completed", id.ToString("N"), false, new ExportFilter(5, ["第一章"], ["判断题"])));
            }
            await using var reopened = new HistoryStore(path);
            var record = Assert.Single(await reopened.GetExportsAsync(search: "filtered.md"));
            var snapshot = await reopened.GetSessionSnapshotAsync(record.SessionId);
            Assert.NotNull(snapshot);
            Assert.NotNull(record.Filter);
            Assert.Equal("B", Assert.Single(record.Filter.Apply(snapshot.Questions)).Title);
        }
        finally { File.Delete(path); }
    }
}
