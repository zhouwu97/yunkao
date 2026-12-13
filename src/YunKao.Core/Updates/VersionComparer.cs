using System.Text.RegularExpressions;

namespace YunKao.Core.Updates;

/// <summary>
/// 比较 2.2.0、v2.2、2.2.0-beta.3 这类版本号：数字段逐段比较，缺的段按 0；
/// 数字相同时带「-后缀」的预发布版低于正式版；「+」后的构建号不参与比较。
/// </summary>
public static partial class VersionComparer
{
    [GeneratedRegex(@"^[vV]?\d+\.\d+\.\d+$")]
    private static partial Regex StableTagRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();

    /// <summary>App 正式版标签：v1.2.3 或 1.2.3，其他 Release（预发布、资源包）不当作新版本。</summary>
    public static bool IsStableTag(string? tag) => tag is not null && StableTagRegex().IsMatch(tag.Trim());

    public static bool IsNewer(string candidate, string current) => Compare(candidate, current) > 0;

    /// <summary>去掉 v 前缀与构建号，用于界面显示和文件名。</summary>
    public static string Normalize(string version)
    {
        string plain = (version ?? "").Trim();
        if (plain.StartsWith('v') || plain.StartsWith('V')) plain = plain[1..];
        int plus = plain.IndexOf('+');
        return plus < 0 ? plain : plain[..plus];
    }

    public static int Compare(string a, string b)
    {
        (List<int> x, string? xp) = Parse(a);
        (List<int> y, string? yp) = Parse(b);
        for (int i = 0; i < Math.Max(x.Count, y.Count); i++)
        {
            int m = i < x.Count ? x[i] : 0;
            int n = i < y.Count ? y[i] : 0;
            if (m != n) return m.CompareTo(n);
        }
        if (xp == yp) return 0;
        if (xp is null) return 1;
        if (yp is null) return -1;
        return ComparePrerelease(xp, yp);
    }

    private static (List<int> Numbers, string? Prerelease) Parse(string version)
    {
        string plain = Normalize(version);
        int dash = plain.IndexOf('-');
        string core = dash < 0 ? plain : plain[..dash];
        string? pre = dash < 0 ? null : plain[(dash + 1)..];
        var numbers = new List<int>();
        foreach (Match match in NumberRegex().Matches(core))
        {
            numbers.Add(int.TryParse(match.Value, out int value) ? value : int.MaxValue);
        }
        return (numbers, string.IsNullOrEmpty(pre) ? null : pre);
    }

    /// <summary>预发布后缀按点分段：数字段按数值比，数字段低于文字段，其余按字符比，段少的较低。</summary>
    private static int ComparePrerelease(string a, string b)
    {
        string[] x = a.Split('.');
        string[] y = b.Split('.');
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            bool mOk = int.TryParse(x[i], out int m);
            bool nOk = int.TryParse(y[i], out int n);
            int c = mOk && nOk ? m.CompareTo(n)
                : mOk ? -1
                : nOk ? 1
                : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return Math.Sign(c);
        }
        return x.Length.CompareTo(y.Length);
    }
}
