using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace ParcelTrackingMcp;

/// <summary>
/// ヤマト運輸の荷物お問い合わせ（toi.kuronekoyamato.co.jp）。
/// 公式の問い合わせフォームと同じく、1 回の POST で 10 件までまとめて照会する。
/// </summary>
public sealed class YamatoClient(Web web)
{
    public const int BatchSize = 10;
    private const string Endpoint = "https://toi.kuronekoyamato.co.jp/cgi-bin/tneko";

    /// <summary>ブラウザで開くと問い合わせページへ自動で送信される、ヤマト公式の番号つきリンク。</summary>
    public static string PageUrl(string number) => $"https://jizen.kuronekoyamato.co.jp/jizen/servlet/crjz.b.NQ0010?id={number}";

    /// <summary>照会結果。荷物情報がない番号（未登録・番号誤り）は Found=false。</summary>
    public async Task<List<ParcelResult>> TrackAsync(IReadOnlyList<string> numbers, CancellationToken ct)
    {
        var results = new List<ParcelResult>();
        foreach (var chunk in numbers.Chunk(BatchSize))
        {
            var form = string.Join("&", chunk.Select((n, i) => $"number{i + 1:00}={Uri.EscapeDataString(n)}"));
            var html = await web.FetchAsync(Endpoint, form, ct);
            results.AddRange(Parse(html, chunk));
        }
        return results;
    }

    private static IEnumerable<ParcelResult> Parse(string html, string[] numbers)
    {
        var doc = new HtmlParser().ParseDocument(html);
        var blocks = doc.QuerySelectorAll(".parts-tracking-invoice-block").ToList();
        for (var i = 0; i < numbers.Length; i++)
        {
            var r = new ParcelResult { Number = numbers[i], Url = PageUrl(numbers[i]) };
            // ブロックは入力した順に並ぶ。見出し「1件目：1234-…」の番号でも確かめる
            var block = blocks.FirstOrDefault(b => TrackingNumber.Normalize(Text(b.QuerySelector(".tracking-invoice-block-title")).Split(':', '：').Last()) == numbers[i]);
            if (block is null)
            {
                r.Note = "結果のページに、この番号の欄が見つかりませんでした。";
                yield return r;
                continue;
            }
            r.Status = Text(block.QuerySelector(".tracking-invoice-block-state-title"));
            r.StatusDetail = JoinNonEmpty(
                Text(block.QuerySelector(".tracking-invoice-block-state-summary")),
                Text(block.QuerySelector(".tracking-invoice-block-state-note")));

            var events = block.QuerySelectorAll(".tracking-invoice-block-detail li")
                .Select(li => new ParcelEvent(
                    Text(li.QuerySelector(".item")),
                    JpDate.Normalize(Text(li.QuerySelector(".date"))),
                    NullIfEmpty(Text(li.QuerySelector(".name")))))
                .Where(e => e.Status.Length > 0)
                .ToList();

            // 「伝票番号未登録」「伝票番号誤り」などで履歴がないものは見つからなかった扱い
            r.Found = events.Count > 0 || !(r.Status ?? "").StartsWith("伝票番号");
            if (!r.Found)
            {
                yield return r;
                continue;
            }

            var info = new Dictionary<string, string>();
            foreach (var li in block.QuerySelectorAll(".tracking-invoice-block-summary li"))
            {
                var key = Text(li.QuerySelector(".item")).TrimEnd('：', ':');
                var val = Text(li.QuerySelector(".data"));
                if (key.Length == 0 || val.Length == 0) continue;
                switch (key)
                {
                    case "商品名": r.Product = val; break;
                    case "お届け予定日時": r.ScheduledDelivery = JpDate.Normalize(val); break;
                    default: info[key] = val; break;
                }
            }
            r.Info = info.Count > 0 ? info : null;
            r.Events = events;
            r.Delivered = ParcelResult.IsDeliveredStatus(r.Status);
            if (r.Delivered == true) r.DeliveredAt = events.LastOrDefault(e => ParcelResult.IsDeliveredStatus(e.Status))?.DateTime;
            r.ShippedOn = events.FirstOrDefault()?.DateTime?.Split(' ')[0];
            yield return r;
        }
    }

    internal static string Text(IElement? e) => e is null ? "" : JpDate.Clean(e.TextContent);
    internal static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    internal static string? JoinNonEmpty(params string?[] parts)
    {
        var s = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return s.Length > 0 ? s : null;
    }
}
