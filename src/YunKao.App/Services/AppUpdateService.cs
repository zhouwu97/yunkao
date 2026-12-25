using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using YunKao.Core.Services;
using YunKao.Core.Updates;

namespace YunKao.Services;

public enum UpdatePhase
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Ready,
    Failed,
}

/// <summary>上一次 apply-update.ps1 的结果，由脚本写入，下次启动时读取并提示。</summary>
public sealed record UpdateApplyResult(bool Success, string Version, string Message);

/// <summary>
/// 应用内更新：双源检查、测速选源、并行下载与合并校验、解压验证，
/// 最后交给独立的 apply-update.ps1 在主程序退出后替换文件并重启。
/// 事件可能在后台线程触发，界面需自行切回 UI 线程。
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(8);
    private readonly HttpClient _http;
    private readonly UpdateFeed _feed;
    private readonly UpdateCheckStateStore _store = new();
    private readonly DiagnosticLog _diagnostics;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _stateGate = new();
    private UpdateCheckState _state;
    private CancellationTokenSource? _downloadCancellation;
    private long _lastProgressTick;

    private static HttpClient CreateClient(bool useProxy) => new(new SocketsHttpHandler
        {
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    public AppUpdateService(DiagnosticLog diagnostics)
    {
        _diagnostics = diagnostics;
        _http = CreateClient(useProxy: true);
        _feed = new UpdateFeed(_http, EnvironmentUri("YUNKAO_UPDATE_GITEE_API"), EnvironmentUri("YUNKAO_UPDATE_GITHUB_API"));
        CurrentVersion = ResolveCurrentVersion();
        UpdatesRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YunKaoDesktop", "updates");

        _state = _store.Load();
        if (UpdateCheckStateStore.NoteRunningVersion(_state, CurrentVersion, DateTimeOffset.UtcNow)) TrySaveState();
        if (_state.CachedRelease is { } cached && VersionComparer.IsNewer(cached.Version, CurrentVersion))
        {
            Available = cached;
            Phase = UpdatePhase.Available;
        }
    }

    public event EventHandler? Changed;

    public string CurrentVersion { get; }
    public string UpdatesRoot { get; }
    public UpdatePhase Phase { get; private set; } = UpdatePhase.Idle;

    /// <summary>比当前版本新的 Release；没有新版本时为 null。</summary>
    public ReleaseInfo? Available { get; private set; }
    public UpdateProgress? Progress { get; private set; }
    public string? LastError { get; private set; }
    public string? ReadyPackageRoot { get; private set; }
    public string? ReadyZipPath { get; private set; }

    public DateTimeOffset? LastCheckedUtc
    {
        get { lock (_stateGate) return _state.LastSuccessUtc ?? _state.LastAttemptUtc; }
    }

    public bool LastCheckFailed
    {
        get { lock (_stateGate) return _state.LastFailed; }
    }

    /// <summary>最近一次成功检查得到的来源（Gitee / GitHub）。</summary>
    public string? LastSource
    {
        get { lock (_stateGate) return Available?.Source ?? _state.CachedRelease?.Source; }
    }

    public bool IsBusy => Phase is UpdatePhase.Checking or UpdatePhase.Downloading;

    // ---------------- 检查 ----------------

    /// <summary>手动检查不受节流；后台检查由 <see cref="RunStartupCheckAsync"/> 决定是否到期。</summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (Phase is UpdatePhase.Downloading or UpdatePhase.Ready) return;
        if (!await _checkGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            SetPhase(UpdatePhase.Checking, clearError: true);
            UpdateCheckResult result = await _feed.CheckAsync(CurrentVersion, cancellationToken).ConfigureAwait(false);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (_stateGate)
            {
                if (result.Failed) UpdateCheckStateStore.RecordFailure(_state, now);
                else UpdateCheckStateStore.RecordSuccess(_state, now, result.Latest);
            }
            TrySaveState();

            if (result.Failed)
            {
                LastError = "检查更新失败：" + result.ErrorMessage;
                _diagnostics.Warning(LastError);
                SetPhase(Available is null ? UpdatePhase.Failed : UpdatePhase.Available);
                return;
            }

            Available = result.IsNewer ? result.Latest : null;
            if (Available is not null)
                _diagnostics.Info($"发现新版本 v{Available.Version}（来自 {Available.Source}）");
            SetPhase(Available is null ? UpdatePhase.UpToDate : UpdatePhase.Available);
        }
        catch (OperationCanceledException)
        {
            SetPhase(Available is null ? UpdatePhase.Idle : UpdatePhase.Available);
        }
        catch (Exception exception)
        {
            LastError = "检查更新失败：" + exception.Message;
            _diagnostics.Error("检查更新失败", exception);
            SetPhase(Available is null ? UpdatePhase.Failed : UpdatePhase.Available);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    /// 启动后静默检查（遵循 24 h / 6 h 节流），有应当提示的新版本时调用 prompt。
    /// 弹窗结果由 <see cref="SnoozePrompt"/> 或 <see cref="SkipVersion"/> 记录。
    /// </summary>
    public async Task RunStartupCheckAsync(bool autoCheckEnabled, Action<ReleaseInfo> prompt)
    {
        try
        {
            CleanupStaleDownloads();
            if (!autoCheckEnabled) return;
            await Task.Delay(StartupDelay).ConfigureAwait(false);
            bool due;
            lock (_stateGate) due = UpdateCheckStateStore.IsAutoCheckDue(_state, DateTimeOffset.UtcNow);
            if (due) await CheckAsync().ConfigureAwait(false);

            if (Available is not { } release) return;
            bool shouldPrompt;
            lock (_stateGate) shouldPrompt = UpdateCheckStateStore.ShouldPrompt(_state, release, CurrentVersion, DateTimeOffset.UtcNow);
            if (shouldPrompt) prompt(release);
        }
        catch (Exception exception)
        {
            _diagnostics.Warning("后台检查更新失败：" + exception.Message);
        }
    }

    public void SnoozePrompt()
    {
        lock (_stateGate) UpdateCheckStateStore.Snooze(_state, DateTimeOffset.UtcNow);
        TrySaveState();
    }

    public void SkipVersion(string version)
    {
        lock (_stateGate) _state.SkippedVersion = version;
        TrySaveState();
    }

    // ---------------- 下载 ----------------

    public async Task DownloadAsync(bool useProxy = true)
    {
        if (Available is not { CanAutoUpdate: true } release || Phase != UpdatePhase.Available) return;
        var cancellation = new CancellationTokenSource();
        _downloadCancellation = cancellation;
        string workDirectory = WorkDirectoryFor(release.Version);
        Progress = new UpdateProgress(UpdateStage.Checksum, 0, release.TotalSize, 0, release.DownloadAssets.Count, 0);
        SetPhase(UpdatePhase.Downloading, clearError: true);
        try
        {
            var reporter = new ProgressReporter(this);
            using var directClient = useProxy ? null : CreateClient(useProxy: false);
            var downloader = new UpdateDownloader(directClient ?? _http);
            string zipPath = await downloader.DownloadAsync(release, workDirectory, reporter, cancellation.Token).ConfigureAwait(false);
            Progress = Progress with { Stage = UpdateStage.Extracting };
            RaiseChanged();
            string staging = Path.Combine(workDirectory, "staging");
            string root = await Task.Run(() => UpdatePackage.ExtractAndLocate(zipPath, staging, release.Version), cancellation.Token)
                .ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            ReadyZipPath = zipPath;
            ReadyPackageRoot = root;
            _diagnostics.Info($"新版本 v{release.Version} 已下载并通过 SHA256 校验（来自 {Progress.Source ?? release.Source}）");
            SetPhase(UpdatePhase.Ready);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            TryDeleteDirectory(workDirectory);
            LastError = "已取消下载";
            SetPhase(UpdatePhase.Available);
        }
        catch (Exception exception)
        {
            TryDeleteDirectory(workDirectory);
            LastError = "下载更新失败：" + exception.Message;
            _diagnostics.Error("下载更新失败", exception);
            SetPhase(UpdatePhase.Available);
        }
        finally
        {
            _downloadCancellation = null;
            cancellation.Dispose();
        }
    }

    public void CancelDownload()
    {
        try { _downloadCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private sealed class ProgressReporter(AppUpdateService owner) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value)
        {
            bool stageChanged = owner.Progress?.Stage != value.Stage;
            owner.Progress = value;
            long now = Environment.TickCount64;
            // 进度事件节流到每秒约 8 次，阶段切换立即刷新。
            if (!stageChanged && value.Stage == UpdateStage.Downloading && now - owner._lastProgressTick < 120) return;
            owner._lastProgressTick = now;
            owner.RaiseChanged();
        }
    }

    // ---------------- 安装 ----------------

    /// <summary>
    /// 识别安装根目录：程序运行在 ...\app\ 下，且上一级有 YunKao.exe，两处都可写。
    /// 开发环境或目录不可写时返回 null 并给出原因。
    /// </summary>
    public string? ResolveInstallRoot(out string reason)
    {
        string baseDirectory = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        string? root = Path.GetDirectoryName(baseDirectory);
        if (!string.Equals(Path.GetFileName(baseDirectory), UpdatePackage.AppDirectoryName, StringComparison.OrdinalIgnoreCase)
            || root is null
            || !File.Exists(Path.Combine(root, UpdatePackage.LauncherFileName)))
        {
            reason = "当前不是发布包目录（开发环境运行），无法自动替换程序文件。";
            return null;
        }
        foreach (string directory in new[] { root, baseDirectory })
        {
            string probe = Path.Combine(directory, $".yunkao-write-test-{Guid.NewGuid():N}");
            try
            {
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception)
            {
                reason = $"没有写入权限：{directory}。可以把软件解压到「文档」等可写位置，或手动解压新版本覆盖。";
                return null;
            }
        }
        reason = "";
        return root;
    }

    /// <summary>启动隐藏窗口的 apply-update.ps1；成功后调用方应立即退出主程序。</summary>
    public bool TryStartInstall(out string error)
    {
        error = "";
        if (Phase != UpdatePhase.Ready || ReadyPackageRoot is null || Available is null)
        {
            error = "安装包尚未就绪。";
            return false;
        }
        string? installRoot = ResolveInstallRoot(out string reason);
        if (installRoot is null)
        {
            error = reason;
            return false;
        }
        try
        {
            Directory.CreateDirectory(UpdatesRoot);
            string bundledScript = Path.Combine(AppContext.BaseDirectory, "Scripts", "apply-update.ps1");
            string script = Path.Combine(UpdatesRoot, "apply-update.ps1");
            File.Copy(bundledScript, script, overwrite: true);
            TryDeleteFile(ResultPath);

            string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var startInfo = new ProcessStartInfo(File.Exists(powershell) ? powershell : "powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = UpdatesRoot,
            };
            foreach (string argument in new[]
            {
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden",
                "-File", script,
                "-InstallRoot", installRoot,
                "-PackageRoot", ReadyPackageRoot,
                "-ProcessId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-Version", Available.Version,
                "-WorkDir", WorkDirectoryFor(Available.Version),
                "-ResultPath", ResultPath,
                "-LogPath", Path.Combine(UpdatesRoot, "apply-update.log"),
            })
            {
                startInfo.ArgumentList.Add(argument);
            }
            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                error = "无法启动更新程序。";
                return false;
            }
            _diagnostics.Info($"已启动更新程序，准备替换为 v{Available.Version}");
            return true;
        }
        catch (Exception exception)
        {
            error = "无法启动更新程序：" + exception.Message;
            _diagnostics.Error("启动更新程序失败", exception);
            return false;
        }
    }

    /// <summary>读取并删除上一次更新脚本留下的结果。</summary>
    public UpdateApplyResult? ConsumeLastApplyResult()
    {
        try
        {
            if (!File.Exists(ResultPath)) return null;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(ResultPath));
            JsonElement root = document.RootElement;
            var result = new UpdateApplyResult(
                root.TryGetProperty("success", out JsonElement success) && success.ValueKind == JsonValueKind.True,
                root.TryGetProperty("version", out JsonElement version) ? version.GetString() ?? "" : "",
                root.TryGetProperty("message", out JsonElement message) ? message.GetString() ?? "" : "");
            TryDeleteFile(ResultPath);
            if (result.Success) _diagnostics.Info($"已更新到 v{result.Version}");
            else _diagnostics.Warning($"上次更新到 v{result.Version} 失败，已恢复原版本：{result.Message}");
            return result;
        }
        catch (Exception exception)
        {
            TryDeleteFile(ResultPath);
            _diagnostics.Warning("读取更新结果失败：" + exception.Message);
            return null;
        }
    }

    public string ResultPath => Path.Combine(UpdatesRoot, "last-result.json");

    public void Dispose()
    {
        CancelDownload();
        _http.Dispose();
        _checkGate.Dispose();
    }

    // ---------------- 工具 ----------------

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024 / 1024:0.00} GB",
        >= 1024L * 1024 => $"{bytes / 1024d / 1024:0.0} MB",
        >= 1024 => $"{bytes / 1024d:0} KB",
        _ => $"{bytes} B",
    };

    private string WorkDirectoryFor(string version) => Path.Combine(UpdatesRoot, "v" + VersionComparer.Normalize(version));

    /// <summary>删除已经不需要的旧版本下载目录（不高于当前版本，或不再是最新可用版本）。</summary>
    private void CleanupStaleDownloads()
    {
        try
        {
            if (!Directory.Exists(UpdatesRoot)) return;
            foreach (string directory in Directory.GetDirectories(UpdatesRoot, "v*"))
            {
                string version = Path.GetFileName(directory)[1..];
                bool keep = Available is { } available
                    && VersionComparer.Compare(version, available.Version) == 0
                    && Phase is UpdatePhase.Downloading or UpdatePhase.Ready;
                if (!keep) TryDeleteDirectory(directory);
            }
        }
        catch (Exception exception)
        {
            _diagnostics.Warning("清理旧更新文件失败：" + exception.Message);
        }
    }

    private void SetPhase(UpdatePhase phase, bool clearError = false)
    {
        Phase = phase;
        if (clearError) LastError = null;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private void TrySaveState()
    {
        try
        {
            lock (_stateGate) _store.Save(_state);
        }
        catch (Exception exception)
        {
            _diagnostics.Warning("保存更新检查状态失败：" + exception.Message);
        }
    }

    private static string ResolveCurrentVersion()
    {
        Version? version = typeof(AppUpdateService).Assembly.GetName().Version;
        if (version is not null) return $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        string? informational = typeof(AppUpdateService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return VersionComparer.Normalize(informational ?? "0.0.0");
    }

    private static Uri? EnvironmentUri(string name)
        => Uri.TryCreate(Environment.GetEnvironmentVariable(name), UriKind.Absolute, out Uri? uri) ? uri : null;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
