using YunKao.Core.Models;
using YunKao.Core.Presentation;
using YunKao.Core.Services;

namespace YunKao.Tests;

public sealed class AiPresentationTests
{
    private readonly AppSettings _settings = new() { AiEnabled = true, AiKeySaved = true };
    private readonly ExtractionSession _session = new();
    private AiPresentation Display => AiPresentation.From(_settings, _session.AiProgress);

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
