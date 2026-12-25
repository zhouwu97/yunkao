using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using YunKao.Controls;
using YunKao.Core.Models;
using YunKao.Core.Presentation;
using YunKao.Core.Services;
using YunKao.ViewModels;

namespace YunKao.Services;

/// <summary>
/// 工作台提取控制器。每次确认网页切题后再调度下一次解析，避免重复事件抢先翻页。
/// </summary>
public sealed class ExtractionCoordinator : IAsyncDisposable, ITaskActions
{
    private readonly AppServices _services;
    private readonly BrowserShell _browser;
    private readonly TaskViewModel _task;
    private readonly ExtractionSession _session;
    private readonly HistoricalSessionRestorer _historicalRestorer;
    private readonly ImageResolver _imageResolver;
    private readonly Channel<QuestionMarker> _markerQueue = Channel.CreateUnbounded<QuestionMarker>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _backgroundTasks = new();
    // 在 UI 线程登记和移除，导出只等点击时已排队的请求。
    private readonly Dictionary<Task, Question> _answerTasks = [];
    private HashSet<Task>? _waitingAnswers;
    private TaskCompletionSource<QuestionBank>? _pendingBank;

    private void ReleaseBank()
    {
        var pending = Interlocked.Exchange(ref _pendingBank, null);
        if (pending is not null) pending.TrySetResult(new QuestionBank(_session.Questions));
    }
    private CancellationTokenSource? _exportWait;
    private readonly Task _markerLoop;
    private CancellationTokenSource? _extractionCancellation;
    private CancellationTokenSource? _aiCancellation;
    private CancellationTokenSource? _backfill;
    private AiBatch? _aiBatch;
    private Guid _sessionId;
    private long _sessionGeneration;
    private bool _practiceReady;
    private bool _loginPage;
    private bool _browserRecovering;
    private bool _restoredSessionPending;
    private bool _workerRestarted;
    private bool _disposed;
    private bool _exportInProgress;
    private bool _resetInProgress;
    private ExtractionStatus _lastPresentedStatus;

    public ExtractionCoordinator(AppServices services, BrowserShell browser)
    {
        _services = services;
        _browser = browser;
        _task = services.Task;
        _session = services.Workspace.Session;
        _historicalRestorer = new HistoricalSessionRestorer(_session);
        _services.RegisterWorkspaceCoordinator(this);
        _imageResolver = new ImageResolver(browser.Service);
        _markerLoop = ProcessMarkerQueueAsync(_lifetimeCancellation.Token);

        _browser.BridgeMessageReceived += OnBridgeMessageReceived;
        _browser.ProcessFailed += OnBrowserProcessFailed;
        _browser.Service.RecoveryCompleted += OnBrowserRecoveryCompleted;
        _browser.Service.RecoveryFailed += OnBrowserRecoveryFailed;
        _browser.Service.HttpStatusChanged += OnHttpStatusChanged;
        _browser.Service.NavigationChanged += OnBrowserNavigationChanged;
        _browser.Service.LoadingChanged += OnBrowserLoadingChanged;
        _session.Changed += OnSessionChanged;
        _services.Exports.ProgressChanged += OnExportProgress;
        _services.Exports.ExportingChanged += OnExportingChanged;
        _services.Initialized += OnServicesInitialized;
        if (_browser.Service.IsBridgeInstalled) Track(FillCredentialsOnBridgeReadyAsync());
        var settings = _services.Settings.Load();
        _task.ApplyAiSettings(settings);
        _task.ApplySpeed(settings.ExtractionSpeed);
        _task.SetPracticeMode(settings.ExportWithoutAnswers);
        _task.Attach(this);
        RenderPanelState();
        RenderProgress();
        RenderInterruptedPrompt();
    }

