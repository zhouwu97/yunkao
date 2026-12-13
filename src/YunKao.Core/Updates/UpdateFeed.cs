using System.Net;
using System.Net.Http.Headers;

namespace YunKao.Core.Updates;

public sealed record UpdateCheckResult(ReleaseInfo? Latest, bool IsNewer, string? GiteeError, string? GitHubError)
{
    /// <summary>两个源都失败（不是「没有新版本」）。</summary>
    public bool Failed => Latest is null && GiteeError is not null && GitHubError is not null;

    public string? ErrorMessage => Failed ? $"Gitee：{GiteeError}；GitHub：{GitHubError}" : null;
}

/// <summary>
/// 先查国内访问更稳的 Gitee，失败或没有新版本再查 GitHub。
/// 两边都可用时取版本更高的那个；版本相同优先 Gitee（下载更快）。
/// </summary>
public sealed class UpdateFeed
{
    public const string GiteeRepository = "chunhezi/yunkao";
    public const string GitHubRepository = "zhouwu97/yunkao";
    public const string UserAgent = "YunKaoDesktop-Updater";
    private const int MaxListBytes = 4 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly Uri _giteeApi;
    private readonly Uri _githubApi;
    private readonly string _giteeRepository;

    public UpdateFeed(HttpClient http, Uri? giteeApi = null, Uri? githubApi = null, string giteeRepository = GiteeRepository)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _giteeRepository = giteeRepository;
        _giteeApi = giteeApi ?? new Uri($"https://gitee.com/api/v5/repos/{giteeRepository}/releases?page=1&per_page=30&direction=desc");
        _githubApi = githubApi ?? new Uri($"https://api.github.com/repos/{GitHubRepository}/releases?per_page=30");
    }

    public TimeSpan GiteeTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan GitHubTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Gitee 已确认无新版本时，GitHub 只作补充检查，用更短的超时避免手动检查久等。</summary>
    public TimeSpan GitHubConfirmTimeout { get; init; } = TimeSpan.FromSeconds(8);

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        ReleaseInfo? gitee = null;
        string? giteeError = null;
        try
        {
            string? json = await GetListAsync(_giteeApi, "application/json", GiteeTimeout, cancellationToken).ConfigureAwait(false);
            gitee = json is null ? null : ReleaseParser.ParseGitee(json, _giteeRepository);
            if (gitee is null) giteeError = "没有找到正式版 Release";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            giteeError = Describe(exception);
        }

        if (gitee is not null && VersionComparer.IsNewer(gitee.Version, currentVersion) && gitee.CanAutoUpdate)
        {
            return new UpdateCheckResult(gitee, true, null, null);
        }

        ReleaseInfo? github = null;
        string? githubError = null;
        try
        {
            TimeSpan timeout = gitee is null ? GitHubTimeout : GitHubConfirmTimeout;
            string? json = await GetListAsync(_githubApi, "application/vnd.github+json", timeout, cancellationToken).ConfigureAwait(false);
            github = json is null ? null : ReleaseParser.ParseGitHub(json);
            if (github is null) githubError = "没有找到正式版 Release";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            githubError = Describe(exception);
        }

        ReleaseInfo? best = Choose(gitee, github);
        bool newer = best is not null && VersionComparer.IsNewer(best.Version, currentVersion);
        return new UpdateCheckResult(best, newer,
            gitee is null ? giteeError : null,
            github is null ? githubError : null);
    }

    /// <summary>版本更高者优先；同版本时能自动更新的优先，再优先 Gitee。</summary>
    private static ReleaseInfo? Choose(ReleaseInfo? gitee, ReleaseInfo? github)
    {
        if (gitee is null) return github;
        if (github is null) return gitee;
        int compare = VersionComparer.Compare(gitee.Version, github.Version);
        if (compare != 0) return compare > 0 ? gitee : github;
        if (gitee.CanAutoUpdate != github.CanAutoUpdate) return gitee.CanAutoUpdate ? gitee : github;
        return gitee;
    }

    private async Task<string?> GetListAsync(Uri uri, string accept, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, "1.0"));
        try
        {
            using HttpResponseMessage response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxListBytes)
                throw new InvalidDataException("Release 列表过大");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeoutSource.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeoutSource.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxListBytes) throw new InvalidDataException("Release 列表过大");
            }
            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"连接超时（{timeout.TotalSeconds:0} 秒）");
        }
    }

    private static string Describe(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
        HttpRequestException http => "网络不可用：" + (http.InnerException?.Message ?? http.Message),
        TimeoutException timeout => timeout.Message,
        System.Text.Json.JsonException => "返回内容无法解析",
        _ => exception.Message,
    };
}
