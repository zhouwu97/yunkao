using System.Text;
using System.Text.Json;

namespace YunKao.Core.Updates;

public sealed class UpdateCheckState
{
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public DateTimeOffset? LastAttemptUtc { get; set; }
    public bool LastFailed { get; set; }

    /// <summary>刚升级到新版本后的一段时间内不主动弹横幅打扰。</summary>
    public DateTimeOffset? NotBeforeUtc { get; set; }

    /// <summary>已经弹过横幅的版本，每个新版本只提示一次。</summary>
    public string? PromptedVersion { get; set; }

    /// <summary>上次运行的程序版本，用来识别「刚完成升级」。</summary>
    public string? LastRunVersion { get; set; }

    /// <summary>最近一次查到的 Release（可能不比当前版本新）。</summary>
    public ReleaseInfo? CachedRelease { get; set; }
}

/// <summary>
/// 更新检查的持久化状态与节流规则：成功后 24 小时再静默检查，失败后 6 小时重试；
/// 手动「检查更新」不受节流限制。
/// </summary>
public sealed class UpdateCheckStateStore
{
    public static readonly TimeSpan SuccessInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan FailureInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan QuietAfterUpgrade = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _gate = new();

    public UpdateCheckStateStore(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YunKaoDesktop", "update-check.json");
    }

    public string Path { get; }

    public UpdateCheckState Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(Path))
                {
                    return JsonSerializer.Deserialize<UpdateCheckState>(File.ReadAllText(Path), JsonOptions) ?? new UpdateCheckState();
                }
            }
            catch
            {
                // 状态文件损坏时按首次检查处理，不影响启动。
            }
            return new UpdateCheckState();
        }
    }

    public void Save(UpdateCheckState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            string? directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = Path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonOptions), Encoding.UTF8);
            File.Move(temp, Path, true);
        }
    }

    /// <summary>后台静默检查是否到期。</summary>
    public static bool IsAutoCheckDue(UpdateCheckState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.LastAttemptUtc is not { } attempt) return true;
        if (attempt > now) return true; // 系统时间被调回过，重新检查。
        if (state.LastFailed) return now - attempt >= FailureInterval;
        DateTimeOffset reference = state.LastSuccessUtc ?? attempt;
        return now - reference >= SuccessInterval;
    }

    public static void RecordSuccess(UpdateCheckState state, DateTimeOffset now, ReleaseInfo? latest)
    {
        state.LastAttemptUtc = now;
        state.LastSuccessUtc = now;
        state.LastFailed = false;
        if (latest is not null) state.CachedRelease = latest;
    }

    public static void RecordFailure(UpdateCheckState state, DateTimeOffset now)
    {
        state.LastAttemptUtc = now;
        state.LastFailed = true;
    }

    /// <summary>
    /// 记录本次运行的版本。版本与上次不同（刚升级或首次安装）时，24 小时内不主动弹横幅。
    /// 返回值表示是否发生了变化，需要保存。
    /// </summary>
    public static bool NoteRunningVersion(UpdateCheckState state, string currentVersion, DateTimeOffset now)
    {
        string normalized = VersionComparer.Normalize(currentVersion);
        if (string.Equals(state.LastRunVersion, normalized, StringComparison.OrdinalIgnoreCase)) return false;
        bool upgraded = !string.IsNullOrWhiteSpace(state.LastRunVersion);
        state.LastRunVersion = normalized;
        if (upgraded) state.NotBeforeUtc = now + QuietAfterUpgrade;
        if (state.CachedRelease is { } cached && !VersionComparer.IsNewer(cached.Version, normalized))
        {
            state.CachedRelease = null;
        }
        return true;
    }

    /// <summary>是否应当为这个版本弹出一次横幅。</summary>
    public static bool ShouldPrompt(UpdateCheckState state, ReleaseInfo release, string currentVersion, DateTimeOffset now)
    {
        if (!VersionComparer.IsNewer(release.Version, currentVersion)) return false;
        if (string.Equals(state.PromptedVersion, release.Version, StringComparison.OrdinalIgnoreCase)) return false;
        return state.NotBeforeUtc is not { } notBefore || now >= notBefore;
    }
}
