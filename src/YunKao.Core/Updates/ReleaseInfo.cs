using System.Text.Json.Serialization;

namespace YunKao.Core.Updates;

/// <summary>Release 里的一个附件。Gitee 的附件接口不返回大小，此时 Size 为 null。</summary>
public sealed record ReleaseAsset(string Name, string Url, long? Size);

/// <summary>
/// 一次检查得到的新版本信息。DownloadAssets 要么是 1 个完整 zip，
/// 要么是按 part01..N 顺序排好的分卷（Gitee 单文件上限 100 MB）。
/// </summary>
public sealed record ReleaseInfo
{
    public const string SourceGitee = "Gitee";
    public const string SourceGitHub = "GitHub";

    public string Version { get; init; } = "";
    public string Tag { get; init; } = "";
    public string ReleasePageUrl { get; init; } = "";
    public string Notes { get; init; } = "";
    public DateTimeOffset? PublishedAt { get; init; }
    public string Source { get; init; } = "";

    /// <summary>SHA256SUMS.txt（或旧的 *.zip.sha256）的下载地址。</summary>
    public string? ChecksumUrl { get; init; }

    /// <summary>合并后完整安装包的文件名，用来在 SHA256SUMS.txt 中查找摘要。</summary>
    public string? PackageFileName { get; init; }

    public List<ReleaseAsset> DownloadAssets { get; init; } = [];

    /// <summary>保留同版镜像，从缓存恢复时也能按当前网络选择下载源。</summary>
    public ReleaseInfo? Mirror { get; init; }

    [JsonIgnore]
    public bool HasMirror => CanAutoUpdate && Mirror is { CanAutoUpdate: true }
        && Mirror.Version == Version && Mirror.Source != Source
        && string.Equals(Mirror.PackageFileName, PackageFileName, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSplit => DownloadAssets.Count > 1
        || DownloadAssets.Any(asset => asset.Name.Contains(".part", StringComparison.OrdinalIgnoreCase));

    /// <summary>所有附件大小都已知时的总字节数，否则为 null。</summary>
    [JsonIgnore]
    public long? TotalSize => DownloadAssets.Count > 0 && DownloadAssets.All(asset => asset.Size is > 0)
        ? DownloadAssets.Sum(asset => asset.Size!.Value)
        : null;

    /// <summary>有安装包且有校验清单时才允许应用内自动更新；否则只能去发布页手动下载。</summary>
    [JsonIgnore]
    public bool CanAutoUpdate => DownloadAssets.Count > 0
        && !string.IsNullOrWhiteSpace(ChecksumUrl)
        && !string.IsNullOrWhiteSpace(PackageFileName);
}
