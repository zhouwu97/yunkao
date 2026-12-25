using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using YunKao.Core.Models;
using YunKao.Core.Presentation;
using YunKao.Core.Services;

namespace YunKao.ViewModels;

/// <summary>提取任务控制器对界面暴露的操作。</summary>
public interface ITaskActions
{
    void Start();
    void TogglePause();
    void Stop();
    void CancelExportWait();
    void Clear();
    void Restart();
    void RestoreInterrupted();
    void Export(string format);
    void ExportDefault();
    void SetPracticeMode(bool enabled);
    void SetExtractionSpeed(ExtractionSpeed speed);
    void SetAiEnabled(bool enabled);
}

public sealed record ActivityEntry(string Time, string Message, bool IsWarning);

/// <summary>
/// 当前提取任务的界面状态。应用级单例：页面销毁重建都绑定同一份状态。
/// 所有更新方法都可以在任意线程调用，内部统一切回 UI 线程。
/// </summary>
public sealed class TaskViewModel : ObservableObject
{
    private const int ActivityLimit = 80;
    private ITaskActions? _actions;
    private TaskPresentationState _presentation = TaskPresentation.From(default);
    private TaskSnapshot _snapshot;
    private int _current;
    private int _total;
    private AiProgress _aiProgress;
    private bool _isStarting;
    private bool _isExporting;
    private int _waitingAnswerCount;
    private string _exportStateText = "待机";
    private bool _practiceMode;
    private ExtractionSpeed _speed;
    private int? _interruptedCount;
    private AppSettings _settings = new();
    private AiPresentation _ai = new("读取中", "");

    public TaskViewModel()
    {
        PrimaryCommand = new RelayCommand(ExecutePrimary, () => !_isStarting && _presentation.IsActionEnabled && _actions is not null
            && (_presentation.PrimaryAction != TaskPrimaryAction.Export || CanExport));
        StopCommand = new RelayCommand(() => _actions?.Stop(), () => _presentation.ShowStop);
        CancelExportWaitCommand = new RelayCommand(() => _actions?.CancelExportWait());
        ClearCommand = new RelayCommand(() => _actions?.Clear(), () => !_isStarting && _presentation.CanClear);
        RestartCommand = new RelayCommand(() => _actions?.Restart(), () => !_isStarting && _presentation.CanRestart);
        RestoreCommand = new RelayCommand(() => _actions?.RestoreInterrupted(), () => !_isStarting && HasInterrupted);
        ExportCommand = new RelayCommand(
            parameter => _actions?.Export(parameter?.ToString() ?? "pdf"),
            _ => CanExport);
    }

    public DispatcherQueue? Dispatcher { get; set; }

    public ObservableCollection<ActivityEntry> Activity { get; } = [];

    public RelayCommand PrimaryCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand CancelExportWaitCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand RestartCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand ExportCommand { get; }

    // ---- 面板文案（来自 TaskPresentation） ----
    public string Glyph => _presentation.Glyph;
    public string StateText => _presentation.StateText;
    public string StepText => _presentation.StepText;
    public string HintText => WaitingForAnswers
        ? $"正在等待 AI 补答 {_waitingAnswerCount} 题，完成后自动导出"
        : AiPending > 0 && !_snapshot.IsPausedAtPracticeEnd
        ? $"AI 还需处理 {AiPending} 题。现在导出答案版会等补答完成"
        : _presentation.HintText;
    public string ActionLabel
    {
        get
        {
            if (_isStarting) return "正在准备提取…";
            if (_isExporting && _presentation.PrimaryAction == TaskPrimaryAction.Export) return "正在导出…";
            return _presentation.ActionLabel;
        }
    }
    public bool ShowPrimaryAction => _isStarting || _presentation.IsActionEnabled;
    public TaskActionTone Tone => _presentation.Tone;
    public bool ShowStop => _presentation.ShowStop;
    public int SpeedIndex
    {
        get => (int)_speed;
        set
        {
            var speed = (ExtractionSpeed)value;
            if (_speed != speed && Enum.IsDefined(speed)) _actions?.SetExtractionSpeed(speed);
        }
    }

