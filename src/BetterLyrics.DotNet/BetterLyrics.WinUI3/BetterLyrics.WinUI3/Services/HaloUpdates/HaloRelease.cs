using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace BetterLyrics.WinUI3.Services.HaloUpdates;

internal sealed record HaloRelease(Version Version, Uri Url, long Size, string Sha256, string Notes)
{
    private const string Repo = "zxbdzh/BetterLyrics";
    internal const string Package = "37412.BetterLyrics";
    internal const string Publisher = "CN=Unsigned";
    internal const string Certificate = "9D7456BA88F7D926C09EFEB31EB7897EFACB61E8D91A7DAE858C2A41AA6FE2D9";

    public static async Task<HaloRelease?> FindAsync(HttpClient http, Version current, CancellationToken token)
    {
        // latest 不含预发布。版本、文件名与摘要只从官方仓库获取，镜像仅传输安装包。
        try
        {
            using var api = CancellationTokenSource.CreateLinkedTokenSource(token);
            api.CancelAfter(TimeSpan.FromSeconds(12));
            var bytes = await http.GetByteArrayAsync($"https://api.github.com/repos/{Repo}/releases?per_page=100", api.Token);
            using var document = JsonDocument.Parse(bytes);
            return Select(document.RootElement, current);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return await FromFeedAsync(http, current, token);
        }
    }

    private static Version? ParseTag(string tag)
    {
        var match = Regex.Match(tag, @"\Av([0-9]+(?:\.[0-9]+){3})-halo\.[0-9]+\z");
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    // 共享网络的匿名 API 额度可能耗尽。订阅只提供标签，不使用其中的下载链接。
    private static async Task<HaloRelease?> FromFeedAsync(HttpClient http, Version current, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        const string root = "https://github.com/" + Repo + "/releases";
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var feed = XElement.Parse(await http.GetStringAsync(root + ".atom", timeout.Token));
        const string prefix = root + "/tag/";
        var latest = feed.Elements(atom + "entry")
            .Select(entry => (Entry: entry, Link: (string?)entry.Element(atom + "link")?.Attribute("href") ?? ""))
            .Where(item => item.Link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(item => (item.Entry, Tag: item.Link[prefix.Length..], Version: ParseTag(item.Link[prefix.Length..])))
            .Where(item => item.Version != null).OrderByDescending(item => item.Version).FirstOrDefault();
        if (latest.Version == null) throw new InvalidOperationException("未找到花再发布通道");
        if (latest.Version <= current) return null;
        var name = $"BetterLyrics.WinUI3_{latest.Version}_x64.msix";
        var directory = $"{root}/download/{latest.Tag}/";
        var hash = await http.GetStringAsync(directory + "SHA256SUMS.txt", timeout.Token);
        var fields = hash.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[1] != name || !Regex.IsMatch(fields[0], @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("官方校验文件与版本不符");
        var url = new Uri(directory + name);
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        var size = response.Content.Headers.ContentLength ?? 0;
        if (size is <= 0 or > 1_073_741_824) throw new InvalidDataException("安装包大小异常");
        var html = latest.Entry.Element(atom + "content")?.Value ?? "";
        var notes = System.Net.WebUtility.HtmlDecode(Regex.Replace(html.Replace("<li>", "• "), "<[^>]+>", ""));
        return new(latest.Version, url, size, fields[0].ToUpperInvariant(), notes.Trim());
    }

    internal static HaloRelease? Select(JsonElement releases, Version current)
    {
        var matches = new List<(Version Version, string Tag, JsonElement Release)>();
        foreach (var release in releases.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || !release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            if (ParseTag(tag) is { } version)
                matches.Add((version, tag, release));
        }
        if (matches.Count == 0) throw new InvalidOperationException("未找到花再发布通道");
        var latest = matches.MaxBy(m => m.Version);
        if (latest.Version <= current) return null;
        var name = $"BetterLyrics.WinUI3_{latest.Version}_x64.msix";
        var url = new Uri($"https://github.com/{Repo}/releases/download/{latest.Tag}/{name}");
        foreach (var asset in latest.Release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name || asset.GetProperty("state").GetString() != "uploaded" ||
                !url.AbsoluteUri.Equals(asset.GetProperty("browser_download_url").GetString(), StringComparison.OrdinalIgnoreCase)) continue;
            var digest = asset.GetProperty("digest").GetString() ?? "";
            var size = asset.GetProperty("size").GetInt64();
            if (size is <= 0 or > 1_073_741_824 || !Regex.IsMatch(digest, @"\Asha256:[0-9a-fA-F]{64}\z")) break;
            return new(latest.Version, url, size, digest[7..].ToUpperInvariant(), latest.Release.GetProperty("body").GetString() ?? "");
        }
        throw new InvalidOperationException("安装包或校验信息不完整");
    }
}
