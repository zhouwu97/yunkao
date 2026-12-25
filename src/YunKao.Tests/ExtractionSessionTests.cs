using YunKao.Core.Models;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class ExtractionSessionTests
{
    [Theory]
    [InlineData(ExtractionSpeed.Fast, 0, 0)]
    [InlineData(ExtractionSpeed.Standard, 0, 450)]
    [InlineData(ExtractionSpeed.Standard, 250, 200)]
    [InlineData(ExtractionSpeed.Standard, 800, 0)]
    [InlineData(ExtractionSpeed.Slow, 0, 1000)]
    [InlineData(ExtractionSpeed.Slow, 850, 150)]
    [InlineData(ExtractionSpeed.Slow, 1200, 0)]
    public void Speed_only_waits_for_the_remaining_reading_time(ExtractionSpeed speed, int elapsed, int delay)
        => Assert.Equal(delay, ExtractionTiming.RemainingDelayMs(speed, elapsed));

    [Theory]
    [InlineData("", false)]
    [InlineData(" ( 略 ) 。", false)]
    [InlineData("【参考答案】：略…", false)]
    [InlineData("暂无答案", false)]
    [InlineData("见解析", false)]
    [InlineData("0", true)]
    [InlineData("解题策略", true)]
    [InlineData("忽略阻力，得 x = 2，过程略。", true)]
    [InlineData("![img]<data:image/png;base64,AA==>", true)]
    public void Only_whole_placeholders_are_missing(string value, bool hasAnswer)
        => Assert.Equal(hasAnswer, new Question { Answer = value }.HasAnswer);

    [Fact]
    public void Backfill_handles_restored_placeholders_and_preserves_existing_answers_and_analysis()
    {
        var session = new ExtractionSession();
        var snapshot = CreateSnapshot("history", "已保存") with
        {
            Questions = [
                new Question { QuestionId = "1", Answer = "答案：略。", Analysis = "原解析" },
                new Question { QuestionId = "2", Answer = "A" },
                new Question { QuestionId = "3", Analysis = "略" },
            ],
        };
        Assert.True(session.Restore(snapshot));
        var id = session.SessionId;
        Assert.Empty(session.BeginAiBackfill(Guid.NewGuid()));
        var batch = session.BeginAiBackfill(id);
        Assert.Equal(["1", "3"], batch.Select(q => q.QuestionId));
        Assert.Empty(session.BeginAiBackfill(id));
        Assert.Equal(2, session.AiPending);
        Assert.Equal(ExtractionStatus.Completing, session.Status);
        var result = new AiResult { Answer = "2", Analysis = "计算过程", Confidence = 0.9 };
        foreach (var question in batch)
        {
            Assert.True(session.TryUpdateQuestion(id, question, q => q.ApplyAiResult(result)));
            Assert.True(session.CompleteAiTask(id, true));
        }
        Assert.Equal(ExtractionStatus.Paused, session.Status);
        Assert.Equal(0, session.AiPending);
        Assert.Equal("原解析", session.Questions[0].Analysis);
        Assert.Equal("dom", session.Questions[0].AnalysisSource);
        Assert.Equal("ai", session.Questions[0].AnswerSource);
        Assert.Equal("A", session.Questions[1].Answer);
        Assert.Equal("计算过程", session.Questions[2].Analysis);
        Assert.Equal("ai", session.Questions[2].AnalysisSource);
        Assert.Equal(0.9, session.Questions[2].AnswerConfidence);
        Assert.Empty(session.BeginAiBackfill(id));
        Assert.True(session.ResumeRestored());
    }

    [Fact]
    public void Backfill_can_retry_failures_and_stop_without_reviving_late_callbacks()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        var q = new Question { Title = "待补全", Answer = "略" };
        session.TryAddQuestion(id, q);
        Assert.Empty(session.BeginAiBackfill(id));
        session.Complete();
        Assert.Single(session.BeginAiBackfill(id));
        session.CompleteAiTask(id, false);
        Assert.Equal(ExtractionStatus.Completed, session.Status);
        Assert.Equal(1, session.AiFailedCount);
        Assert.Single(session.BeginAiBackfill(id));
        Assert.True(session.Stop());
        Assert.False(session.TryUpdateQuestion(id, q, x => x.Answer = "迟到的答案"));
        Assert.Equal(0, session.AiPending);
        Assert.Equal("略", session.Questions[0].Answer);
    }

    [Fact]
    public async Task Practice_end_pauses_and_next_practice_appends_to_the_same_export()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        var first = new Question { QuestionId = "a", Chapter = "第一章" };
        session.TrySetProgress(id, 1, 1);
        Assert.True(session.TryAddQuestion(id, first));
        Assert.True(session.IncrementAiPending(id));

        Assert.True(session.TryPauseAtPracticeEnd());
        Assert.True(session.IsPausedAtPracticeEnd);
        Assert.Equal("Paused", session.Snapshot().Status);
        Assert.Null(session.EndedAt);
        Assert.True(session.TryUpdateQuestion(id, first, q => q.Answer = "A"));
        Assert.True(session.CompleteAiTask(id, true));
        Assert.Equal(ExtractionStatus.Paused, session.Status);
        var partial = await session.GetExportQuestionsAsync(id, Task.CompletedTask, CancellationToken.None);
        Assert.Equal("A", Assert.Single(partial).Answer);

        Assert.True(session.Resume());
        Assert.False(session.IsPausedAtPracticeEnd);
        Assert.Equal(id, session.SessionId);
        session.TrySetProgress(id, 0, 0);
        Assert.False(session.TryPauseAtPracticeEnd());
        session.TrySetProgress(id, 1, 2);
        Assert.False(session.TryAddQuestion(id, first));
        Assert.False(session.TryPauseAtPracticeEnd());
        session.TrySetProgress(id, 2, 2);
        Assert.True(session.TryAddQuestion(id, new Question { QuestionId = "b", Chapter = "第二章" }));
        Assert.True(session.TryPauseAtPracticeEnd());
        var combined = await session.GetExportQuestionsAsync(id, Task.CompletedTask, CancellationToken.None);
        Assert.Equal(["第一章", "第二章"], combined.Select(q => q.Chapter));
        Assert.Equal(1, session.DuplicateCount);
    }

    [Fact]
    public void Browser_end_without_a_total_waits_for_user_to_finish_even_with_ai_pending()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { Title = "末题" });
        session.IncrementAiPending(id);
        Assert.True(session.TryPauseAtPracticeEnd(browserReportedEnd: true));
        Assert.Equal(ExtractionStatus.Paused, session.Status);
        Assert.True(session.IsPausedAtPracticeEnd);
        Assert.True(session.Complete());
        Assert.Equal(ExtractionStatus.Completing, session.Status);
        Assert.False(session.IsPausedAtPracticeEnd);
        Assert.True(session.CompleteAiTask(id, true));
        Assert.Equal(ExtractionStatus.Completed, session.Status);
        Assert.NotNull(session.EndedAt);
    }

    [Fact]
    public void Reading_a_saved_question_again_corrects_its_platform_answer()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { QuestionId = "1", QuestionType = "判断改错", Title = "命题", Answer = "对" });
        session.TryAddQuestion(id, new Question { QuestionId = "2", QuestionType = "名词解释", Title = "相" });
        session.TryUpdateQuestion(id, new Question { QuestionId = "2" }, q => q.ApplyAiResult(new AiResult { Answer = "推测", Analysis = "推测" }));

        Assert.False(session.TryAddQuestion(id, new Question { QuestionId = "1", Title = "命题", Answer = "不对。应为乙" }));
        Assert.False(session.TryAddQuestion(id, new Question { QuestionId = "2", Title = "相" }));
        Assert.Equal(["不对。应为乙", "推测"], session.Questions.Select(q => q.Answer));
        Assert.Equal(1, session.RefreshedCount);

        Assert.False(session.TryAddQuestion(id, new Question { QuestionId = "2", Title = "相", Answer = "平台答案" }));
        Assert.Equal("dom", session.Questions[1].AnswerSource);
        Assert.Equal(0, session.AiProgress.Filled);
    }

    [Fact]
    public void Repeated_question_reuses_the_platform_answer_across_practices()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        Question Make(string key, string course, string answer = "", string title = "固溶强化") => new()
            { QuestionId = key, Course = course, QuestionType = "名词解释", Title = title, Answer = answer };
        var target = Make("3", "材科基A_正考练习2");
        session.TryAddQuestion(id, Make("1", "材科基A_正考练习1", "平台答案"));
        session.TryAddQuestion(id, Make("2", "通信原理_正考练习1", "其他课程"));
        session.TryAddQuestion(id, target);
        session.TryAddQuestion(id, Make("4", "材科基A_正考练习2", title: "回复"));

        Assert.True(session.TryReuseAnswer(id, target));
        Assert.Equal("平台答案", session.Questions[2].Answer);
        Assert.Equal("dom", session.Questions[2].AnswerSource);
        Assert.False(session.TryReuseAnswer(id, session.Questions[3]));
        Assert.Equal(1, session.AiProgress.Missing);
    }

    [Fact]
    public void ContinueStopped_preserves_questions_progress_and_deduplication()
    {
        var session = new ExtractionSession();
        Guid id = session.Start(total: 3, sourceUrl: "https://www.cctrcloud.net/practice/1");
        var first = new Question { QuestionId = "saved", Title = "已保存题目" };
        Assert.True(session.TryAddQuestion(id, first));
        session.SetProgress(1, 3);
        session.Stop();

        Assert.True(session.ContinueStopped());

        Assert.Equal(id, session.SessionId);
        Assert.Null(session.EndedAt);
        Assert.Equal(1, session.Current);
        Assert.Equal(3, session.Total);
        Assert.Equal("https://www.cctrcloud.net/practice/1", session.SourceUrl);
        Assert.False(session.TryAddQuestion(id, first));
        Assert.True(session.TryAddQuestion(id, new Question { QuestionId = "next", Title = "下一题" }));
        Assert.Equal(2, session.SavedCount);
        Assert.Equal(1, session.DuplicateCount);
    }

    [Fact]
    public void ContinueStopped_cannot_revive_a_cleared_or_empty_session()
    {
        var session = new ExtractionSession();
        Assert.False(session.ContinueStopped());
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { Title = "旧题目" });
        session.Clear();
        Assert.False(session.ContinueStopped());
        Assert.False(session.TryAddQuestion(id, new Question { Title = "旧回调" }));
    }

    [Theory]
    [InlineData(ExtractionStatus.Running)]
    [InlineData(ExtractionStatus.Paused)]
    [InlineData(ExtractionStatus.Completed)]
    [InlineData(ExtractionStatus.Error)]
    public void ContinueStopped_does_not_replace_another_lifecycle(ExtractionStatus status)
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { Title = "保留题目" });
        if (status == ExtractionStatus.Paused) session.Pause();
        if (status == ExtractionStatus.Completed) session.Complete();
        if (status == ExtractionStatus.Error) session.Fail();
        Assert.False(session.ContinueStopped());
        Assert.Equal(status, session.Status);
        Assert.Single(session.Questions);
    }
    [Fact]
    public void A_new_question_is_saved_once_and_old_session_is_rejected()
    {
        var session = new ExtractionSession();
        Guid sessionId = session.Start();
        var question = new Question
        {
            QuestionId = "q-1",
            Title = "同一题",
            Options = ["A. 甲", "B. 乙"],
        };

        Assert.True(session.TryAddQuestion(sessionId, question));
        Assert.False(session.TryAddQuestion(sessionId, question));
        Assert.Single(session.Questions);

        session.Stop();
        Assert.False(session.TryAddQuestion(sessionId, question));
    }

    [Fact]
    public void Completion_waits_for_pending_ai_tasks()
    {
        var session = new ExtractionSession();
        Guid sessionId = session.Start(total: 1);
        Assert.True(session.IncrementAiPending(sessionId));

        Assert.True(session.Complete());
        Assert.Equal(ExtractionStatus.Completing, session.Status);

        Assert.True(session.DecrementAiPending(sessionId));
        Assert.Equal(ExtractionStatus.Completed, session.Status);
    }

    [Fact]
    public void Stale_ai_callback_cannot_mutate_a_restarted_session()
    {
        var session = new ExtractionSession();
        Guid oldSessionId = session.Start(total: 1);
        Assert.True(session.IncrementAiPending(oldSessionId));

        Guid newSessionId = session.Start(total: 2);
        Assert.True(session.IncrementAiPending(newSessionId));

        Assert.False(session.DecrementAiPending(oldSessionId));
        Assert.Equal(1, session.AiPending);
        Assert.Equal(ExtractionStatus.Running, session.Status);
        Assert.False(session.TrySetProgress(oldSessionId, 1, 1));
        Assert.Equal(0, session.Current);
    }

    [Fact]
    public void Clearing_questions_invalidates_inflight_callbacks()
    {
        var session = new ExtractionSession();
        Guid oldSessionId = session.Start();
        session.TryAddQuestion(oldSessionId, new Question { Title = "待清空题目" });
        session.IncrementAiPending(oldSessionId);

        session.Clear();

        Assert.Equal(ExtractionStatus.Idle, session.Status);
        Assert.Equal(0, session.SavedCount);
        Assert.Equal(0, session.AiPending);
        Assert.False(session.TryAddQuestion(oldSessionId, new Question { Title = "旧回调题目" }));
        Assert.False(session.DecrementAiPending(oldSessionId));
    }

    [Fact]
    public async Task Export_waits_for_the_six_pending_answers_in_a_paused_ten_question_task()
    {
        var session = new ExtractionSession();
        Guid id = session.Start(total: 22);
        var items = Enumerable.Range(1, 10).Select(n =>
            new Question { QuestionId = n.ToString(), Answer = n <= 4 ? "已有" : "", Analysis = n <= 4 ? "" : "略" }).ToArray();
        foreach (var item in items) session.TryAddQuestion(id, item);
        session.Pause();
        var requests = items.Skip(4).Select(_ => new TaskCompletionSource()).ToArray();
        var export = session.GetExportQuestionsAsync(id, Task.WhenAll(requests.Select(t => t.Task)), CancellationToken.None);
        for (int i = 5; i >= 0; i--)
        {
            Assert.False(export.IsCompleted);
            session.TryUpdateQuestion(id, items[i + 4], q =>
                q.ApplyAiResult(new AiResult { Answer = "补答", Analysis = "已解析" }));
            requests[i].SetResult();
        }
        var result = await export;
        Assert.Equal(10, result.Count);
        Assert.All(result, q => Assert.True(q.HasAnswer));
        Assert.Equal(6, result.Count(q => q.AnswerSource == "ai" && q.Analysis == "已解析"));
    }

    [Fact]
    public async Task Export_keeps_the_clicked_range_while_extraction_continues_and_does_not_mutate_history()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { QuestionId = "1", Answer = "对" });
        var pending = new TaskCompletionSource();
        var export = session.GetExportQuestionsAsync(id, pending.Task, CancellationToken.None);
        session.TryAddQuestion(id, new Question { QuestionId = "2" });
        pending.SetResult();
        Assert.Single(await export).Answer = "改写";
        Assert.Equal("对", session.Questions[0].Answer);
    }

    [Fact]
    public async Task Cancelled_export_or_task_change_never_exports_a_different_session()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { QuestionId = "1" });
        var pending = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();
        var cancelled = session.GetExportQuestionsAsync(id, pending.Task, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(pending.Task.IsCompleted);
        var switched = session.GetExportQuestionsAsync(id, pending.Task, CancellationToken.None);
        session.Clear();
        pending.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switched);
    }

    [Fact]
    public void Questions_property_returns_an_export_safe_snapshot()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.TryAddQuestion(id, new Question { Title = "原始题目", Options = ["A. 原始选项"] });

        Question snapshotQuestion = Assert.Single(session.Questions);
        snapshotQuestion.Title = "已污染的快照";
        snapshotQuestion.Options[0] = "A. 已污染的选项";

        Question storedQuestion = Assert.Single(session.Questions);
        Assert.Equal("原始题目", storedQuestion.Title);
        Assert.Equal("A. 原始选项", storedQuestion.Options[0]);
    }

    [Fact]
    public void Failed_ai_task_is_counted_before_session_completes()
    {
        var session = new ExtractionSession();
        Guid id = session.Start();
        session.IncrementAiPending(id);
        session.Complete();

        Assert.True(session.CompleteAiTask(id, succeeded: false));

        Assert.Equal(ExtractionStatus.Completed, session.Status);
        Assert.Equal(1, session.AiFailedCount);
        Assert.NotNull(session.EndedAt);
    }

    [Fact]
    public void Restore_does_not_overwrite_a_running_session()
    {
        var session = new ExtractionSession();
        Guid runningId = session.Start();
        session.TryAddQuestion(runningId, new Question { QuestionId = "running-q", Title = "当前任务" });
        var snapshot = CreateSnapshot("history-q", "历史任务");

        Assert.False(session.Restore(snapshot));
        Assert.Equal(runningId, session.SessionId);
        Assert.Equal(ExtractionStatus.Running, session.Status);
        Assert.Equal("当前任务", Assert.Single(session.Questions).Title);
    }

    [Fact]
    public void Restore_does_not_overwrite_a_paused_or_completing_session()
    {
        var session = new ExtractionSession();
        Guid currentId = session.Start(total: 2);
        session.TryAddQuestion(currentId, new Question { QuestionId = "current-q", Title = "当前题目" });
        var snapshot = CreateSnapshot("history-q", "历史题目");

        Assert.True(session.Pause());
        Assert.False(session.Restore(snapshot));
        Assert.Equal(currentId, session.SessionId);
        Assert.Equal(ExtractionStatus.Paused, session.Status);

        Assert.True(session.Resume());
        session.IncrementAiPending(currentId);
        Assert.True(session.Complete());
        Assert.Equal(ExtractionStatus.Completing, session.Status);
        Assert.False(session.Restore(snapshot));
        Assert.Equal(currentId, session.SessionId);
        Assert.Equal(ExtractionStatus.Completing, session.Status);
    }

    [Fact]
    public void Stopping_before_restore_invalidates_old_ai_callbacks()
    {
        var session = new ExtractionSession();
        Guid oldId = session.Start();
        session.TryAddQuestion(oldId, new Question { QuestionId = "old-q", Title = "旧题目" });
        session.IncrementAiPending(oldId);
        var snapshot = CreateSnapshot("history-q", "历史题目");

        Assert.True(session.Stop());
        Assert.False(session.CompleteAiTask(oldId, succeeded: false));
        Assert.True(session.Restore(snapshot));
        Assert.Equal(ExtractionStatus.Paused, session.Status);
        Assert.Equal(0, session.AiPending);
    }

    [Fact]
    public void Restore_and_ResumeRestored_maintains_consistent_session_id_and_rejects_old_callbacks()
    {
        var session = new ExtractionSession();
        Guid oldId = session.Start();
        session.TryAddQuestion(oldId, new Question { QuestionId = "q-old", Title = "旧题目" });

        Guid restoredId = Guid.NewGuid();
        var snapshot = new ExtractionSessionSnapshot(
            restoredId.ToString("N"),
            DateTimeOffset.Now.AddHours(-1),
            "paused",
            2,
            0,
            "测试课程",
            [new Question { QuestionId = "q-hist-1", Title = "历史题1" }, new Question { QuestionId = "q-hist-2", Title = "历史题2" }],
            Current: 2,
            Total: 10,
            LastQuestionMarker: "marker-2",
            SourceUrl: "https://www.cctrcloud.net/practice/1");

        Assert.True(session.Stop());
        Assert.True(session.Restore(snapshot));
        Assert.Equal(ExtractionStatus.Paused, session.Status);
        Assert.Equal(2, session.SavedCount);
        Assert.Equal(restoredId, session.SessionId);

        // Old callbacks must be rejected
        Assert.False(session.TryAddQuestion(oldId, new Question { QuestionId = "q-old-late", Title = "旧回调" }));

        // Resume restored session
        Assert.True(session.ResumeRestored());
        Assert.Equal(ExtractionStatus.Running, session.Status);
        Assert.Equal(restoredId, session.SessionId);

        // New questions under restoredId are accepted
        Assert.True(session.TryAddQuestion(restoredId, new Question { QuestionId = "q-new", Title = "新题" }));
        Assert.Equal(3, session.SavedCount);
    }

    private static ExtractionSessionSnapshot CreateSnapshot(string questionId, string title)
    {
        return new ExtractionSessionSnapshot(
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow.AddHours(-1),
            "paused",
            1,
            0,
            "测试课程",
            [new Question { QuestionId = questionId, Title = title }]);
    }
}
