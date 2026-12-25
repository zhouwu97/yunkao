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
/// 并行查询两站，优先取最新正式版。同版本保留两个下载源，下载时再测速。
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

    /// <summary>一站已返回正式版时，限制等待另一站的时间。</summary>
    public TimeSpan ConfirmTimeout { get; init; } = TimeSpan.FromSeconds(4);

    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gitee = QueryAsync(_giteeApi, "application/json", GiteeTimeout,
            json => ReleaseParser.ParseGitee(json, _giteeRepository), pending.Token);
        var github = QueryAsync(_githubApi, "application/vnd.github+json", GitHubTimeout,
            json => ReleaseParser.ParseGitHub(json), pending.Token);

        var first = await Task.WhenAny(gitee, github).ConfigureAwait(false);
        if ((await first.ConfigureAwait(false)).Release is not null) pending.CancelAfter(ConfirmTimeout);
        var (cn, cnError) = await gitee.ConfigureAwait(false);
        var (gh, ghError) = await github.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ReleaseInfo? best = Choose(cn, gh);
        return new UpdateCheckResult(best, best is not null && VersionComparer.IsNewer(best.Version, currentVersion),
            cnError, ghError);
    }

    private async Task<(ReleaseInfo? Release, string? Error)> QueryAsync(Uri uri, string accept, TimeSpan timeout,
        Func<string, ReleaseInfo?> parse, CancellationToken token)
    {
        try
        {
            string? json = await GetListAsync(uri, accept, timeout, token).ConfigureAwait(false);
            ReleaseInfo? release = json is null ? null : parse(json);
            return (release, release is null ? "没有找到正式版 Release" : null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (null, "等待响应超时");
        }
        catch (Exception exception)
        {
            return (null, Describe(exception));
        }
    }

    private static ReleaseInfo? Choose(ReleaseInfo? gitee, ReleaseInfo? github)
    {
        if (gitee is null) return github;
        if (github is null) return gitee;
        int compare = VersionComparer.Compare(gitee.Version, github.Version);
        if (compare != 0) return compare > 0 ? gitee : github;
        if (gitee.CanAutoUpdate != github.CanAutoUpdate) return gitee.CanAutoUpdate ? gitee : github;
        var candidate = gitee with { Mirror = github };
        return candidate.HasMirror ? candidate : gitee;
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
