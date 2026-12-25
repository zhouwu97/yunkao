using YunKao.Core.Models;
using YunKao.Core.Presentation;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class AiPresentationTests
{
    private readonly AppSettings _settings = new() { AiEnabled = true, AiKeySaved = true };
    private readonly ExtractionSession _session = new();
    private AiPresentation Display => AiPresentation.From(_settings, _session.AiProgress);
    private AiBackfillPresentation Backfill => AiBackfillPresentation.From(_session.AiProgress, _session.Status, false);

    [Fact]
    public async Task Manual_backfill_retries_only_missing_answers_and_returns_to_the_end_of_practice()
    {
        _settings.AiEnabled = false;
        var id = _session.Start();
        _session.TryAddQuestion(id, new Question { QuestionId = "1", Answer = "原答案" });
        _session.TryAddQuestion(id, new Question { QuestionId = "2", Answer = "略" });
        _session.TryAddQuestion(id, new Question { QuestionId = "3" });
        _session.TryAddQuestion(id, new Question { QuestionId = "4", QuestionType = "单选题", Options = ["A. 甲"] });
        Assert.False(Backfill.Enabled);
        _session.TryPauseAtPracticeEnd(browserReportedEnd: true);
        Assert.True(Backfill.Enabled);
        Assert.Contains("2 题", Backfill.Label);
        Assert.Contains("1 题选项不完整", Backfill.Hint);
        Assert.False(AiBackfillPresentation.From(_session.AiProgress, _session.Status, busy: true).Enabled);
        Assert.Empty(_session.BeginAiBackfill(id, confirmedCount: 3));
        var pending = _session.BeginAiBackfill(id, confirmedCount: 2);
        Assert.Equal(["2", "3"], pending.Select(q => q.QuestionId));
        Assert.False(Backfill.Enabled);
        _session.TryUpdateQuestion(id, pending[0], q => q.ApplyAiResult(new AiResult { Answer = "补答" }));
        _session.CompleteAiTask(id, true);
        Assert.Contains("剩 1 题", Backfill.Label);
        var reason = AiBackfillPresentation.FailureMessage(new AiHttpException(429, "private details"));
        _session.CompleteAiTask(id, false, reason);
        Assert.True(_session.IsPausedAtPracticeEnd);
        Assert.Contains("重试补答 · 1 题", Backfill.Label);
        Assert.Contains("请求受限", Backfill.Hint);
        Assert.DoesNotContain("private details", Backfill.Hint);

        var retry = Assert.Single(_session.BeginAiBackfill(id, confirmedCount: 1));
        Assert.Equal("3", retry.QuestionId);
        Assert.DoesNotContain("请求受限", Backfill.Hint);
        var completion = new TaskCompletionSource();
        var export = _session.GetExportQuestionsAsync(id, completion.Task, CancellationToken.None);
        Assert.False(export.IsCompleted);
        _session.TryUpdateQuestion(id, retry, q => q.ApplyAiResult(new AiResult { Answer = "重试成功" }));
        _session.CompleteAiTask(id, true);
        completion.SetResult();
        Assert.Equal(["原答案", "补答", "重试成功", ""], (await export).Select(q => q.Answer));
        Assert.True(_session.IsPausedAtPracticeEnd);
        Assert.False(Backfill.ShowButton);
        Assert.Contains("重新提取", Backfill.Hint);
    }

    [Theory]
    [InlineData(401, "API Key")]
    [InlineData(403, "模型权限")]
    [InlineData(404, "模型名")]
    [InlineData(502, "HTTP 502")]
    public void Errors_show_a_safe_action_in_the_export_area(int status, string expected)
    {
        var message = AiBackfillPresentation.FailureMessage(new AiHttpException(status, "private details"));
        Assert.Contains(expected, message);
        Assert.DoesNotContain("private details", message);
    }

    [Fact]
    public void Switch_is_visible_even_when_no_request_was_needed()
    {
        Assert.Equal("已启用", Display.Status);
        var id = _session.Start(3);
        foreach (string answer in new[] { "对", "对", "错" })
            _session.TryAddQuestion(id, new Question { QuestionId = Guid.NewGuid().ToString(), Answer = answer });
        _session.Complete();
        Assert.Equal(new AiPresentation("已启用", "3 题均有答案，无需补全"), Display);
        _settings.AiEnabled = false;
        Assert.Equal("自动补全已关闭", Display.Status);
        _settings.AiEnabled = true;
        Assert.Equal("已启用", Display.Status);
    }

    [Fact]
    public void Missing_configuration_is_distinct_from_disabled()
    {
        _settings.AiKeySaved = false;
        Assert.Equal("已启用 · 待配置", Display.Status);
        Assert.Contains("API Key", Display.Detail);
        _settings.AiKeySaved = true;
        _settings.AiModel = "";
        Assert.Contains("选择模型", Display.Detail);
        _settings.AiBaseUrl = "";
        Assert.Contains("接口地址", Display.Detail);
    }

    [Fact]
    public void Failed_retry_restored_and_cleared_tasks_show_their_own_progress()
    {
        var id = _session.Start();
        var question = new Question { QuestionId = "1", Answer = "（略）" };
        Assert.True(_session.TryAddQuestion(id, question));
        Assert.False(_session.TryAddQuestion(id, question));
        Assert.Equal(new AiProgress(1, 1, 0, 0, 0), _session.AiProgress);
        _session.IncrementAiPending(id);
        _session.Complete();
        Assert.Contains("还剩 1 题", Display.Detail);
        _session.CompleteAiTask(id, false);
        Assert.Contains("1 题补全失败", Display.Detail);
        _session.Restore(_session.Snapshot());
        Assert.Equal(new AiProgress(1, 1, 0, 0, 1), _session.AiProgress);
        _settings.AiEnabled = false;
        Assert.Single(_session.BeginAiBackfill(id));
        Assert.Contains("正在补全", Display.Detail);
        _session.TryUpdateQuestion(id, question, q => { q.Answer = "3"; q.AnswerSource = "ai"; });
        _session.CompleteAiTask(id, true);
        Assert.Equal(new AiProgress(1, 0, 1, 0, 0), _session.AiProgress);
        Assert.Contains("AI 已补全 1 题", Display.Detail);
        _session.Clear();
        Assert.Equal(default, _session.AiProgress);
        _session.Start();
        Assert.DoesNotContain("已补全", Display.Detail);
    }
}
