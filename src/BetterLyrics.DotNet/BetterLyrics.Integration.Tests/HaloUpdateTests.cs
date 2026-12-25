using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using BetterLyrics.WinUI3.Services.HaloUpdates;
using Xunit;

namespace BetterLyrics.Integration.Tests;

public sealed class HaloUpdateTests
{
    private static readonly byte[] Data = [0x50, 0x4B, 3, 4, 1, 2, 3, 4];
    private static readonly HaloRelease Release = new(new(1, 3, 566, 10),
        new("https://github.com/zxbdzh/BetterLyrics/releases/download/v1.3.566.10-halo.30/BetterLyrics.WinUI3_1.3.566.10_x64.msix"),
        Data.Length, Convert.ToHexString(SHA256.HashData(Data)), "说明");

    private static object Row(string tag, bool draft = false, string? url = null, string? digest = null) => new
    {
        tag_name = tag, draft, prerelease = true, body = Release.Notes,
        assets = new[] { new { name = "BetterLyrics.WinUI3_1.3.566.10_x64.msix", state = "uploaded",
            browser_download_url = url ?? Release.Url.AbsoluteUri, digest = digest ?? "sha256:" + Release.Sha256, size = Data.Length } }
    };

    [Fact]
    public void InstallationFailureBlocksOnlyUnattendedRetryAndNotifiesOnce()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "failed");
            var current = new Version(1, 3, 566, 11);
            var failed = new Version(1, 3, 566, 12);
            File.WriteAllText(path, failed.ToString());
            var first = HaloUpgradeNotice.ReadFailure(path, current);
            Assert.True(first.Notify);
            Assert.True(HaloUpgradeNotice.BlockAutomaticRetry(first.Version, failed, true));
            Assert.False(HaloUpgradeNotice.BlockAutomaticRetry(first.Version, failed, false));
            Assert.False(HaloUpgradeNotice.BlockAutomaticRetry(first.Version, new(1, 3, 566, 13), true));
            File.WriteAllLines(path, [failed.ToString(), "notified"]);
            Assert.Equal((failed, false), HaloUpgradeNotice.ReadFailure(path, current));
            Assert.Null(HaloUpgradeNotice.ReadFailure(path, failed).Version);
        }
        finally { folder.Delete(true); }
    }
    [Fact]
    public void UpgradeNoticeRequiresANewerRunningVersionAndIsShownOnce()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var before = new Version(1, 3, 566, 9);
            Assert.Null(HaloUpgradeNotice.FirstRun(folder.FullName, before));
            HaloUpgradeNotice.Remember(folder.FullName, Release);
            Assert.Null(HaloUpgradeNotice.FirstRun(folder.FullName, before));
            Assert.Equal(Release.Notes, HaloUpgradeNotice.FirstRun(folder.FullName, Release.Version));
            Assert.Null(HaloUpgradeNotice.FirstRun(folder.FullName, Release.Version));
            Assert.Null(HaloUpgradeNotice.FirstRun(folder.FullName, before));
            Assert.DoesNotContain(Release.Notes, HaloUpgradeNotice.FirstRun(folder.FullName, new(1, 3, 566, 11))!);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FirstUpgradeRequiresMatchingInstalledSignatureEvenWithOtherCaches(bool match)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var installed = folder.CreateSubdirectory("installed");
            File.WriteAllBytes(Path.Combine(installed.FullName, "AppxSignature.p7x"), Data);
            File.WriteAllText(Path.Combine(folder.FullName, new string('a', 64) + ".msix"), "corrupt");
            var package = Path.Combine(folder.FullName, new string('b', 64) + ".msix");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            using (var signature = zip.CreateEntry("AppxSignature.p7x").Open())
                signature.Write(match ? Data : Data.Reverse().ToArray());

            var current = new Version(1, 3, 566, 11);
            var message = HaloUpgradeNotice.FirstRun(folder.FullName, current, installed.FullName);
            Assert.Equal(match, !string.IsNullOrEmpty(message));
            Assert.Null(HaloUpgradeNotice.FirstRun(folder.FullName, current, installed.FullName));
        }
        finally { folder.Delete(true); }
    }
    [Fact]
    public void OnlyNewerPublishedHaloReleaseIsEligible()
    {
        var json = JsonSerializer.SerializeToElement(new[] { Row("v9.0.0.0"), Row("v1.3.566.11-halo.31", true),
            Row("v1.3.566.9-halo.29"), Row("v1.3.566.10-halo.30") });
        Assert.Equal(Release, HaloRelease.Select(json, new(1, 3, 566, 9)));
        Assert.Null(HaloRelease.Select(json, Release.Version));
        Assert.Null(HaloRelease.Select(json, new(1, 4, 0, 0)));
    }

    [Theory]
    [InlineData("https://example.org/app.msix", null)]
    [InlineData(null, "sha256:bad")]
    public void RejectUntrustedAssets(string? url, string? digest)
    {
        var json = JsonSerializer.SerializeToElement(new[] { Row("v1.3.566.10-halo.30", url: url, digest: digest) });
        Assert.Throws<InvalidOperationException>(() => HaloRelease.Select(json, new(1, 3, 566, 9)));
    }

    [Theory]
    [InlineData("http://mirror.invalid")]
    [InlineData("https://localhost/")]
    [InlineData("https://example.org/?token=1")]
    [InlineData("https://name@example.org/")]
    [InlineData("")]
    public void RejectUnsafeMirror(string url) =>
        Assert.Throws<ArgumentException>(() => HaloDownload.Sources(Release.Url, 2, url));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueAfterDisconnectOrRestartIfRangeIgnored(bool range)
    {
        int count = 0;
        await WithDownload(request =>
        {
            if (++count == 1)
            {
                Assert.Equal("proxy.invalid", request.RequestUri!.Host);
                return Response(Data[..3]);
            }
            Assert.Equal(Release.Url, request.RequestUri);
            Assert.Equal(3, request.Headers.Range!.Ranges.Single().From);
            return range ? Response(Data[3..], 3) : Response(Data);
        }, 2);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task CorruptResumeMustRestartFromOfficialSource()
    {
        var hosts = new List<string>();
        await WithDownload(request =>
        {
            hosts.Add(request.RequestUri!.Host);
            if (hosts.Count == 1) return Response([0, 0]);
            if (hosts.Count == 2) return Response(Data[2..], 2);
            Assert.Null(request.Headers.Range);
            return Response(Data);
        }, 2);
        Assert.Equal(["proxy.invalid", "github.com", "github.com"], hosts);
    }

    [Fact]
    public async Task RejectBadRangesAndWrongDigest()
    {
        int count = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => WithDownload(_ => ++count switch
        {
            1 => Response(Data[..2]),
            2 => Response(Data[3..], 3),
            _ => Response(new byte[Data.Length])
        }, 2));
        Assert.Equal(3, count);
    }

    [Fact]
    public async Task AutoProbesButDoesNotDownloadFromFailedSources()
    {
        int probes = 0;
        await WithDownload(request =>
        {
            if (request.Headers.Range != null) Interlocked.Increment(ref probes);
            if (request.RequestUri!.Host == "gh-proxy.com") return Response(Data);
            Assert.NotNull(request.Headers.Range);
            throw new HttpRequestException();
        }, 0);
        Assert.Equal(3, probes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApiLimitFallsBackToOfficialFeedAndBoundChecksum(bool valid)
    {
        const string feed = """
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry><link href="https://example.org/releases/tag/v3.0.0.0-halo.31"/></entry>
              <entry><link href="https://github.com/zxbdzh/BetterLyrics/releases/tag/v1.3.566.10-halo.30"/>
                <content type="html">&lt;p&gt;说明&lt;/p&gt;</content>
              </entry>
            </feed>
            """;
        using var http = new HttpClient(new Handler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com") return new(HttpStatusCode.Forbidden);
            Assert.Equal("github.com", uri.Host);
            if (uri.AbsolutePath.EndsWith("releases.atom")) return new() { Content = new StringContent(feed) };
            if (uri.AbsolutePath.EndsWith("SHA256SUMS.txt"))
            {
                var name = valid ? "BetterLyrics.WinUI3_1.3.566.10_x64.msix" : "other.msix";
                return new() { Content = new StringContent($"{Release.Sha256}  {name}\r\n") };
            }
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal(Release.Url, uri);
            return Response(Data);
        }));
        if (valid) Assert.Equal(Release, await HaloRelease.FindAsync(http, new(1, 3, 566, 9), default));
        else await Assert.ThrowsAsync<InvalidDataException>(() => HaloRelease.FindAsync(http, new(1, 3, 566, 9), default));
    }

    [Fact]
    public async Task AlreadyCurrentFeedDoesNotFetchAnInstaller()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com") return new(HttpStatusCode.TooManyRequests);
            Assert.EndsWith("releases.atom", request.RequestUri.AbsolutePath);
            return new() { Content = new StringContent("""
                <feed xmlns="http://www.w3.org/2005/Atom"><entry>
                <link href="https://github.com/zxbdzh/BetterLyrics/releases/tag/v1.3.566.9-halo.29"/>
                </entry></feed>
                """) };
        }));
        Assert.Null(await HaloRelease.FindAsync(http, Release.Version, default));
    }

    private static HttpResponseMessage Response(byte[] bytes, int? start = null)
    {
        var result = new HttpResponseMessage(start == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(bytes) };
        result.Content.Headers.ContentLength = Data.Length - (start ?? 0);
        if (start != null) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start.Value, Data.Length - 1, Data.Length);
        return result;
    }

    private static async Task WithDownload(Func<HttpRequestMessage, HttpResponseMessage> reply, int mode)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var http = new HttpClient(new Handler(reply));
            var downloader = new HaloDownload(http);
            var path = await downloader.FetchAsync(Release, directory.FullName, mode, "https://proxy.invalid", (_, _) => { }, default);
            Assert.Equal(Data, await File.ReadAllBytesAsync(path));
            // 已校验缓存无需重复下载。
            Assert.Equal(path, await downloader.FetchAsync(Release, directory.FullName, mode, "https://proxy.invalid", (_, _) => { }, default));
        }
        finally { directory.Delete(true); }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(reply(request));
    }
}
