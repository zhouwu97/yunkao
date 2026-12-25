using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class HistoryStoreTests
{
    [Fact]
    public async Task Reading_while_the_database_is_locked_does_not_block_the_caller()
    {
        string path = Path.Combine(Path.GetTempPath(), $"yunkao-lock-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new HistoryStore(path);
            await store.InitializeAsync();
            await using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE";
            await command.ExecuteNonQueryAsync();
            Task<IReadOnlyList<ExportRecord>> read = store.GetExportsAsync(limit: 1);
            Assert.False(read.IsCompleted);
            command.CommandText = "ROLLBACK";
            await command.ExecuteNonQueryAsync();
            Assert.Empty(await read);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Queued_saves_keep_the_last_question_and_completion_state()
    {
        string path = Path.Combine(Path.GetTempPath(), $"yunkao-turns-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new HistoryStore(path);
            await store.InitializeAsync();
            var session = new ExtractionSession();
            Guid id = session.Start(total: 32);
            var writes = new List<Task>();
            for (int n = 1; n <= 32; n++)
            {
                session.TryAddQuestion(id, new Question { Title = $"题目 {n}", Chapter = "第一章" });
                writes.Add(store.SaveSessionAsync(session, "测试"));
            }
            session.Complete();
            writes.Add(store.SaveSessionAsync(session, "测试"));
            await Task.WhenAll(writes);
            var saved = await store.GetSessionSnapshotAsync(id.ToString("N"));
            Assert.NotNull(saved);
            Assert.Equal(32, saved.Questions.Count);
            Assert.Equal("题目 32", saved.Questions[^1].Title);
            Assert.Equal("Completed", saved.Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Search_pages_through_tied_timestamps_and_treats_wildcards_as_text()
    {
        string path = Path.Combine(Path.GetTempPath(), $"yunkao-search-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new HistoryStore(path);
            var time = DateTimeOffset.UtcNow;
            foreach (string course in new[] { "练习_100%A", "其他", "练习_100%B" })
            {
                var session = new ExtractionSession();
                session.Start(sourceUrl: "https://example.org/" + course);
                var snapshot = session.Snapshot(course) with { StartedAt = time };
                await store.SaveSessionSnapshotAsync(snapshot);
                await store.SaveExportAsync(new ExportRecord(0, "MD", course + ".md", 1, time, "completed"));
            }
            var first = Assert.Single(await store.GetSessionsAsync(limit: 1, search: " _100% "));
            var second = Assert.Single(await store.GetSessionsAsync(first.StartedAt, 1, search: "_100%", beforeId: first.Id));
            Assert.Equal("练习_100%B", first.Course);
            Assert.Equal("练习_100%A", second.Course);
            Assert.Empty(await store.GetSessionsAsync(second.StartedAt, search: "_100%", beforeId: second.Id));
            Assert.Equal(3, (await store.GetSessionsAsync(search: "EXAMPLE.ORG")).Count);

            var latest = Assert.Single(await store.GetExportsAsync(limit: 1, search: "_100%"));
            var earlier = Assert.Single(await store.GetExportsAsync(latest.CreatedAt, 1, search: "_100%", beforeId: latest.Id));
            Assert.NotEqual(latest.FilePath, earlier.FilePath);
            Assert.Equal(3, (await store.GetExportsAsync(search: "Markdown")).Count);
            Assert.Empty(await store.GetExportsAsync(search: "找不到的文件"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Persists_session_and_export_records_in_sqlite()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new HistoryStore(Path.Combine(root, "yunkao.db"));
            var session = new ExtractionSession();
            Guid id = session.Start(sourceUrl: "https://www.cctrcloud.net/practice/demo");
            session.TryAddQuestion(id, new Question { Title = "测试题" });
            session.TryAddQuestion(id, new Question { Title = "测试题" });
            session.Complete();
            await store.SaveSessionAsync(session, "测试课程");
            await store.SaveExportAsync(new ExportRecord(
                0, "MD", "test.md", 1, DateTimeOffset.UtcNow, "completed", id.ToString("N"), IncludeAnswers: false));

            ExtractionSessionRecord savedSession = Assert.Single(await store.GetSessionsAsync());
            Assert.Equal("https://www.cctrcloud.net/practice/demo", savedSession.SourceUrl);
            Assert.Equal(1, savedSession.DuplicateCount);
            Assert.NotNull(savedSession.CompletedAt);
            ExportRecord export = Assert.Single(await store.GetExportsAsync());
            Assert.Equal(id.ToString("N"), export.SessionId);
            Assert.False(export.IncludeAnswers);
            Assert.NotNull(await store.GetSessionSnapshotAsync(id.ToString("N")));
            await store.DeleteExportAsync(export.Id);
            Assert.Empty(await store.GetExportsAsync());
            await store.DeleteSessionAsync(id.ToString("N"));
            Assert.Null(await store.GetSessionSnapshotAsync(id.ToString("N")));
            await store.DisposeAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Diagnostic_log_redacts_sensitive_fields()
    {
        Assert.DoesNotContain("secret", DiagnosticLog.Sanitize("api_key=secret Authorization=Bearer secret"));
        Assert.Contains("[REDACTED]", DiagnosticLog.Sanitize("password=secret"));
    }

    [Theory]
    [InlineData("{\"password\":\"hidden value\",\"api_key\":\"hidden-key\"}")]
    [InlineData("https://www.cctrcloud.net/?access_token=hidden-token&refresh_token=hidden-refresh")]
    [InlineData("Authorization: Bearer hidden-token")]
    [InlineData("Cookie: SESSION=hidden-session; other=hidden-cookie")]
    public void Diagnostic_redaction_covers_json_query_strings_and_headers(string message)
    {
        string sanitized = DiagnosticLog.Sanitize(message);
        Assert.DoesNotContain("hidden", sanitized);
        Assert.Contains("[REDACTED]", sanitized);
    }

    [Fact]
    public async Task Concurrent_session_saves_upsert_one_row()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-history-upsert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var store = new HistoryStore(Path.Combine(root, "yunkao.db"));
            var session = new ExtractionSession();
            Guid id = session.Start();
            session.TryAddQuestion(id, new Question { Title = "并发题" });

            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.SaveSessionAsync(session, "并发课程")));

            Assert.Single(await store.GetSessionsAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Persists_interrupted_session_position_for_resume()
    {
        string root = Path.Combine(Path.GetTempPath(), "yunkao-history-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string databasePath = Path.Combine(root, "yunkao.db");
        try
        {
            var session = new ExtractionSession();
            Guid id = session.Start();
            session.TryAddQuestion(id, new Question { Title = "第一题", Marker = "marker-1" });
            session.SetProgress(1, 10, "marker-1");

            await using (var store = new HistoryStore(databasePath))
            {
                await store.SaveSessionAsync(session, "恢复课程");
            }

            await using var restartedStore = new HistoryStore(databasePath);
            ExtractionSessionSnapshot snapshot = Assert.Single(await restartedStore.GetInterruptedSessionsAsync());
            Assert.Equal(1, snapshot.Current);
            Assert.Equal(10, snapshot.Total);
            Assert.Equal("marker-1", snapshot.LastQuestionMarker);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Restored_session_starts_paused_without_advancing()
    {
        var source = new ExtractionSession();
        Guid id = source.Start();
        source.TryAddQuestion(id, new Question { Title = "恢复题", Marker = "marker-1" });
        source.SetProgress(1, 10, "marker-1");
        ExtractionSessionSnapshot snapshot = source.Snapshot("恢复课程");

        var restored = new ExtractionSession();
        Assert.True(restored.Restore(snapshot));
        Assert.Equal(ExtractionStatus.Paused, restored.Status);
        Assert.Equal(1, restored.SavedCount);
        Assert.Equal(1, restored.Current);
        Assert.Equal("marker-1", restored.LastQuestionMarker);
    }
}
