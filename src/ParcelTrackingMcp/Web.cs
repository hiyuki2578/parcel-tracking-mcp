using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace ParcelTrackingMcp;

/// <summary>
/// 各社の問い合わせページを読む共通の入口。サイトに負担をかけないよう、
/// 同じホストへは 1 件ずつ・間を空けて問い合わせ、結果はしばらく覚えておく。
/// </summary>
public sealed class Web(IHttpClientFactory httpClientFactory, ILogger<Web> logger)
{
    public const string HttpClientName = "parcel";

    /// <summary>同じホストへ続けて問い合わせるときの最小間隔。</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1000);

    /// <summary>同じ問い合わせの結果を使い回す時間。</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (SemaphoreSlim Gate, DateTimeOffset[] Last)> _hosts = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Task<string> Value)> _cache = new();

    /// <summary>GET（postForm を渡すと POST）して本文を返す。CacheTtl のあいだ同じ問い合わせの結果を使い回す。</summary>
    public async Task<string> FetchAsync(string url, string? postForm, CancellationToken ct)
    {
        var key = postForm is null ? url : $"{url}\n{postForm}";
        var now = DateTimeOffset.UtcNow;
        var entry = _cache.AddOrUpdate(key,
            _ => (now + CacheTtl, FetchCoreAsync(url, postForm)),
            (_, old) => old.Expires > now && !old.Value.IsFaulted ? old : (now + CacheTtl, FetchCoreAsync(url, postForm)));
        return await entry.Value.WaitAsync(ct);
    }

    private async Task<string> FetchCoreAsync(string url, string? postForm)
    {
        var uri = new Uri(url);
        var host = _hosts.GetOrAdd(uri.Host, _ => (new SemaphoreSlim(1), [DateTimeOffset.MinValue]));
        await host.Gate.WaitAsync();
        try
        {
            var wait = host.Last[0] + Interval - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);

            var http = httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(postForm is null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (postForm is not null)
                req.Content = new StringContent(postForm, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var res = await http.SendAsync(req, cts.Token);
            host.Last[0] = DateTimeOffset.UtcNow;
            if ((int)res.StatusCode is >= 300 and < 400)
            {
                logger.LogWarning("{Url} が {Location} へ転送されました", url, res.Headers.Location);
                throw new McpException($"{uri.Host} が問い合わせを受け付けませんでした（混雑かメンテナンス中と思われます）。");
            }
            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("{Url} が HTTP {Status} を返しました", url, (int)res.StatusCode);
                throw new McpException($"{uri.Host} から取得できませんでした（HTTP {(int)res.StatusCode}）。");
            }
            // 佐川は Content-Type の charset が空（本文は数値文字参照つきの ASCII）なので、読めない charset は UTF-8 とみなす
            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            var encoding = System.Text.Encoding.UTF8;
            var charset = res.Content.Headers.ContentType?.CharSet?.Trim('"', ' ');
            if (!string.IsNullOrEmpty(charset))
            {
                try { encoding = System.Text.Encoding.GetEncoding(charset); }
                catch (ArgumentException) { }
            }
            return encoding.GetString(bytes);
        }
        catch (OperationCanceledException)
        {
            host.Last[0] = DateTimeOffset.UtcNow;
            throw new McpException($"{uri.Host} の応答が遅いため打ち切りました。");
        }
        catch (HttpRequestException e)
        {
            host.Last[0] = DateTimeOffset.UtcNow;
            throw new McpException($"{uri.Host} に接続できませんでした: {e.Message}");
        }
        finally
        {
            host.Gate.Release();
        }
    }
}
