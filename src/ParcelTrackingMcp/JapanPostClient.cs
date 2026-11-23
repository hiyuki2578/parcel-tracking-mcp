using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ModelContextProtocol;
using static ParcelTrackingMcp.YamatoClient;

namespace ParcelTrackingMcp;

/// <summary>
/// 日本郵便の郵便追跡サービス（trackings.post.japanpost.jp）。
/// まず一覧（10 件までまとめて照会でき、最新の状態が分かる）を読み、
/// 履歴が要るときは見つかった番号だけ 1 件ずつ詳細ページを読む。
/// </summary>
public sealed class JapanPostClient(Web web)
{
    public const int BatchSize = 10;
    private const string Base = "https://trackings.post.japanpost.jp/services/srv/search";

    public static string PageUrl(string number) => $"{Base}/direct?reqCodeNo1={number}&searchKind=S002&locale=ja";

    public async Task<List<ParcelResult>> TrackAsync(IReadOnlyList<string> numbers, bool withHistory, CancellationToken ct)
    {
        var results = new List<ParcelResult>();
        foreach (var chunk in numbers.Chunk(BatchSize))
        {
            var query = string.Join("&", chunk.Select((n, i) => $"requestNo{i + 1}={Uri.EscapeDataString(n)}"));
            var html = await web.FetchAsync($"{Base}/?{query}&search.x=1&search.y=1&locale=ja", null, ct);
            results.AddRange(ParseList(html, chunk));
        }
        if (withHistory)
        {
            foreach (var r in results.Where(r => r.Found))
            {
                var html = await web.FetchAsync(PageUrl(r.Number), null, ct);
                ParseDetail(html, r);
            }
        }
        return results;
    }

    private static List<ParcelResult> ParseList(string html, string[] numbers)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var table = doc.QuerySelector("table[summary='照会結果']")
            ?? throw new McpException("日本郵便の結果ページの形が想定と違いました（サイトが変わった可能性があります）。");
        var rows = table.QuerySelectorAll("tr").ToList();
        var results = new List<ParcelResult>();
        foreach (var n in numbers)
        {
            var r = new ParcelResult { Number = n, Url = PageUrl(n) };
            results.Add(r);
            var idx = rows.FindIndex(tr => tr.QuerySelector("td") is { } td && TrackingNumber.Normalize(Text(td)) == n);
            if (idx < 0)
            {
                r.Note = "結果のページに、この番号の欄が見つかりませんでした。";
                continue;
            }
            var cells = rows[idx].QuerySelectorAll("td").Select(Text).ToList();
            if (cells.Count < 6)
            {
                // 「＊＊ お問い合わせ番号が見つかりません。…」
                r.Status = "見つかりません";
                r.StatusDetail = NullIfEmpty(cells.ElementAtOrDefault(1)?.TrimStart('*', '＊', ' '));
                continue;
            }
            r.Found = true;
            r.Product = cells[1];
            r.Status = cells[3];
            var date = JpDate.Normalize(cells[2]);
            var office = NullIfEmpty(cells[4]);
            var postal = idx + 1 < rows.Count ? NullIfEmpty(Text(rows[idx + 1].QuerySelector("td"))) : null;
            r.Events = [new ParcelEvent(cells[3], date, office, null, postal)];
            r.Delivered = ParcelResult.IsDeliveredStatus(r.Status);
            if (r.Delivered == true) r.DeliveredAt = date;
        }
        return results;
    }

    private static void ParseDetail(string html, ParcelResult r)
    {
        var doc = new HtmlParser().ParseDocument(html);

        // 配達状況詳細: 見出し行と値の行が交互に並ぶ
        var detail = doc.QuerySelector("table[summary='配達状況詳細']");
        if (detail is not null)
        {
            var rows = detail.QuerySelectorAll("tr").ToList();
            var info = new Dictionary<string, string>();
            for (var i = 0; i + 1 < rows.Count; i += 2)
            {
                var keys = rows[i].QuerySelectorAll("th").Select(Text).ToList();
                var vals = rows[i + 1].QuerySelectorAll("td").Select(Text).ToList();
                for (var j = 0; j < Math.Min(keys.Count, vals.Count); j++)
                    if (keys[j].Length > 0 && vals[j].Length > 0) info[keys[j]] = vals[j];
            }
            info.Remove("お問い合わせ番号");
            if (info.Remove("商品種別", out var p)) r.Product = p;
            info.Remove("お届け指定日", out var day);
            info.Remove("指定時間帯", out var slot);
            if (day is not null) r.ScheduledDelivery = JoinNonEmpty(JpDate.Normalize(day), slot);
            r.Info = info.Count > 0 ? info : null;
        }

        // 履歴情報: 1 件が 2 行（2 行目は郵便番号）
        var history = doc.QuerySelector("table[summary='履歴情報']");
        if (history is not null)
        {
            var rows = history.QuerySelectorAll("tr").ToList();
            var events = new List<ParcelEvent>();
            for (var i = 0; i < rows.Count; i++)
            {
                var c = rows[i].QuerySelectorAll("td").Select(Text).ToList();
                if (c.Count < 5) continue;
                var postal = i + 1 < rows.Count ? NullIfEmpty(Text(rows[i + 1].QuerySelector("td"))) : null;
                events.Add(new ParcelEvent(c[1], JpDate.Normalize(c[0]), NullIfEmpty(c[3]), NullIfEmpty(c[2]), postal));
            }
            if (events.Count > 0)
            {
                r.Events = events;
                r.ShippedOn = events[0].DateTime?.Split(' ')[0];
                // 再配達の受付などで「配達予定日：11月23日 8～12時」が載っていれば、それをお届け予定にする
                var plan = events.LastOrDefault(e => e.Detail?.StartsWith("配達予定日") == true)?.Detail;
                if (r.ScheduledDelivery is null && plan is not null && r.Delivered != true)
                    r.ScheduledDelivery = JpDate.Normalize(plan.Split(':', '：').Last());
            }
        }
    }
}
