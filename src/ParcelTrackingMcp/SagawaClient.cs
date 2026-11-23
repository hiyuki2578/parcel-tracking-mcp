using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ModelContextProtocol;
using static ParcelTrackingMcp.YamatoClient;

namespace ParcelTrackingMcp;

/// <summary>
/// 佐川急便のお荷物問い合わせ（k2k.sagawa-exp.co.jp）。
/// まとめて照会するフォームは画面の状態（ViewState）が要るので使わず、
/// 公式サイトからも張られている 1 件ずつの照会 URL（GET）を、間を空けて順に読む。
/// </summary>
public sealed class SagawaClient(Web web)
{
    public static string PageUrl(string number) => $"https://k2k.sagawa-exp.co.jp/p/web/okurijosearch.do?okurijoNo={number}";

    public async Task<List<ParcelResult>> TrackAsync(IReadOnlyList<string> numbers, CancellationToken ct)
    {
        var results = new List<ParcelResult>();
        foreach (var n in numbers)
        {
            var html = await web.FetchAsync(PageUrl(n), null, ct);
            results.Add(Parse(html, n));
        }
        return results;
    }

    private static ParcelResult Parse(string html, string number)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var r = new ParcelResult { Number = number, Url = PageUrl(number) };
        var head = doc.QuerySelector("dt#list1");
        if (head is null) throw new McpException("佐川急便の結果ページの形が想定と違いました（サイトが変わった可能性があります）。");

        r.Status = Text(head.QuerySelector("span.state"));
        var td = head.QuerySelector("td");
        if (td is not null)
        {
            var info = td.QuerySelector("dl.okurijo_info");
            var msg = td.Clone() as IElement;
            msg?.QuerySelector("dl.okurijo_info")?.Remove();
            r.StatusDetail = NullIfEmpty(Text(msg));
            if (info is not null)
            {
                foreach (var (k, v) in Pairs(info.QuerySelectorAll("dt"), info.QuerySelectorAll("dd")))
                {
                    if (k.StartsWith("配達完了")) r.DeliveredAt = JpDate.Normalize(v);
                    else if (k.Contains("予定")) r.ScheduledDelivery = JpDate.Normalize(v);
                    else (r.Info ??= [])[k] = v;
                }
            }
        }

        r.Found = r.Status.Length > 0 && r.Status != "該当なし";
        if (!r.Found) return r;

        var tables = doc.QuerySelectorAll("dd#detail1 table").ToList();
        if (tables.Count > 0)
        {
            foreach (var tr in tables[0].QuerySelectorAll("tr"))
            {
                var k = Text(tr.QuerySelector("th"));
                var v = Text(tr.QuerySelector("td"));
                if (k.Length == 0 || v.Length == 0 || k.StartsWith("お問い合せ送り状")) continue;
                if (k == "出荷日") r.ShippedOn = JpDate.Normalize(v);
                else (r.Info ??= [])[k] = v;
            }
        }
        if (tables.Count > 1)
        {
            r.Events = tables[1].QuerySelectorAll("tr")
                .Select(tr => tr.QuerySelectorAll("td").Select(Text).ToList())
                .Where(c => c.Count >= 3)
                .Select(c => new ParcelEvent(c[0].TrimStart('↓', '⇒', '→', ' '), JpDate.Normalize(c[1]), NullIfEmpty(c[2])))
                .ToList();
        }
        r.Delivered = ParcelResult.IsDeliveredStatus(r.Status);
        return r;
    }

    private static IEnumerable<(string, string)> Pairs(IEnumerable<IElement> keys, IEnumerable<IElement> values) =>
        keys.Zip(values, (k, v) => (Text(k).TrimEnd(':', '：', ' '), Text(v)));
}
