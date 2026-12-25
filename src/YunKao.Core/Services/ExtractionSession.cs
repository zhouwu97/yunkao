using YunKao.Core.Models;

namespace YunKao.Core.Services;

public readonly record struct AiProgress(int Saved, int Missing, int Filled, int Pending, int Failed,
    int IncompleteChoices = 0, string? LastFailure = null)
{
    public int CanFillCount => Missing - IncompleteChoices;
}

public enum ExtractionStatus
{
    Idle,
    Running,
    Paused,
    Completing,
    Completed,
    Error,
}

public static class ExtractionTiming
{
    // 题目解析和图片读取计入停留时间，避免重复等待。
    public static int RemainingDelayMs(ExtractionSpeed speed, long elapsedMs)
    {
        int interval = speed switch
        {
            ExtractionSpeed.Standard => 450,
            ExtractionSpeed.Slow => 1000,
            _ => 0,
        };
        return (int)Math.Max(0, interval - Math.Max(0, elapsedMs));
    }
}

/// <summary>
/// 提取生命周期的唯一事实来源。UI 只订阅变化，不直接维护题目集合和旧会话判断。
/// </summary>
public sealed class ExtractionSession
{
    private readonly object _gate = new();
    private readonly HashSet<string> _seenKeys = new(StringComparer.Ordinal);
    private readonly List<Question> _questions = [];
    private int _missingAnswers;
    private int _incompleteChoices;
    private string? _lastAiFailure;
    private int _aiAnswers;
    // SessionId 用于持久化和展示；回调令牌另外维护，停止/恢复时可以立即让在途回调失效。
    private Guid _callbackSessionId;
    private bool _pausedAtPracticeEnd;
    private (ExtractionStatus Status, Guid CallbackId)? _beforeBackfill;

    public Guid SessionId { get; private set; }
    public ExtractionStatus Status { get; private set; } = ExtractionStatus.Idle;
    public bool IsPausedAtPracticeEnd => Status == ExtractionStatus.Paused && _pausedAtPracticeEnd;
    public int Current { get; private set; }
    public int Total { get; private set; }
    public int SavedCount { get { lock (_gate) return _questions.Count; } }
    public int AiPending { get; private set; }
    public int AiFailedCount { get; private set; }
    public AiProgress AiProgress
    {
        get { lock (_gate) return new(_questions.Count, _missingAnswers, _aiAnswers, AiPending, AiFailedCount,
            _incompleteChoices, _lastAiFailure); }
    }
    public int DuplicateCount { get; private set; }
    /// <summary>重新读取时更正了平台答案的题数，仅用于本次运行的提示。</summary>
    public int RefreshedCount { get; private set; }
    public int ErrorCount { get; private set; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }
    public string SourceUrl { get; private set; } = "";
    public string LastQuestionMarker { get; private set; } = "";
    public IReadOnlyList<Question> Questions
    {
        get { lock (_gate) return _questions.Select(item => item.Clone()).ToArray(); }
    }

    public event EventHandler? Changed;

