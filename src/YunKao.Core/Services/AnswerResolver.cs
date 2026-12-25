using YunKao.Core.Models;

namespace YunKao.Core.Services;

/// <summary>Reused 沿用本次任务的同题答案，Cached 沿用以前保存的答案，两者都不请求 AI。</summary>
public enum AnswerOrigin { Dropped, Reused, Cached, Ai }

public sealed record AnswerOutcome(AnswerOrigin Origin, AiResult? Result = null);

public sealed record AnswerRequest(
    ExtractionSession Session,
    Guid SessionId,
    AiBatch Batch,
    QuestionBank Bank,
    Func<AiRequestConfiguration> ReadConfiguration,
    ResearchSettings Research,
    bool Redo = false);

/// <summary>
/// 补答一道题：先查本次任务，再查保存的答案，最后才查资料并请求 AI。
/// 同一批里内容相同的题串行处理，因此只会请求一次。
/// </summary>
public sealed class AnswerResolver(AiTaskQueue queue, AnswerCacheStore cache, ResearchService research, Action<string>? warn = null)
{
    public async Task<AnswerOutcome> ResolveAsync(AnswerRequest request, Question question, CancellationToken cancellationToken)
    {
        AiBatch batch = request.Batch;
        string content = QuestionKeyBuilder.BuildContent(question);
        using IDisposable? turn = await batch.EnterAsync(content, cancellationToken).ConfigureAwait(false);

        // 重新作答时只沿用本批刚得到的答案，不看旧答案和缓存。
        if (request.Redo)
        {
            if (batch.FindAnswer(content) is { } fresh)
            {
                batch.Stats.AddReused();
                return Apply(request, question, fresh, AnswerOrigin.Reused);
            }
        }
        else
        {
            if (request.Session.TryReuseAnswer(request.SessionId, question))
            {
                batch.Stats.AddReused();
                return new(AnswerOrigin.Reused);
            }
            if (await FindCachedAsync(request, question, cancellationToken).ConfigureAwait(false) is { } cached)
            {
                batch.Stats.AddCached();
                return Apply(request, question, cached, AnswerOrigin.Cached);
            }
        }

        AiResult? result = await batch.RunAsync(
            async token => await AskAsync(request, question, token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (result is null) return new(AnswerOrigin.Dropped);
        batch.KeepAnswer(content, result);
        if (question.Research is { Degraded: true }) batch.Stats.AddDegraded();
        // 答案已经付过费，即使用户随后取消任务也要存下来。
        await SaveAsync(request, question, result).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Apply(request, question, result, AnswerOrigin.Ai);
    }

    private async Task<AiResult> AskAsync(AnswerRequest request, Question question, CancellationToken cancellationToken)
    {
        question.BankContext = request.Bank.Find(question);
        question.Research = await research.PrepareAsync(question, request.Research, cancellationToken).ConfigureAwait(false);
        AiResult result = await SendAsync(request, question, cancellationToken).ConfigureAwait(false);
        if (result.SearchQuery.Length == 0 || !string.IsNullOrEmpty(result.Answer) || question.Research is not { } context) return result;

        // 模型表示资料不足。按它的检索词查一次网页再作答，只查这一次。
        question.Research = await research.SearchWebAsync(
            question, context, result.SearchQuery, request.Research, cancellationToken).ConfigureAwait(false);
        return await SendAsync(request, question, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AiResult> SendAsync(AnswerRequest request, Question question, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                AiResult result = await queue.EnqueueAsync(question, request.ReadConfiguration, cancellationToken).ConfigureAwait(false);
                request.Batch.Stats.AddRequest(result.Usage);
                return result;
            }
            catch (AiResponseException exception)
            {
                request.Batch.Stats.AddFailure(exception.Usage);
                // 题目表述不严谨时，模型会以条件不足为由留空，原样重试没有用。放宽一次，要求写明假设。
                if (!exception.LeftBlank || question.AllowAssumption || !AiAnswerFormatter.IsOpenQuestion(question)) throw;
                question.AllowAssumption = true;
            }
            catch (Exception exception) when (exception is AiHttpException or HttpRequestException or System.Text.Json.JsonException)
            {
                request.Batch.Stats.AddFailure(new(null, null, null, null));
                throw;
            }
        }
    }

    private static AnswerOutcome Apply(AnswerRequest request, Question question, AiResult result, AnswerOrigin origin)
        => request.Session.TryUpdateQuestion(request.SessionId, question, item => item.ApplyAiResult(result, request.Redo))
            ? new(origin, result) : new(AnswerOrigin.Dropped);

    // 缓存只是省钱的手段，读写失败时照常作答。
    private async Task<AiResult?> FindCachedAsync(AnswerRequest request, Question question, CancellationToken cancellationToken)
    {
        try
        {
            string key = AiService.CacheKey(question, request.ReadConfiguration(),
                await research.KeyAsync(question, request.Research, cancellationToken).ConfigureAwait(false));
            return key.Length == 0 ? null : await cache.FindAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warn?.Invoke("读取已保存的 AI 答案失败：" + exception.Message);
            return null;
        }
    }

    private async Task SaveAsync(AnswerRequest request, Question question, AiResult result)
    {
        // 该查的资料没查到时不保存，否则之后资料恢复可用也不会再查。
        if (question.Research is { Degraded: true } || result.Configuration is not { } configuration) return;
        try
        {
            string key = AiService.CacheKey(question, configuration,
                await research.KeyAsync(question, request.Research, CancellationToken.None).ConfigureAwait(false));
            if (key.Length > 0) await cache.SaveAsync(key, result).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            warn?.Invoke("保存 AI 答案失败：" + exception.Message);
        }
    }
}