    public void ApplySpeed(ExtractionSpeed speed) => Post(() =>
    {
        _speed = speed;
        OnPropertyChanged(nameof(SpeedIndex));
    });
    public string StopLabel => _presentation.StopLabel;
    public bool CanClear => _presentation.CanClear;
    public bool CanRestart => _presentation.CanRestart;
    public TaskStatusKind StatusKind => _presentation.StatusKind;
    /// <summary>等待登录或进入练习页时，速度与补答设置还用不上。</summary>
    public bool ShowTaskOptions => StatusKind != TaskStatusKind.Waiting;
    public string StatusLabel => _presentation.StatusLabel;

    // ---- 进度 ----
    public int SavedCount => _snapshot.SavedCount;
    public bool HasQuestions => _snapshot.SavedCount > 0;
    public int Current => _current;
    public int Total => _total;
    public int AiPending => _aiProgress.Pending;
    public bool HasProgress => _total > 0;
    public double ProgressPercent => _total > 0 ? Math.Clamp(_current * 100d / _total, 0, 100) : 0;
    public string ProgressText => _total > 0 || SavedCount > 0
        ? $"已保存 {SavedCount} 题 · AI 待处理 {AiPending}"
        : "尚未开始";

    // ---- 导出 ----
    public bool IsExporting => _isExporting;
    public bool CanExport => HasQuestions && !_isExporting && !WaitingForAnswers;
    public bool WaitingForAnswers => _waitingAnswerCount > 0;
    public string ExportStateText => _exportStateText;
    public string ExportVersionText => _practiceMode ? "练习版 · 隐藏答案与解析" : "答案版 · 包含答案与解析";

    public bool PracticeMode
    {
        get => _practiceMode;
        set
        {
            if (!SetProperty(ref _practiceMode, value)) return;
            OnPropertyChanged(nameof(ExportVersionText));
            _actions?.SetPracticeMode(value);
        }
    }

    // ---- 中断恢复 ----
    public bool HasInterrupted => _interruptedCount is > 0 && !HasQuestions && _snapshot.Status == ExtractionStatus.Idle;
    public string RestoreLabel => _interruptedCount is > 0 ? $"恢复上次任务（{_interruptedCount} 题）" : "恢复上次任务";

    // ---- AI ----
    public bool AiEnabled
    {
        get => _settings.AiEnabled;
        set
        {
            if (value != _settings.AiEnabled) _actions?.SetAiEnabled(value);
        }
    }
    public bool AiNeedsSetup => AiEnabled && (!_settings.AiKeySaved || string.IsNullOrWhiteSpace(_settings.AiModel)
        || string.IsNullOrWhiteSpace(_settings.AiBaseUrl));
    public string AiStatus => _ai.Status;
    public string AiDetail => _ai.Detail;
    public AiBackfillPresentation Backfill => AiBackfillPresentation.From(
        _aiProgress, _snapshot.Status, _isStarting || _isExporting || WaitingForAnswers);
    public bool CanRedoAnswers => AiBackfillPresentation.CanRedo(
        _aiProgress, _snapshot.Status, _isStarting || _isExporting || WaitingForAnswers);

    public void Attach(ITaskActions actions)
    {
        _actions = actions;
        Post(RefreshCommands);
    }

    public void Detach(ITaskActions actions)
    {
        if (ReferenceEquals(_actions, actions)) _actions = null;
        Post(RefreshCommands);
    }

