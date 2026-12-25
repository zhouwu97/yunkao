using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YunKao.Core.Services;

public sealed record WebHit(string Title, Uri Url, string Excerpt);

/// <summary>联网搜索服务。换服务商时只需另写一个实现。</summary>
public interface IWebSearchProvider
{
    Task<IReadOnlyList<WebHit>> SearchAsync(string query, string apiKey, CancellationToken cancellationToken);
}

public sealed class WebSearchException(string message) : Exception(message);

public sealed class TavilySearchProvider(HttpClient client) : IWebSearchProvider
{
    public async Task<IReadOnlyList<WebHit>> SearchAsync(string query, string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
        {
            Content = JsonContent.Create(new { query = query.Length > 380 ? query[..380] : query, max_results = 5, include_answer = false }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new WebSearchException(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "搜索 Key 无效，请在设置中检查。" : $"搜索服务返回 HTTP {(int)response.StatusCode}，请检查额度或稍后重试。");
        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var hits = new List<WebHit>();
        if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return hits;
        foreach (JsonElement item in results.EnumerateArray())
        {
            string title = EvidenceVerifier.ReadText(item, "title", 140), content = EvidenceVerifier.ReadText(item, "content", 1000);
            if (content.Length == 0 || !Uri.TryCreate(EvidenceVerifier.ReadText(item, "url", 2048), UriKind.Absolute, out var url)
                || url.Scheme != Uri.UriSchemeHttps || hits.Any(hit => hit.Url == url)) continue;
            hits.Add(new(title.Length == 0 ? url.Host : title, url, content));
        }
        return hits;
    }
}

public interface IWebPageReader
{
    /// <summary>读取公开网页的正文。读不到时返回空字符串，由调用方改用搜索摘要。</summary>
    Task<string> ReadAsync(Uri url, CancellationToken cancellationToken);
}

/// <summary>
/// 只读取公网 HTTPS 文字网页，不带任何凭据，不执行脚本。每次连接都检查实际 IP，
/// 重定向到内网地址也会被拒绝。
/// </summary>
public sealed class WebPageReader : IWebPageReader, IDisposable
{
    private const int MaximumBytes = 1024 * 1024;
    private const int MaximumText = 40_000;
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        MaxAutomaticRedirections = 3,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        ConnectCallback = ConnectAsync,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    // 不少网站会拒绝没有 User-Agent 的请求。
    public WebPageReader() => _client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; WebPageReader/1.0)");

    static WebPageReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public async Task<string> ReadAsync(Uri url, CancellationToken cancellationToken)
    {
        if (url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || url.Port != 443) return "";
        try
        {
            using HttpResponseMessage response = await _client.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            string type = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!response.IsSuccessStatusCode || type is not ("text/html" or "text/plain")) return "";
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] block = new byte[16 * 1024];
            for (int read; (read = await stream.ReadAsync(block, cancellationToken).ConfigureAwait(false)) > 0;)
            {
                if (buffer.Length + read > MaximumBytes) return "";
                buffer.Write(block, 0, read);
            }
            string text = Decode(buffer.ToArray(), response.Content.Headers.ContentType?.CharSet);
            return type == "text/html" ? ExtractText(text) : text.Length > MaximumText ? text[..MaximumText] : text;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException or IOException or SocketException)
        {
            return "";
        }
    }

    // 不少高校网页仍使用 GBK。先看响应头，再看网页自己的声明。
    internal static string Decode(byte[] bytes, string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            string head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 2048));
            charset = Regex.Match(head, @"charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        }
        try { return Encoding.GetEncoding(charset.Trim('"', '\'', ' ') is { Length: > 0 } name ? name : "utf-8").GetString(bytes); }
        catch (ArgumentException) { return Encoding.UTF8.GetString(bytes); }
    }

    internal static string ExtractText(string html)
    {
        html = Regex.Replace(html, @"<!--.*?-->", " ", RegexOptions.Singleline);
        html = Regex.Replace(html, @"<(script|style|noscript|template|svg|iframe|form|nav|footer|header)\b[^>]*>.*?</\1\s*>", " ",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        // 段落和单元格之间必须断开，否则相邻的两个数字会连成一个。
        html = Regex.Replace(html, @"</?(?:p|div|li|tr|td|th|h[1-6]|br|section|article|table)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        string text = WebUtility.HtmlDecode(Regex.Replace(html, @"<[^>]+>", ""));
        text = Regex.Replace(Regex.Replace(text, @"[ \t\r\f\u00a0\u3000]+", " "), @"\s*\n\s*", "\n").Trim();
        return text.Length > MaximumText ? text[..MaximumText] : text;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host;
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        IPAddress? address = addresses.Length > 0 && addresses.All(item => IsPublic(item) || IsProxyPlaceholder(host, item))
            ? addresses[0] : null;
        if (address is null || context.DnsEndPoint.Port != 443) throw new HttpRequestException("只能读取公网 HTTPS 网页。");
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, 443), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Clash、Mihomo 等代理的 TUN 模式会把公网域名解析成 198.18.0.0/15 的占位地址，再按域名转发。
    // 只对正常域名放行。直接写 IP 或内网域名时仍然拒绝。
    internal static bool IsProxyPlaceholder(string host, IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b.Length == 4 && b[0] == 198 && b[1] is (18 or 19) && !IPAddress.TryParse(host.Trim('[', ']'), out _)
            && host.Contains('.') && !Regex.IsMatch(host, @"\.(?:localhost|local|internal|intranet|home|lan|corp|arpa)\.?$", RegexOptions.IgnoreCase);
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        byte[] b = address.GetAddressBytes();
        // IPv6 只接受全球单播地址 2000::/3，并排除能内嵌 IPv4 的 6to4 和 Teredo。
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xE0) == 0x20 && !(b[0] == 0x20 && (b[1] == 0x02 || (b[1] == 0x01 && b[2] == 0 && b[3] == 0)));
        return b[0] switch
        {
            0 or 10 or 127 or >= 224 => false,
            100 => b[1] is < 64 or > 127,
            169 => b[1] != 254,
            172 => b[1] is < 16 or > 31,
            192 => b[1] != 168 && !(b[1] == 0 && b[2] is 0 or 2),
            198 => b[1] is not (18 or 19) && !(b[1] == 51 && b[2] == 100),
            203 => !(b[1] == 0 && b[2] == 113),
            _ => true,
        };
    }

    public void Dispose() => _client.Dispose();
}
