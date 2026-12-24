using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloUpdates;

internal sealed class HaloDownload(HttpClient http)
{
    private const int Sample = 64 * 1024;
    internal static Uri[] Sources(Uri official, int mode, string custom)
    {
        Uri Mirror(string prefix) => new(prefix.TrimEnd('/') + "/" + official.AbsoluteUri);
        if (mode == 0) return [official, Mirror("https://gh-proxy.com"), Mirror("https://ghfast.top")];
        if (mode == 1) return [official];
        if (mode == 2 && Uri.TryCreate(custom.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && !uri.IsLoopback && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return [Mirror(uri.AbsoluteUri), official];
        throw new ArgumentException("请填写 HTTPS 镜像前缀，不含账号、参数或片段");
    }

    private async Task<long> ProbeAsync(Uri uri, long size, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        try
        {
            var length = (int)Math.Min(Sample, size);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, length - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await input.ReadExactlyAsync(new byte[length], timeout.Token);
            return watch.ElapsedTicks;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return long.MaxValue;
        }
    }

    public async Task<string> FetchAsync(HaloRelease release, string folder, int mode, string custom,
        Action<string, double> report, CancellationToken token)
    {
        var sources = Sources(release.Url, mode, custom);
        Directory.CreateDirectory(folder);
        // 不同版本或重新上传的同名资产绝不共用未完成的数据。
        var path = Path.Combine(folder, release.Sha256 + ".msix");
        if (await MatchesAsync(path, release, token)) return path;
        if (mode == 0)
        {
            var times = await Task.WhenAll(sources.Select(uri => ProbeAsync(uri, release.Size, token)));
            Array.Sort(times, sources);
        }

        // 断线保留进度。若拼接后摘要不符，必须丢弃整份，再给官方源一次从头下载的机会。
        bool corrupted = false;
        foreach (var uri in sources.Append(release.Url))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await TransferAsync(uri, path, release.Size, report, token);
                if (await MatchesAsync(path, release, token)) return path;
                File.Delete(path);
                corrupted = true;
            }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        throw new InvalidDataException(corrupted ? "安装包校验失败，已拦截更新" : "下载中断，请检查网络或磁盘空间后重试");
    }

    private static async Task<bool> MatchesAsync(string path, HaloRelease release, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != release.Size) return false;
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token)) == release.Sha256;
    }

    private async Task TransferAsync(Uri uri, string path, long size, Action<string, double> report, CancellationToken token)
    {
        var offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (offset >= size) offset = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stall = TimeSpan.FromSeconds(15);
        timeout.CancelAfter(stall);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        report(uri.Host, 100d * offset / size);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var range = response.Content.Headers.ContentRange;
        // 镜像忽略 Range 返回整包时覆盖写入，绝不能接在原内容后面。
        if (response.StatusCode == HttpStatusCode.OK) offset = 0;
        else if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != offset ||
                 range.To != size - 1 || range.Length != size || range.Unit != "bytes")
            throw new HttpRequestException("分段响应与请求不符");
        if (response.Content.Headers.ContentLength is long length && length != size - offset)
            throw new HttpRequestException("安装包长度不符");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var output = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write, FileShare.None, Sample, true);
        var buffer = new byte[Sample];
        var refresh = Stopwatch.StartNew();
        while (offset < size)
        {
            timeout.CancelAfter(stall);
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - offset)), timeout.Token);
            if (read == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            offset += read;
            if (refresh.ElapsedMilliseconds >= 200 || offset == size)
            {
                report(uri.Host, 100d * offset / size);
                refresh.Restart();
            }
        }
    }
}