    public void ApplySnapshot(TaskSnapshot snapshot) => Post(() =>
    {
        bool savedChanged = snapshot.SavedCount != _snapshot.SavedCount;
        _snapshot = snapshot;
        OnPropertyChanged(nameof(HasInterrupted));
        _presentation = TaskPresentation.From(snapshot);
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(StepText));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(ActionLabel));
        OnPropertyChanged(nameof(ShowPrimaryAction));
        OnPropertyChanged(nameof(Tone));
        OnPropertyChanged(nameof(ShowStop));
        OnPropertyChanged(nameof(StopLabel));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(CanRestart));
        OnPropertyChanged(nameof(StatusKind));
        OnPropertyChanged(nameof(ShowTaskOptions));
        OnPropertyChanged(nameof(StatusLabel));
        if (savedChanged)
        {
            OnPropertyChanged(nameof(SavedCount));
            OnPropertyChanged(nameof(HasQuestions));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(ProgressText));
            if (!_isExporting) SetExportState(HasQuestions ? "就绪" : "待机");
        }
        RefreshCommands();
    });

    public void SetStarting(bool starting) => Post(() =>
    {
        if (_isStarting == starting) return;
        _isStarting = starting;
        OnPropertyChanged(nameof(ActionLabel));
        OnPropertyChanged(nameof(ShowPrimaryAction));
        RefreshCommands();
    });

    public void SetProgress(int current, int total, AiProgress progress) => Post(() =>
    {
        _current = current;
        _total = total;
        _aiProgress = progress;
        RefreshAiStatus();
        OnPropertyChanged(nameof(Backfill));
        OnPropertyChanged(nameof(CanRedoAnswers));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Total));
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(AiPending));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressText));
    });

    public void SetExportWait(int count) => Post(() =>
    {
        _waitingAnswerCount = count;
        OnPropertyChanged(nameof(WaitingForAnswers));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(HintText));
        SetExportState(WaitingForAnswers ? "等待 AI" : _isExporting ? "正在导出…" : "就绪");
        RefreshCommands();
    });

    public void SetExporting(bool exporting) => Post(() =>
    {
        _isExporting = exporting;
        OnPropertyChanged(nameof(IsExporting));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(ActionLabel));
        SetExportState(exporting ? "正在导出…" : HasQuestions ? "就绪" : "待机");
        RefreshCommands();
    });

    public void SetExportProgress(int current, int total, string message)
        => Post(() => SetExportState(total > 0 ? $"{current}/{total}" : message));

    /// <summary>从配置同步练习版开关，不回写配置。</summary>
    public void SetPracticeMode(bool enabled) => Post(() =>
    {
        if (_practiceMode == enabled) return;
        _practiceMode = enabled;
        OnPropertyChanged(nameof(PracticeMode));
        OnPropertyChanged(nameof(ExportVersionText));
    });

    public void SetInterrupted(int? questionCount) => Post(() =>
    {
        _interruptedCount = questionCount is > 0 ? questionCount : null;
        OnPropertyChanged(nameof(HasInterrupted));
        OnPropertyChanged(nameof(RestoreLabel));
        RestoreCommand.NotifyCanExecuteChanged();
    });

    public void ApplyAiSettings(AppSettings settings) => Post(() =>
    {
        _settings = settings;
        RefreshAiToggle();
        OnPropertyChanged(nameof(AiNeedsSetup));
        RefreshAiStatus();
    });

    public void RefreshAiToggle() => Post(() => OnPropertyChanged(nameof(AiEnabled)));

    private void RefreshAiStatus()
    {
        var next = AiPresentation.From(_settings, _aiProgress);
        if (_ai == next) return;
        _ai = next;
        OnPropertyChanged(nameof(AiStatus));
        OnPropertyChanged(nameof(AiDetail));
    }

    public void AddActivity(string message, bool warning = false) => Post(() =>
    {
        Activity.Insert(0, new ActivityEntry(DateTime.Now.ToString("HH:mm:ss"), message, warning));
        while (Activity.Count > ActivityLimit) Activity.RemoveAt(Activity.Count - 1);
    });

    private void ExecutePrimary()
    {
        if (_actions is null) return;
        switch (_presentation.PrimaryAction)
        {
            case TaskPrimaryAction.Start:
                _actions.Start();
                break;
            case TaskPrimaryAction.Pause:
            case TaskPrimaryAction.Resume:
                _actions.TogglePause();
                break;
            case TaskPrimaryAction.Export:
                _actions.ExportDefault();
                break;
            case TaskPrimaryAction.Restart:
                _actions.Restart();
                break;
        }
    }

    private void SetExportState(string text)
    {
        if (_exportStateText == text) return;
        _exportStateText = text;
        OnPropertyChanged(nameof(ExportStateText));
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(Backfill));
        OnPropertyChanged(nameof(CanRedoAnswers));
        PrimaryCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        RestoreCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
    }

    private void Post(Action action)
    {
        DispatcherQueue? dispatcher = Dispatcher;
        if (dispatcher is null || dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }
}