    // ---- ITaskActions：界面命令入口 ----
    void ITaskActions.Start() => Track(StartAsync());
    void ITaskActions.TogglePause() => TogglePause();
    void ITaskActions.Stop() => Stop();
    void ITaskActions.CancelExportWait() => _exportWait?.Cancel();
    void ITaskActions.Clear() => Track(ResetCurrentSessionAsync(restart: false));
    void ITaskActions.Restart() => Track(ResetCurrentSessionAsync(restart: true));
    void ITaskActions.RestoreInterrupted() => RestoreInterruptedSession();
    void ITaskActions.Export(string format) => Track(ExportAsync(ExportPathGenerator.NormalizeExtension(format)));
    void ITaskActions.ExportDefault()
        => Track(ExportAsync(ExportPathGenerator.NormalizeExtension(_services.Settings.Load().DefaultExportFormat)));
    void ITaskActions.SetPracticeMode(bool enabled) => OnPracticeModeChanged(this, enabled);
    void ITaskActions.SetExtractionSpeed(ExtractionSpeed speed)
    {
        var previous = (ExtractionSpeed)_task.SpeedIndex;
        try
        {
            var settings = _services.Settings.Load();
            previous = settings.ExtractionSpeed;
            settings.ExtractionSpeed = speed;
            _services.Settings.Save(settings);
            _task.ApplySpeed(settings.ExtractionSpeed);
        }
        catch (Exception exception)
        {
            _task.ApplySpeed(previous);
            _services.Diagnostics.Error("保存提取速度失败", exception);
            _services.Notifications.Show("提取速度未更改", "保留原速度，请稍后重试。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }
    }

    void ITaskActions.SetAiEnabled(bool enabled)
    {
        try
        {
            var settings = _services.Settings.Load();
            settings.AiEnabled = enabled;
            _services.Settings.Save(settings);
            _task.ApplyAiSettings(settings);
            _task.AddActivity(enabled ? "已开启 AI 自动补答，仅处理新提取的缺答题" : "已关闭 AI 自动补答，已排队的补答会继续");
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Error("保存 AI 自动补答开关失败", exception);
            _services.Notifications.Show("AI 开关保存失败", "保留原设置，请稍后重试。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
            _task.RefreshAiToggle();
        }
    }

    private void OnBrowserNavigationChanged(object? sender, BrowserNavigationEventArgs args)
    {
        if (!_browserRecovering) Track(UpdatePageReadinessAsync());
    }

    private void OnBrowserLoadingChanged(object? sender, bool loading)
    {
        if (loading) ApplyPageState(new BrowserPageState(false, false));
    }

    private async Task UpdatePageReadinessAsync()
    {
        try
        {
            BrowserPageState state = await _browser.Service.GetPageStateAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
            ApplyPageState(state);
        }
        catch { }
    }

    public ExtractionSession Session => _session;

    public async Task StartAsync()
    {
        if (_disposed || !_startGate.Wait(0)) return;
        try
        {
            if (_session.Status is ExtractionStatus.Running or ExtractionStatus.Completing || _browserRecovering) return;

            _task.SetStarting(true);
            long requestedGeneration = CurrentSessionGeneration;
            BrowserPageState pageState = await _browser.Service.GetPageStateAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
            if (requestedGeneration != CurrentSessionGeneration || _browserRecovering || _disposed) return;
            ApplyPageState(pageState);
            if (!pageState.IsPracticeReady)
            {
                _task.AddActivity("当前页面未检测到可解析的练习题，请先进入练习/题库页面", warning: true);
                _services.Notifications.Show(new WorkspaceBannerInfo(
                    pageState.IsLogin ? "请先登录" : "请先进入练习页面",
                    pageState.IsLogin
                        ? "当前页面需要登录云考账号，登录完成并进入具体练习题页面后才能开始提取。"
                        : "当前页面未检测到考试/练习题。请在网页中进入具体练习或刷题页面后，再点击开始提取。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    pageState.IsLogin ? null : "前往首页",
                    pageState.IsLogin ? null : () => _browser.Service.GoHome()));
                return;
            }

            bool resumingExisting = _session.Status == ExtractionStatus.Paused && !_restoredSessionPending;
            PrepareCancellationSources();
            if (_restoredSessionPending)
            {
                if (!_session.ResumeRestored()) return;
                _restoredSessionPending = false;
                _sessionId = _session.SessionId;
            }
            else if (resumingExisting)
            {
                if (!_session.Resume()) return;
                _sessionId = _session.SessionId;
            }
            else if (_session.ContinueStopped())
            {
                _sessionId = _session.SessionId;
                _aiCancellation?.Cancel();
                _aiCancellation = new CancellationTokenSource();
            }
            else
            {
                _aiCancellation?.Cancel();
                _aiCancellation = new CancellationTokenSource();
                _services.Workspace.CurrentCourse = "";
                _sessionId = _session.Start(sourceUrl: _browser.Service.CurrentUri?.AbsoluteUri ?? "");
            }
            AdvanceSessionGeneration();
            _workerRestarted = false;
            _services.Workspace.AuthExpired = false;
            _services.Workspace.PermissionDenied = false;
            RenderPanelState();
            _task.AddActivity("开始提取：准备 Worker");

            CancellationToken extractionToken = _extractionCancellation!.Token;
            try
            {
                await _services.Worker.StartAsync(extractionToken).ConfigureAwait(true);
                JsonElement health = await _services.Worker.CallAsync<JsonElement>(
                    "health", null, extractionToken).ConfigureAwait(true);
                string version = health.TryGetProperty("version", out JsonElement versionElement)
                    ? versionElement.GetString() ?? "unknown"
                    : "unknown";
                _task.AddActivity($"Parser Worker 已就绪：{version}");
                QueueCurrentQuestion();
            }
            catch (OperationCanceledException) when (extractionToken.IsCancellationRequested)
            {
                _session.Stop();
            }
            catch (Exception exception)
            {
                if (extractionToken.IsCancellationRequested || _session.Status != ExtractionStatus.Running) return;
                _services.Diagnostics.Error("提取启动失败", exception);
                _task.AddActivity("提取启动失败：" + exception.Message, warning: true);
                _session.Fail();
                _services.Notifications.Show("提取未能启动", exception.Message + "。请检查诊断页后重试，已保存题目仍可导出。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
            }
        }
        finally
        {
            _startGate.Release();
            _task.SetStarting(false);
        }
    }

    /// <summary>
    /// 安全恢复历史会话：如果当前正在运行/已提取题目，在获得确认后先停止并保存当前任务，再载入快照并保持暂停。
    /// </summary>
    public async Task<bool> RestoreHistoricalSessionAsync(ExtractionSessionSnapshot snapshot, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _startGate.WaitAsync().ConfigureAwait(true);
        try
        {
            HistoricalRestoreResult restoreResult = await _historicalRestorer.RestoreAsync(
                snapshot,
                force,
                InvalidateCurrentSession,
                PersistCurrentSessionForRestoreAsync,
                _lifetimeCancellation.Token).ConfigureAwait(true);
            if (!restoreResult.Restored) return false;

            AdvanceSessionGeneration();
            _restoredSessionPending = true;
            _sessionId = _session.SessionId;
            _services.Workspace.CurrentCourse = snapshot.Course;
            _task.SetInterrupted(null);
            _task.AddActivity($"已恢复历史任务：{snapshot.Questions.Count} 题；当前保持暂停，请确认页面后再开始");

            BrowserPageState pageState = await _browser.Service.GetPageStateAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
            ApplyPageState(pageState);

            if (!string.IsNullOrWhiteSpace(snapshot.SourceUrl))
            {
                _services.Notifications.Show(new WorkspaceBannerInfo(
                    "历史任务已恢复",
                    pageState.IsPracticeReady
                        ? $"已成功载入 {snapshot.Questions.Count} 道历史题目。确认题目页面后，可从工作台继续提取。"
                        : $"已成功载入 {snapshot.Questions.Count} 道历史题目。请打开原题库并等待题目加载后，再从工作台继续提取。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
                    "打开原题库",
                    () =>
                    {
                        if (Uri.TryCreate(snapshot.SourceUrl, UriKind.Absolute, out Uri? uri))
                        {
                            _browser.Service.Navigate(uri);
                        }
                    }));
            }

            return true;
        }
        finally
        {
            _startGate.Release();
        }
    }

    public void TogglePause()
    {
        if (_session.Status == ExtractionStatus.Running)
        {
            _session.Pause();
            _task.AddActivity("已暂停：不会自动推进下一题");
        }
        else if (_session.Status == ExtractionStatus.Paused)
        {
            if (_browserRecovering) return;
            Track(StartAsync());
        }
    }

    public void Stop()
    {
        if (_session.Status is not (ExtractionStatus.Running or ExtractionStatus.Paused or ExtractionStatus.Completing)) return;
        if (_session.IsPausedAtPracticeEnd)
        {
            // 用户确认结束后，等待已排队的补答，保留正在进行的导出。
            _session.Complete();
            Track(PersistSessionAsync());
            return;
        }
        InvalidateCurrentSession();
        // 停止提取不取消导出；已保存题目必须仍可导出。
        _session.Stop();
        _task.AddActivity("提取已停止，已保存题目仍可导出");
        Track(PersistSessionAsync());
    }

    /// <summary>
    /// 先保存当前任务，再移出工作台；历史快照和正在导出的快照均保留。
    /// </summary>
    private async Task ResetCurrentSessionAsync(bool restart)
    {
        if (_resetInProgress) return;
        _resetInProgress = true;
        bool reset = false;
        await _startGate.WaitAsync().ConfigureAwait(true);
        try
        {
            InvalidateCurrentSession();
            _session.Stop();
            await PersistCurrentSessionForRestoreAsync().ConfigureAwait(true);
            _restoredSessionPending = false;
            _session.Clear();
            reset = true;
            _task.AddActivity("已移出工作台，原题目保留在历史记录中");
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Error("保存当前任务失败", exception);
            _services.Notifications.Show("未能新建任务", "保存失败，当前题目已保留。请重试：" + exception.Message,
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }
        finally
        {
            _startGate.Release();
            _resetInProgress = false;
        }
        if (reset && restart) await StartAsync().ConfigureAwait(true);
    }

    private void InvalidateCurrentSession()
    {
        _exportWait?.Cancel();
        _extractionCancellation?.Cancel();
        _aiCancellation?.Cancel();
        _pendingBank = null;
        _aiBatch = null;
        AdvanceSessionGeneration();
    }

    internal async Task<IReadOnlyList<Question>> PrepareExportAsync(Guid sessionId, bool includeAnswers, ExportFilter? filter = null)
    {
        if (_exportWait is not null) throw new ExportAlreadyRunningException();
        if (includeAnswers) ReleaseBank();
        // 打开筛选框后仍可能继续提取，同章节同题型的新题也不应延迟这次导出。
        HashSet<Task> pending = !includeAnswers || _answerTasks.Count == 0 ? []
            : filter is null ? _answerTasks.Keys.ToHashSet()
            : filter.SelectAnswerTasks(_session.Questions, _answerTasks);
        if (pending.Count == 0)
            return await _session.GetExportQuestionsAsync(sessionId, Task.CompletedTask, _lifetimeCancellation.Token, filter);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _exportWait = wait;
        _waitingAnswers = pending;
        _task.AddActivity($"正在等待 AI 补全 {pending.Count} 题，完成后自动导出");
        _task.SetExportWait(_waitingAnswers.Count);
        try
        {
            return await _session.GetExportQuestionsAsync(sessionId, Task.WhenAll(_waitingAnswers), wait.Token, filter);
        }
        finally
        {
            _exportWait = null;
            _waitingAnswers = null;
            _task.SetExportWait(0);
        }
    }

    internal void ExportFiltered(string format, Guid sessionId, ExportFilter filter)
        => Track(ExportAsync(format, sessionId, filter));

    public async Task ExportAsync(string format, Guid? originalSessionId = null, ExportFilter? filter = null)
    {
        if (_exportInProgress || _exportWait is not null) return;
        if (originalSessionId.HasValue && originalSessionId != _session.SessionId)
        {
            _services.Notifications.Show("任务已切换", "请在当前任务中重新选择导出范围。");
            return;
        }
        if (_session.SavedCount == 0)
        {
            _task.AddActivity("没有可导出的题目", warning: true);
            return;
        }

        _exportInProgress = true;
        try
        {
            _task.SetExporting(true);
            AppSettings settings = _services.Settings.Load();
            Guid sessionId = _session.SessionId;
            bool writesAnswers = ExportService.WritesAnswers(format, !settings.ExportWithoutAnswers);
            IReadOnlyList<Question> snapshot = await PrepareExportAsync(sessionId, writesAnswers, filter);
            int missing = writesAnswers ? snapshot.Count(q => !q.HasAnswer) : 0;
            string directory = string.IsNullOrWhiteSpace(settings.DefaultExportDirectory)
                ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                : settings.DefaultExportDirectory;
            string extension = ExportPathGenerator.NormalizeExtension(format);
            string path = ExportPathGenerator.CreateUniquePath(directory, settings.ExportPrefix, format);
            string exportSessionId = sessionId.ToString("N");
            _task.AddActivity($"开始导出 {extension.ToUpperInvariant()}：{snapshot.Count} 题");
            var resolved = new List<Question>(snapshot.Count);
            foreach (Question question in snapshot)
            {
                resolved.Add(await _imageResolver.ResolveAsync(question).ConfigureAwait(true));
            }

            ExportResult result = await _services.Exports.ExportAsync(
                new ExportRequest(
                    format,
                    path,
                    resolved,
                    IncludeAnswers: !settings.ExportWithoutAnswers,
                    Watermark: true),
                CancellationToken.None).ConfigureAwait(true);
            if (writesAnswers) missing = result.MissingCount ?? missing;
            if (filter is not null) filter = filter with { SelectedCount = snapshot.Count };
            var record = new ExportRecord(
                0,
                extension.ToUpperInvariant(),
                result.FilePath,
                result.QuestionCount,
                DateTimeOffset.Now,
                "completed",
                exportSessionId,
                !settings.ExportWithoutAnswers,
                filter);
            await _services.History.SaveExportAsync(record).ConfigureAwait(true);
            string notice = missing > 0 ? $"还有 {missing} 题缺答案，可在任务卡的导出区补答后重新导出。" : "";
            if (snapshot.Count > result.QuestionCount) notice += $"已合并 {snapshot.Count - result.QuestionCount} 道重复题。";
            if (extension.Equals("pdf", StringComparison.OrdinalIgnoreCase)) notice += "可通过题型目录和书签查找。";
            _task.AddActivity($"导出完成。{notice}{result.FilePath}", warning: missing > 0);
            _services.Notifications.Show(new WorkspaceBannerInfo(
                $"已导出 {result.QuestionCount} 题 · {extension.ToUpperInvariant()}",
                $"{notice}{(settings.ExportWithoutAnswers ? "练习版（隐藏答案与解析）" : "答案版")}已保存：{result.FilePath}",
                missing > 0 ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
                "打开文件夹", () => FileActions.OpenExportFolder(result.FilePath), ReturnToWorkspace: false));
            if (settings.AutoOpenAfterExport && !FileActions.TryOpen(result.FilePath, out string openError))
            {
                _services.Notifications.Show(new WorkspaceBannerInfo(
                    "导出已完成，未能自动打开", openError + "。文件已保存：" + result.FilePath,
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    "打开文件夹", () => FileActions.OpenExportFolder(result.FilePath), ReturnToWorkspace: false));
            }
        }
        catch (ExportAlreadyRunningException exception)
        {
            _task.AddActivity(exception.Message, warning: true);
            _services.Notifications.Show("正在导出", exception.Message);
        }
        catch (OperationCanceledException)
        {
            _task.AddActivity("导出已取消", warning: true);
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Error("导出失败", exception);
            _task.AddActivity("导出失败：" + exception.Message, warning: true);
            _services.Notifications.Show(new WorkspaceBannerInfo(
                "导出未完成", exception.Message + (format == "pdf"
                    ? "。PDF 需要本机 Word/WPS，也可先导出 DOCX。" : "。请检查保存目录和磁盘空间后重试。"),
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                format == "pdf" ? "改为导出 DOCX" : null,
                format == "pdf" ? () => Track(ExportAsync("docx", originalSessionId, filter)) : null));
        }
        finally
        {
            _exportInProgress = false;
            _task.SetExporting(_services.Exports.IsExporting);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _extractionCancellation?.Cancel();
        _aiCancellation?.Cancel();
        _services.Exports.CancelActive();
        _lifetimeCancellation.Cancel();
        _markerQueue.Writer.TryComplete();
        _browser.BridgeMessageReceived -= OnBridgeMessageReceived;
        _browser.ProcessFailed -= OnBrowserProcessFailed;
        _browser.Service.RecoveryCompleted -= OnBrowserRecoveryCompleted;
        _browser.Service.RecoveryFailed -= OnBrowserRecoveryFailed;
        _browser.Service.HttpStatusChanged -= OnHttpStatusChanged;
        _browser.Service.NavigationChanged -= OnBrowserNavigationChanged;
        _browser.Service.LoadingChanged -= OnBrowserLoadingChanged;
        _session.Changed -= OnSessionChanged;
        _services.Exports.ProgressChanged -= OnExportProgress;
        _services.Exports.ExportingChanged -= OnExportingChanged;
        _task.Detach(this);
        _services.Initialized -= OnServicesInitialized;
        try
        {
            await _markerLoop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await Task.WhenAll(_backgroundTasks.Keys.ToArray()).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch { }
        await PersistSessionAsync().ConfigureAwait(false);
        _imageResolver.Dispose();
        _extractionCancellation?.Dispose();
        _aiCancellation?.Dispose();
        _lifetimeCancellation.Dispose();
        _startGate.Dispose();
    }

    private void OnBridgeMessageReceived(object? sender, BridgeMessageEventArgs args)
    {
        if (_disposed) return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(args.Message);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("type", out JsonElement type)) return;
            string? messageType = type.GetString();
            if (messageType == "bridgeReady")
            {
                Track(FillCredentialsOnBridgeReadyAsync());
                Track(UpdatePageReadinessAsync());
                return;
            }
            if (messageType == "pageState")
            {
                bool isLogin = ReadBoolean(root, "isLogin");
                bool isPractice = ReadBoolean(root, "isPractice");
                ApplyPageState(new BrowserPageState(
                    isLogin,
                    isPractice,
                    ReadString(root, "url"),
                    ReadString(root, "title")));
                return;
            }
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Warning("Bridge 消息解析失败：" + exception.Message);
        }
    }

    private void OnHttpStatusChanged(object? sender, BrowserHttpEventArgs args)
    {
        if (args.ResourceKind == BrowserResourceKind.Other
            || !CloudResourceClassifier.ShouldReportStatus(args.StatusCode)) return;
        if (args.StatusCode == 401)
        {
            _services.Workspace.AuthExpired = true;
            if (_session.Status is ExtractionStatus.Running or ExtractionStatus.Paused)
            {
                _extractionCancellation?.Cancel();
                AdvanceSessionGeneration();
                _session.Pause();
                _task.AddActivity("登录状态已失效，提取已暂停；已保存题目不会丢失", warning: true);
            }
            _services.Notifications.Show(new WorkspaceBannerInfo(
                "登录已失效",
                $"登录状态已过期，提取已暂停；已保存的 {_session.SavedCount} 道题目不会丢失。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                "重新登录",
                () => _browser.Service.GoHome()));
        }
        else if (args.StatusCode == 403)
        {
            _services.Workspace.PermissionDenied = true;
            if (_session.Status is ExtractionStatus.Running or ExtractionStatus.Paused)
            {
                _extractionCancellation?.Cancel();
                AdvanceSessionGeneration();
                _session.Pause();
                _task.AddActivity("当前页面无访问权限，提取已暂停", warning: true);
            }
            _services.Notifications.Show(new WorkspaceBannerInfo(
                "无访问权限",
                "当前账号没有访问此题库的权限，提取已暂停。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                "返回首页",
                () => _browser.Service.GoHome()));
        }
        else if (args.StatusCode is 408 or 429 or 500 or 502 or 503 or 504)
        {
            if (_session.Status is ExtractionStatus.Running or ExtractionStatus.Paused)
            {
                _extractionCancellation?.Cancel();
                AdvanceSessionGeneration();
                _session.Pause();
                _task.AddActivity($"云考服务暂时不可用 (HTTP {args.StatusCode})，提取已暂停", warning: true);
            }
            _services.Notifications.Show(new WorkspaceBannerInfo(
                "服务暂时不可用",
                $"云考服务器返回 HTTP {args.StatusCode}，提取已暂停；请检查网络或稍后重试。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                "刷新页面",
                () => _browser.Service.Refresh()));
        }
    }

    private void OnBrowserProcessFailed(object? sender, string message)
    {
        _browserRecovering = true;
        _practiceReady = false;
        _extractionCancellation?.Cancel();
        AdvanceSessionGeneration();
        if (_session.Status is ExtractionStatus.Running or ExtractionStatus.Paused)
        {
            _session.Pause();
            _task.AddActivity("WebView2 进程异常退出，正在自动恢复…", warning: true);
        }
        RenderPanelState();
        _services.Diagnostics.Warning(message);
        _services.Notifications.Show(new WorkspaceBannerInfo(
            "页面组件异常退出",
            $"页面组件异常退出，正在自动恢复；已提取的 {_session.SavedCount} 道题目已安全保存。",
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
            null,
            null));
    }

    private void OnBrowserRecoveryCompleted(object? sender, EventArgs args)
    {
        Track(FinishBrowserRecoveryAsync());
    }

    private void OnBrowserRecoveryFailed(object? sender, string message)
    {
        _browserRecovering = false;
        _practiceReady = false;
        RenderPanelState();
        _task.AddActivity("WebView2 自动恢复失败：" + message, warning: true);
        _services.Notifications.Show(new WorkspaceBannerInfo(
            "页面恢复失败",
            "页面组件自动恢复失败，请尝试刷新页面或重新启动应用。",
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
            "刷新页面",
            () => _browser.Service.Refresh()));
    }

    private async Task FinishBrowserRecoveryAsync()
    {
        if (_disposed) return;
        try
        {
            BrowserPageState pageState = await _browser.Service.GetPageStateAsync(_lifetimeCancellation.Token).ConfigureAwait(true);
            _browserRecovering = false;
            ApplyPageState(pageState);
            _task.AddActivity("WebView2 自动恢复完成", warning: false);

            bool canContinue = pageState.IsPracticeReady
                && _session.Status == ExtractionStatus.Paused;
            _services.Notifications.Show(new WorkspaceBannerInfo(
                "页面已恢复",
                canContinue
                    ? $"页面组件已自动恢复；已保存 {_session.SavedCount} 道题目，可以继续提取。"
                    : "页面组件已自动恢复，但当前仍未检测到可提取题目；请进入练习页面后再继续。",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
                canContinue ? "继续提取" : null,
                canContinue ? () => Track(StartAsync()) : null));
        }
        catch (Exception exception)
        {
            OnBrowserRecoveryFailed(this, exception.Message);
        }
    }

    private void OnServicesInitialized(object? sender, EventArgs args) => RenderInterruptedPrompt();

    private void RenderInterruptedPrompt()
    {
        ExtractionSessionSnapshot? snapshot = _services.InterruptedSessions.FirstOrDefault();
        if (snapshot is null || _session.SavedCount > 0) return;

        _task.SetInterrupted(snapshot.Questions.Count);
        _task.AddActivity($"发现上次未完成任务：已保存 {snapshot.Questions.Count} 题，可恢复为当前题库");
    }

    private void RestoreInterruptedSession()
    {
        ExtractionSessionSnapshot? snapshot = _services.InterruptedSessions.FirstOrDefault();
        if (snapshot is null || _session.SavedCount > 0) return;
        Track(RestoreHistoricalSessionAsync(snapshot));
    }

    private async Task FillCredentialsOnBridgeReadyAsync()
    {
        try
        {
            AppSettings settings = _services.Settings.Load();
            string password = settings.RememberYunKaoPassword
                && !string.IsNullOrWhiteSpace(settings.YunKaoUser)
                ? _services.Settings.GetYunKaoPassword(settings.YunKaoUser)
                : "";
            await _browser.Service.FillCredentialsAsync(
                SettingsService.SchoolCode, settings.YunKaoUser, password).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Warning("自动填写登录信息失败：" + exception.Message);
        }
    }

    // 网页可能连续重绘或短暂回到上一题。只在启动、恢复、确认翻页后调度解析。
    private void QueueCurrentQuestion()
    {
        if (_session.Status != ExtractionStatus.Running || _sessionId == Guid.Empty) return;
        _markerQueue.Writer.TryWrite(new QuestionMarker(_sessionId, CurrentSessionGeneration, 0));
    }

    private async Task ProcessMarkerQueueAsync(CancellationToken lifetimeToken)
    {
        try
        {
            // WebView2 calls below must resume on the UI context that created
            // this coordinator, including after the queue was initially empty.
            await foreach (QuestionMarker item in _markerQueue.Reader.ReadAllAsync(lifetimeToken).ConfigureAwait(true))
            {
                if (!IsCurrentMarker(item) || _session.Status != ExtractionStatus.Running) continue;
                try
                {
                    await ParseAndSaveCurrentQuestionAsync(item, _extractionCancellation?.Token ?? lifetimeToken).ConfigureAwait(true);
                }
                catch (QuestionNotReadyException) when (item.Generation == CurrentSessionGeneration
                    && item.Attempt < 10 && !lifetimeToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), lifetimeToken).ConfigureAwait(true);
                    _markerQueue.Writer.TryWrite(item with { Attempt = item.Attempt + 1 });
                }
                catch (WorkerCallException exception) when (item.Generation == CurrentSessionGeneration
                    && exception.Code == "question_not_ready" && item.Attempt < 10 && !lifetimeToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), lifetimeToken).ConfigureAwait(true);
                    _markerQueue.Writer.TryWrite(item with { Attempt = item.Attempt + 1 });
                }
                catch (WorkerCallException exception) when (exception.Code is "question_unsupported" or "question_not_ready")
                {
                    if (item.Generation != CurrentSessionGeneration) continue;
                    _task.AddActivity("当前页面还没有可解析题目，已暂停等待页面稳定", warning: true);
                    if (_session.Status == ExtractionStatus.Running)
                    {
                        _session.Pause();
                        _services.Notifications.Show(new WorkspaceBannerInfo(
                            "题目解析暂停",
                            "当前页面尚未检测到可解析的题目内容，已自动暂停；请确认页面题目已加载完全。",
                            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                            "重新提取",
                            () => Track(StartAsync())));
                    }
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (item.Generation != CurrentSessionGeneration)
                {
                }
                catch (OperationCanceledException) when (_extractionCancellation?.IsCancellationRequested == true)
                {
                }
                catch (Exception exception)
                {
                    if (item.Generation != CurrentSessionGeneration) continue;
                    _services.Diagnostics.Error("题目处理失败", exception);
                    _task.AddActivity("题目处理失败：" + exception.Message, warning: true);
                    if (_session.Status == ExtractionStatus.Running)
                    {
                        _session.Fail();
                        Track(PersistSessionAsync());
                        _services.Notifications.Show("提取已中断", exception.Message + "。已保存题目仍可导出。",
                            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
    }

    private async Task ParseAndSaveCurrentQuestionAsync(QuestionMarker marker, CancellationToken cancellationToken)
    {
        if (!IsCurrentMarker(marker)) return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ActiveQuestionPage page = await _browser.Service.ReadActiveQuestionAsync(cancellationToken).ConfigureAwait(true)
            ?? throw new QuestionNotReadyException();
        string html = page.Html;
        string baseUrl = _browser.Service.CurrentUri?.AbsoluteUri ?? "https://www.cctrcloud.net/";
        Question question = await CallWorkerWithRecoveryAsync<Question>(
            "parseQuestion", new { html, baseUrl }, cancellationToken).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(question.Marker)) question.Marker = page.Marker;
        question.Chapter = page.Chapter;
        question.Course = page.Course;
        question = await _imageResolver.ResolveAsync(question, cancellationToken).ConfigureAwait(true);
        if (!IsCurrentMarker(marker)) return;

        // 新练习可能没有题号，不能沿用上一套的末题进度。
        _session.TrySetProgress(marker.SessionId, page.Current, page.Total, question.Marker);

        if (_session.SavedCount == 0) _services.Workspace.CurrentCourse = question.Course;
        else if (_services.Workspace.CurrentCourse != question.Course) _services.Workspace.CurrentCourse = "";
        int refreshed = _session.RefreshedCount;
        bool added = _session.TryAddQuestion(marker.SessionId, question);
        if (!IsCurrentMarker(marker) || _session.Status != ExtractionStatus.Running) return;
        if (!added)
        {
            _task.AddActivity(_session.RefreshedCount > refreshed
                ? $"已按网页更正答案：{TrimForEvent(question.Title)}"
                : $"跳过重复题：{TrimForEvent(question.Title)}");
        }
        else
        {
            _task.AddActivity($"已保存第 {_session.SavedCount} 题：{TrimForEvent(question.Title)}");
            if (question.MissingChoiceOptions)
            {
                _task.AddActivity($"选项不完整，已跳过 AI 补答，请重新提取：{TrimForEvent(question.Title)}");
            }
            else if (!question.HasAnswer && _task.AiEnabled && !_task.AiNeedsSetup)
            {
                if (_session.IncrementAiPending(marker.SessionId))
                {
                    // 等到本组暂停或导出时再检索，后面的平台原题也能作为依据。
                    _pendingBank ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (_aiBatch?.StopReason is not null) _aiBatch = null;
                    _aiBatch ??= new AiBatch();
                    Track(TrackAnswerAsync(question, FillAiAsync(marker.SessionId, question,
                        _aiCancellation?.Token ?? CancellationToken.None, _pendingBank.Task, _aiBatch)));
                }
            }
        }

        if (TryPauseAtPracticeEnd()) return;
        Track(PersistSessionAsync());

        // 仅在首次翻页前控制速度。切换档位时重算剩余时间，批次加载和重试仍由网页状态决定。
        while (IsCurrentMarker(marker) && _session.Status == ExtractionStatus.Running)
        {
            long elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            int remaining = ExtractionTiming.RemainingDelayMs((ExtractionSpeed)_task.SpeedIndex, elapsed);
            if (remaining == 0) break;
            await Task.Delay(Math.Min(remaining, 100), cancellationToken).ConfigureAwait(true);
        }
        await AdvanceQuestionAsync(marker, page, cancellationToken).ConfigureAwait(true);
    }

    private bool TryPauseAtPracticeEnd(bool browserReportedEnd = false)
    {
        if (!_session.TryPauseAtPracticeEnd(browserReportedEnd)) return false;
        Track(PersistSessionAsync());
        _task.AddActivity($"本组练习已读完，自动暂停。累计保存 {_session.SavedCount} 题");
        return true;
    }

    private async Task AdvanceQuestionAsync(QuestionMarker marker, ActiveQuestionPage page, CancellationToken cancellationToken)
    {
        Guid turnId = Guid.NewGuid();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        bool reportedLoading = false;
        while (IsCurrentMarker(marker) && _session.Status == ExtractionStatus.Running)
        {
            string outcome = await _browser.Service.AdvanceQuestionAsync(turnId, page, cancellationToken).ConfigureAwait(true);
            if (!IsCurrentMarker(marker) || _session.Status != ExtractionStatus.Running) return;
            if (outcome == "moved")
            {
                QueueCurrentQuestion();
                return;
            }
            if (outcome == "end")
            {
                TryPauseAtPracticeEnd(browserReportedEnd: true);
                return;
            }
            if (outcome == "recovering")
                _task.AddActivity($"第 {page.Current} 题后未加载新题，正在回到上一题重试加载");
            if (!reportedLoading && outcome == "preloading" && elapsed.Elapsed.TotalSeconds > 1)
            {
                reportedLoading = true;
                _task.AddActivity($"第 {page.Current} 题已保存，等待网页加载下一批题目");
            }
            if (elapsed.Elapsed.TotalSeconds >= 30)
            {
                _session.Pause();
                Track(PersistSessionAsync());
                string reason = reportedLoading ? "下一批题目未加载完成" : "网页未切换到下一题";
                string message = $"第 {page.Current} 题已保存，{reason}。请在页面恢复后点击继续提取。";
                _services.Diagnostics.Warning($"翻页超时 {page.Current}/{page.Total}，{reason}");
                _task.AddActivity(message, warning: true);
                ShowPausedNotification(message);
                return;
            }
            // 点击后的动画和按钮恢复通常很短。加快确认，长时间加载时降低轮询频率。
            // 仅检查当前页，实际点击和重试仍由桥接器的状态机决定。
            int pollMs = outcome == "clicked" || elapsed.ElapsedMilliseconds < 1500 ? 50 : 200;
            await Task.Delay(pollMs, cancellationToken).ConfigureAwait(true);
        }
    }

    private void ShowPausedNotification(string message) => _services.Notifications.Show(new WorkspaceBannerInfo(
        "提取已暂停", message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
        "继续提取", () => Track(StartAsync())));

    /// <param name="redo">重新作答已有的 AI 答案，不使用保存的答案。</param>
    public async Task FillMissingAnswersAsync(Guid sessionId, int confirmedCount, bool redo = false)
    {
        if (_disposed) return;
        var pending = _resetInProgress || _startGate.CurrentCount == 0 || _exportInProgress || _backfill is not null
            ? [] : _session.BeginAiBackfill(sessionId, confirmedCount, redo);
        if (pending.Count == 0)
        {
            _services.Notifications.Show("未开始补答", "当前任务或题数已变化，请在导出区重新确认。");
            return;
        }

        _aiCancellation?.Cancel();
        var batch = _aiCancellation = _backfill = new CancellationTokenSource();
        var aiBatch = _aiBatch = new AiBatch();
        string action = redo ? "重新作答" : "补全";
        _task.AddActivity($"AI 开始{action} {pending.Count} 道题");
        try
        {
            var bank = Task.FromResult(new QuestionBank(_session.Questions));
            var work = Task.WhenAll(pending.Select(q => TrackAnswerAsync(q, FillAiAsync(sessionId, q, batch.Token, bank, aiBatch, manual: true, redo))));
            Track(work);
            await work;
            if (batch.IsCancellationRequested || sessionId != _session.SessionId) return;
            int failed = _session.AiFailedCount;
            if (aiBatch.StopReason is { } stopReason)
            {
                ShowAiStopped(stopReason, failed);
                return;
            }
            string message = failed == 0 ? $"已{action} {pending.Count} 道题。"
                : $"已{action} {pending.Count - failed} 道题，{failed} 道未完成。{_session.AiProgress.LastFailure}"
                    + (redo ? "未完成的题保留原答案。" : "可在导出区重试。");
            _task.AddActivity(message, warning: failed > 0);
            var redone = pending.Select(QuestionKeyBuilder.Build).ToHashSet();
            var changed = redo ? _session.Questions.Where(q => q.PreviousAnswer is not null
                && redone.Contains(QuestionKeyBuilder.Build(q))).ToList() : [];
            if (redo) message += changed.Count == 0 ? "答案均无变化。" : $"{changed.Count} 道题的答案有变化。";
            _services.Notifications.Show(new WorkspaceBannerInfo(redo ? "重新作答结束" : "AI 补答结束", message, failed == 0
                ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success
                : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                changed.Count > 0 ? "对比新旧答案" : null,
                changed.Count > 0 ? () => Track(AnswerChangesDialog.ShowAsync(changed)) : null, ReturnToWorkspace: false));
        }
        finally
        {
            if (_backfill == batch) _backfill = null;
        }
    }

    private async Task TrackAnswerAsync(Question question, Task work)
    {
        _answerTasks[work] = question;
        try { await work; }
        finally
        {
            _answerTasks.Remove(work);
            if (_waitingAnswers?.Remove(work) == true && _waitingAnswers.Count > 0)
                _task.SetExportWait(_waitingAnswers.Count);
        }
    }

    private async Task FillAiAsync(Guid sessionId, Question question, CancellationToken parentToken,
        Task<QuestionBank> bank, AiBatch batch, bool manual = false, bool redo = false)
    {
        bool succeeded = false;
        string? failure = null;
        try
        {
            var references = await bank.WaitAsync(parentToken).ConfigureAwait(false);
            // 查重、读缓存和检索都会同步读磁盘。整批题同时开始，放到后台线程以免界面停顿。
            var (origin, result) = await Task.Run(() => _services.Answers.ResolveAsync(
                new AnswerRequest(_session, sessionId, batch, references, _services.Settings.LoadAiConfigurationForQueue,
                    _services.Settings.LoadResearchSettings(), redo), question, parentToken), parentToken).ConfigureAwait(false);
            if (origin == AnswerOrigin.Dropped) return;
            succeeded = true;
            _task.AddActivity(origin switch
            {
                AnswerOrigin.Reused => "重复题已沿用现有答案，未请求 AI",
                AnswerOrigin.Cached => "已沿用以前保存的 AI 答案，未请求 AI",
                _ => $"AI 已补全，模型自评 {result!.Confidence:0.00}" + (result.Evidence is { } evidence
                    ? evidence.Supported ? $"，引用 {evidence.Sources.Count} 条资料" : "，未找到资料依据" : ""),
            });
            if (result?.Evidence?.Conflict is { Length: > 0 } conflict)
                _task.AddActivity($"资料数据有差异：{TrimForEvent(question.Title)}。{conflict}", warning: true);
        }
        catch (OperationCanceledException) when (parentToken.IsCancellationRequested) { }
        catch (OperationCanceledException) when (batch.StopReason is not null)
        {
            // 整批已停止，只提示一次原因，不逐题刷屏。
            failure = batch.StopReason;
        }
        catch (Exception exception)
        {
            failure = AiBackfillPresentation.FailureMessage(exception);
            string code = exception is AiHttpException http ? $"HTTP {http.StatusCode}" : exception.GetType().Name;
            _services.Diagnostics.Warning($"AI 补全失败（{code}）{failure}");
            if (batch.StopReason is null) _task.AddActivity(failure, true);
        }
        finally
        {
            if (!parentToken.IsCancellationRequested && batch.TryAnnounceStop())
            {
                _task.AddActivity("AI 补答已停止：" + batch.StopReason, true);
                if (!manual) ShowAiStopped(batch.StopReason!, _session.AiProgress.CanFillCount);
            }
            if (!parentToken.IsCancellationRequested && _session.CompleteAiTask(sessionId, succeeded, failure)
                && ((!manual && batch.StopReason is null) || _session.AiPending % 10 == 0))
                await PersistSessionAsync().ConfigureAwait(false);
            if (!parentToken.IsCancellationRequested && _session.AiPending == 0 && sessionId == _session.SessionId)
                _task.AddActivity("本次补答：" + batch.Stats.Describe());
        }
    }

    private void ShowAiStopped(string reason, int remaining) => _services.Notifications.Show(new WorkspaceBannerInfo(
        "AI 补答已停止", $"{reason}还有 {remaining} 题未补全，题目已保留。处理后可在导出区重试。",
        Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
        "检查 AI 配置", () => App.MainWindow?.ShowAiSettings(), ReturnToWorkspace: false));

    private async Task<T> CallWorkerWithRecoveryAsync<T>(string method, object parameters, CancellationToken cancellationToken)
    {
        try
        {
            return await _services.Worker.CallAsync<T>(method, parameters, cancellationToken).ConfigureAwait(true);
        }
        catch (WorkerCallException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (!_workerRestarted && !cancellationToken.IsCancellationRequested)
        {
            _workerRestarted = true;
            _services.Diagnostics.Warning("Parser Worker 传输异常，尝试重启一次");
            await _services.Worker.StopAsync(CancellationToken.None).ConfigureAwait(true);
            await _services.Worker.StartAsync(cancellationToken).ConfigureAwait(true);
            return await _services.Worker.CallAsync<T>(method, parameters, cancellationToken).ConfigureAwait(true);
        }
    }

    private void OnSessionChanged(object? sender, EventArgs args)
    {
        ExtractionStatus previous = _lastPresentedStatus;
        _lastPresentedStatus = _session.Status;
        if (_session.Status is ExtractionStatus.Paused or ExtractionStatus.Completing)
            ReleaseBank();
        else if (_session.Status == ExtractionStatus.Error)
        {
            _aiCancellation?.Cancel();
            _pendingBank = null;
        }
        RenderPanelState();
        RenderProgress();
        if (_session.Status == ExtractionStatus.Completed && previous != ExtractionStatus.Completed && _backfill is null)
        {
            if (_session.AiFailedCount > 0 && _aiBatch?.StopReason is { } stopReason)
                ShowAiStopped(stopReason, _session.AiFailedCount);
            else if (_session.AiFailedCount > 0)
                _services.Notifications.Show("提取完成，部分答案待补全",
                    $"共 {_session.AiFailedCount} 题未补全。可在任务卡的导出区重试。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            else
                _services.Notifications.Show("提取完成", $"已保存 {_session.SavedCount} 道题目，请在左侧任务卡选择导出格式。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success);
        }
    }

    private void OnExportProgress(object? sender, ExportProgress progress)
    {
        _task.SetExportProgress(progress.Current, progress.Total, progress.Message);
        _task.AddActivity(progress.Message);
    }

    private void OnExportingChanged(object? sender, bool exporting) => _task.SetExporting(exporting);

    private void OnPracticeModeChanged(object? sender, bool enabled)
    {
        bool previous = !enabled;
        try
        {
            AppSettings settings = _services.Settings.Load();
            previous = settings.ExportWithoutAnswers;
            settings.ExportWithoutAnswers = enabled;
            _services.Settings.Save(settings);
            _task.AddActivity(enabled ? "已切换为练习版导出" : "已切换为答案版导出");
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Error("保存练习版设置失败", exception);
            _task.SetPracticeMode(previous);
            _services.Notifications.Show("导出版本未能切换", "仍使用原导出版本，请重试：" + exception.Message,
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }
    }

    private void Track(Task task)
    {
        if (_disposed) return;
        _backgroundTasks.TryAdd(task, 0);
        _ = ObserveAsync(task);
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { _services.Diagnostics.Error("后台任务失败", exception); }
        finally { _backgroundTasks.TryRemove(task, out _); }
    }

    private async Task PersistSessionAsync()
    {
        if (_session.SessionId == Guid.Empty || _session.SavedCount == 0) return;
        ExtractionSessionSnapshot snapshot = _session.Snapshot(_services.Workspace.CurrentCourse);
        try { await _services.History.SaveSessionSnapshotAsync(snapshot).ConfigureAwait(false); }
        catch (Exception exception) { _services.Diagnostics.Warning("历史会话保存失败：" + exception.Message); }
    }

    private async Task PersistCurrentSessionForRestoreAsync()
    {
        if (_session.SessionId == Guid.Empty || _session.SavedCount == 0) return;
        ExtractionSessionSnapshot snapshot = _session.Snapshot(_services.Workspace.CurrentCourse);
        try
        {
            await _services.History.SaveSessionSnapshotAsync(snapshot).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _services.Diagnostics.Error("恢复历史任务前保存当前任务失败", exception);
            throw;
        }
    }

    private long CurrentSessionGeneration => Interlocked.Read(ref _sessionGeneration);

    private void AdvanceSessionGeneration() => Interlocked.Increment(ref _sessionGeneration);

    private bool IsCurrentMarker(QuestionMarker marker)
    {
        return marker.Generation == CurrentSessionGeneration && _session.IsCurrent(marker.SessionId);
    }

    private void PrepareCancellationSources()
    {
        if (_extractionCancellation is null || _extractionCancellation.IsCancellationRequested)
        {
            _extractionCancellation = new CancellationTokenSource();
        }

        if (_aiCancellation is null || _aiCancellation.IsCancellationRequested)
        {
            _aiCancellation = new CancellationTokenSource();
        }
    }

    private void ApplyPageState(BrowserPageState state)
    {
        _loginPage = state.IsLogin;
        _practiceReady = state.IsPracticeReady && !_browserRecovering;
        RenderPanelState();
    }

    private void RenderPanelState()
    {
        _task.ApplySnapshot(new TaskSnapshot(
            _session.Status,
            _session.SavedCount,
            _practiceReady,
            _browserRecovering,
            _loginPage,
            _session.IsPausedAtPracticeEnd));
    }

    private void RenderProgress() => _task.SetProgress(_session.Current, _session.Total, _session.AiProgress);

    private static string ReadString(JsonElement root, string property)
        => root.TryGetProperty(property, out JsonElement value) ? value.GetString() ?? "" : "";

    private static bool ReadBoolean(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out JsonElement value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(value.GetString(), out bool parsed) && parsed,
            _ => false,
        };
    }

    private static string TrimForEvent(string value)
    {
        if (value.Contains("![img]<", StringComparison.Ordinal))
            value = System.Text.RegularExpressions.Regex.Replace(value, @"!\[img\]<[^>]*>", "[图片]");
        return value.Length <= 30 ? value : value[..30] + "…";
    }

    private sealed record QuestionMarker(Guid SessionId, long Generation, int Attempt);

    private sealed class QuestionNotReadyException() : Exception("active question is not ready");
}