    // 点击时固定题目范围，补答完成后才复制答案。后续继续提取的题不加入本次文件。
    public async Task<IReadOnlyList<Question>> GetExportQuestionsAsync(
        Guid sessionId, Task pendingAnswers, CancellationToken cancellationToken, ExportFilter? filter = null)
    {
        Question[] batch;
        lock (_gate)
        {
            if (sessionId != SessionId) throw new OperationCanceledException();
            batch = _questions.ToArray();
        }
        await pendingAnswers.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sessionId != SessionId || (batch.Length > 0 &&
                (_questions.Count < batch.Length || !ReferenceEquals(batch[0], _questions[0]))))
                throw new OperationCanceledException();
            return (filter?.Apply(batch) ?? batch).Select(q => q.Clone()).ToArray();
        }
    }

    public Guid Start(int total = 0, string sourceUrl = "")
    {
        lock (_gate)
        {
            SessionId = Guid.NewGuid();
            _beforeBackfill = null;
            _callbackSessionId = SessionId;
            Status = ExtractionStatus.Running;
            Current = 0;
            Total = Math.Max(0, total);
            AiPending = 0;
            AiFailedCount = 0;
            DuplicateCount = 0;
            ErrorCount = 0;
            StartedAt = DateTimeOffset.UtcNow;
            EndedAt = null;
            SourceUrl = sourceUrl ?? "";
            LastQuestionMarker = "";
            _seenKeys.Clear();
            _questions.Clear();
            _missingAnswers = _aiAnswers = _incompleteChoices = 0;
            _lastAiFailure = null;
        }

        RaiseChanged();
        return SessionId;
    }

    public bool Pause()
    {
        lock (_gate)
        {
            if (Status != ExtractionStatus.Running) return false;
            _pausedAtPracticeEnd = false;
            Status = ExtractionStatus.Paused;
        }

        RaiseChanged();
        return true;
    }

    // 一次任务可以跨多套练习。到末题只暂停，保留去重记录和正在进行的补答。
    public bool TryPauseAtPracticeEnd(bool browserReportedEnd = false)
    {
        lock (_gate)
        {
            if (Status != ExtractionStatus.Running) return false;
            if (!browserReportedEnd && (Total == 0 || Current < Total)) return false;
            _pausedAtPracticeEnd = true;
            Status = ExtractionStatus.Paused;
        }

        RaiseChanged();
        return true;
    }

    public bool Resume()
    {
        lock (_gate)
        {
            if (Status != ExtractionStatus.Paused) return false;
            Status = ExtractionStatus.Running;
        }

        RaiseChanged();
        return true;
    }

    /// <summary>继续已停止的任务，保留题目、去重集合与历史关联。</summary>
    public bool ContinueStopped()
    {
        lock (_gate)
        {
            if (Status != ExtractionStatus.Idle || SessionId == Guid.Empty || _questions.Count == 0) return false;
            _callbackSessionId = SessionId;
            EndedAt = null;
            Status = ExtractionStatus.Running;
        }

        RaiseChanged();
        return true;
    }

    public bool Stop()
    {
        lock (_gate)
        {
            if (Status is ExtractionStatus.Idle or ExtractionStatus.Completed) return false;
            _beforeBackfill = null;
            _callbackSessionId = Guid.Empty;
            Status = ExtractionStatus.Idle;
            AiPending = 0;
            EndedAt = DateTimeOffset.UtcNow;
        }

        RaiseChanged();
        return true;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _beforeBackfill = null;
            SessionId = Guid.NewGuid();
            _callbackSessionId = Guid.Empty;
            Status = ExtractionStatus.Idle;
            Current = 0;
            Total = 0;
            AiPending = 0;
            AiFailedCount = 0;
            DuplicateCount = 0;
            ErrorCount = 0;
            StartedAt = null;
            EndedAt = null;
            SourceUrl = "";
            LastQuestionMarker = "";
            _seenKeys.Clear();
            _questions.Clear();
            _missingAnswers = _aiAnswers = _incompleteChoices = 0;
            _lastAiFailure = null;
        }

        RaiseChanged();
    }

    public bool Complete()
    {
        lock (_gate)
        {
            if (Status is not (ExtractionStatus.Running or ExtractionStatus.Paused or ExtractionStatus.Completing))
            {
                return false;
            }

            if (AiPending > 0)
            {
                Status = ExtractionStatus.Completing;
            }
            else
            {
                Status = ExtractionStatus.Completed;
                EndedAt = DateTimeOffset.UtcNow;
            }
        }

        RaiseChanged();
        return true;
    }

    public void Fail()
    {
        lock (_gate)
        {
            _beforeBackfill = null;
            _callbackSessionId = Guid.Empty;
            Status = ExtractionStatus.Error;
            AiPending = 0;
            ErrorCount++;
            EndedAt = DateTimeOffset.UtcNow;
        }

        RaiseChanged();
    }

    public bool TryAddQuestion(Guid sessionId, Question question)
    {
        ArgumentNullException.ThrowIfNull(question);
        bool added;
        bool changed = false;
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId || Status != ExtractionStatus.Running)
            {
                return false;
            }

            string key = QuestionKeyBuilder.Build(question);
            added = _seenKeys.Add(key);
            if (added)
            {
                _questions.Add(question.Clone());
                CountAnswer(question, 1);
                LastQuestionMarker = question.Marker;
                changed = true;
            }
            else
            {
                DuplicateCount++;
                RefreshPlatformAnswer(key, question);
                changed = true;
            }
        }

        if (changed) RaiseChanged();
        return added;
    }

    // 旧版本可能解析错答案。重新读到同一题时以网页上的平台答案为准，选项和答案一起更新。
    private void RefreshPlatformAnswer(string key, Question question)
    {
        if (!question.HasAnswer || question.AnswerSource != "dom" || question.MissingChoiceOptions) return;
        var stored = _questions.Find(item => QuestionKeyBuilder.Build(item) == key);
        if (stored is null || (stored.Answer == question.Answer && stored.AnswerSource == "dom")) return;
        CountAnswer(stored, -1);
        stored.Options = [.. question.Options];
        stored.Answer = question.Answer;
        stored.AnswerSource = "dom";
        stored.AnswerConfidence = null;
        stored.DiagramSvg = null;
        stored.Evidence = null;
        stored.PreviousAnswer = null;
        if (stored.AnalysisSource != "dom" || !AnswerPolicy.IsPlaceholder(question.Analysis))
        {
            stored.Analysis = question.Analysis;
            stored.AnalysisSource = "dom";
        }
        CountAnswer(stored, 1);
        RefreshedCount++;
    }

    /// <summary>
    /// 同一任务里已有内容相同且有答案的题时直接沿用，优先平台答案，不再请求 AI。
    /// </summary>
    public bool TryReuseAnswer(Guid sessionId, Question question)
    {
        string content = QuestionKeyBuilder.BuildContent(question);
        if (content.Length == 0) return false;
        Question? source;
        lock (_gate)
        {
            if (sessionId != SessionId) return false;
            source = _questions.Where(item => item.HasAnswer && QuestionKeyBuilder.BuildContent(item) == content)
                .OrderBy(item => item.AnswerSource == "ai").FirstOrDefault()?.Clone();
        }
        return source is not null && TryUpdateQuestion(sessionId, question, item =>
        {
            if (item.HasAnswer) return;
            item.Answer = source.Answer;
            item.AnswerSource = source.AnswerSource;
            item.AnswerConfidence = source.AnswerConfidence;
            item.DiagramSvg = source.DiagramSvg;
            item.Evidence = source.Evidence;
            if (!AnswerPolicy.IsPlaceholder(item.Analysis)) return;
            item.Analysis = source.Analysis;
            item.AnalysisSource = source.AnalysisSource;
        });
    }

    public bool TryUpdateQuestion(Guid sessionId, Question question, Action<Question> update)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(update);
        bool updated = false;
        string key = QuestionKeyBuilder.Build(question);
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId
                || Status is ExtractionStatus.Idle or ExtractionStatus.Error)
            {
                return false;
            }

            for (int index = 0; index < _questions.Count; index++)
            {
                if (QuestionKeyBuilder.Build(_questions[index]) != key) continue;
                var item = _questions[index];
                CountAnswer(item, -1);
                try { update(item); }
                finally { CountAnswer(item, 1); }
                updated = true;
                break;
            }
        }

        if (updated) RaiseChanged();
        return updated;
    }

    public void SetProgress(int current, int total, string? marker = null)
    {
        lock (_gate)
        {
            Current = Math.Max(0, current);
            Total = Math.Max(0, total);
            if (marker is not null) LastQuestionMarker = marker;
        }

        RaiseChanged();
    }

    /// <summary>
    /// 仅允许当前会话更新进度，避免旧异步任务覆盖新会话。
    /// </summary>
    public bool TrySetProgress(Guid sessionId, int current, int total, string? marker = null)
    {
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId) return false;
            Current = Math.Max(0, current);
            Total = Math.Max(0, total);
            if (marker is not null) LastQuestionMarker = marker;
        }

        RaiseChanged();
        return true;
    }

    // 一次登记整批，避免首个请求已结束而后续题目还没入队。恢复的快照无需重新访问网页。
    /// <param name="redo">重新作答已有的 AI 答案。旧答案一直保留到新答案返回，失败时不会丢失。</param>
    public IReadOnlyList<Question> BeginAiBackfill(Guid sessionId, int? confirmedCount = null, bool redo = false)
    {
        Question[] pending;
        lock (_gate)
        {
            if (sessionId != SessionId || AiPending != 0
                || Status is ExtractionStatus.Running or ExtractionStatus.Completing) return [];
            pending = _questions.Where(q => redo ? q.CanRedoAnswer : !q.HasAnswer && !q.MissingChoiceOptions)
                .Select(q => redo ? WithoutAiAnswer(q) : q.Clone()).ToArray();
            if (pending.Length == 0 || (confirmedCount.HasValue && confirmedCount != pending.Length)) return [];
            _beforeBackfill = (Status, _callbackSessionId);
            _callbackSessionId = sessionId;
            Status = ExtractionStatus.Completing;
            AiPending = pending.Length;
            AiFailedCount = 0;
            _lastAiFailure = null;
        }
        RaiseChanged();
        return pending;
    }

    // 不把旧答案和旧解析交给模型，否则会照着旧结论再写一遍。
    private static Question WithoutAiAnswer(Question question)
    {
        Question copy = question.Clone();
        copy.Answer = "";
        copy.DiagramSvg = null;
        copy.Evidence = null;
        if (copy.AnalysisSource == "ai") copy.Analysis = "";
        return copy;
    }

    public bool IncrementAiPending(Guid sessionId)
    {
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId) return false;
            AiPending++;
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// 为当前会话完成 AI 任务。旧回调直接丢弃，防止状态漂移。
    /// </summary>
    public bool CompleteAiTask(Guid sessionId, bool succeeded, string? failure = null)
    {
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId) return false;
            AiPending = Math.Max(0, AiPending - 1);
            if (!succeeded)
            {
                AiFailedCount++;
                _lastAiFailure = failure;
            }
            if (AiPending == 0 && Status == ExtractionStatus.Completing)
            {
                if (_beforeBackfill is { } previous)
                {
                    (Status, _callbackSessionId) = previous;
                    _beforeBackfill = null;
                }
                else
                {
                    Status = ExtractionStatus.Completed;
                    EndedAt = DateTimeOffset.UtcNow;
                }
            }
        }
        RaiseChanged();
        return true;
    }

    public bool DecrementAiPending(Guid sessionId) => CompleteAiTask(sessionId, succeeded: true);

    public bool RecordError(Guid sessionId)
    {
        lock (_gate)
        {
            if (sessionId != SessionId || sessionId != _callbackSessionId) return false;
            ErrorCount++;
        }
        RaiseChanged();
        return true;
    }

    public bool IsCurrent(Guid sessionId)
    {
        lock (_gate)
        {
            return SessionId == sessionId
                && _callbackSessionId == sessionId
                && Status is (ExtractionStatus.Running or ExtractionStatus.Paused);
        }
    }

    public ExtractionSessionSnapshot Snapshot(string course = "")
    {
        lock (_gate)
        {
            return new ExtractionSessionSnapshot(
                SessionId.ToString("N"),
                StartedAt ?? DateTimeOffset.UtcNow,
                Status.ToString(),
                _questions.Count,
                _aiAnswers,
                course,
                _questions.Select(question => question.Clone()).ToArray(),
                Current,
                Total,
                LastQuestionMarker,
                EndedAt,
                SourceUrl,
                DuplicateCount,
                ErrorCount,
                AiFailedCount);
        }
    }

    public bool Restore(ExtractionSessionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!Guid.TryParse(snapshot.SessionId, out Guid sessionId) || sessionId == Guid.Empty) return false;

        lock (_gate)
        {
            if (Status is ExtractionStatus.Running or ExtractionStatus.Paused or ExtractionStatus.Completing)
            {
                return false;
            }

            SessionId = sessionId;
            _callbackSessionId = Guid.Empty;
            StartedAt = snapshot.StartedAt;
            Status = Enum.TryParse(snapshot.Status, true, out ExtractionStatus status)
                ? status
                : ExtractionStatus.Idle;
            Current = Math.Max(0, snapshot.Current);
            Total = Math.Max(0, snapshot.Total);
            AiPending = 0;
            AiFailedCount = Math.Max(0, snapshot.AiFailedCount);
            DuplicateCount = Math.Max(0, snapshot.DuplicateCount);
            ErrorCount = Math.Max(0, snapshot.ErrorCount);
            LastQuestionMarker = snapshot.LastQuestionMarker ?? "";
            EndedAt = snapshot.EndedAt;
            SourceUrl = snapshot.SourceUrl ?? "";
            _questions.Clear();
            _missingAnswers = _aiAnswers = _incompleteChoices = 0;
            _lastAiFailure = null;
            _seenKeys.Clear();
            foreach (Question question in snapshot.Questions)
            {
                Question clone = question.Clone();
                _questions.Add(clone);
                CountAnswer(clone, 1);
                _seenKeys.Add(QuestionKeyBuilder.Build(clone));
                LastQuestionMarker = clone.Marker;
            }
            _pausedAtPracticeEnd = false;
            Status = ExtractionStatus.Paused;
        }

        RaiseChanged();
        return true;
    }

    public bool ResumeRestored()
    {
        lock (_gate)
        {
            if (Status != ExtractionStatus.Paused || SessionId == Guid.Empty || _questions.Count == 0) return false;
            _callbackSessionId = SessionId;
            EndedAt = null;
            Status = ExtractionStatus.Running;
        }

        RaiseChanged();
        return true;
    }

    // 在写入时维护计数，避免每次进度变化都重新解析所有题目的答案。
    private void CountAnswer(Question question, int delta)
    {
        if (!question.HasAnswer)
        {
            _missingAnswers += delta;
            if (question.MissingChoiceOptions) _incompleteChoices += delta;
        }
        else if (question.AnswerSource == "ai") _aiAnswers += delta;
    }

    private void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
