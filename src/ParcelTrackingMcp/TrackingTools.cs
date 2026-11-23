using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ParcelTrackingMcp;

/// <summary>伝票番号から荷物の配達状況を調べるツール。</summary>
[McpServerToolType]
public sealed class TrackingTools(
    YamatoClient yamato, SagawaClient sagawa, JapanPostClient japanPost, ILogger<TrackingTools> logger)
{
    private const int MaxNumbers = 30;

    /// <summary>自動判定で問い合わせる順。まとめて照会できる会社を先にして、問い合わせの回数を減らす。</summary>
    private static readonly Carrier[] Order = [Carrier.Yamato, Carrier.JapanPost, Carrier.Sagawa];

    [McpServerTool(Name = "track_parcels", ReadOnly = true, Idempotent = true)]
    [Description("""
        ヤマト運輸・佐川急便・日本郵便の伝票番号（お問い合わせ番号・追跡番号）から、荷物の現在の状況・お届け予定・履歴を返す。
        複数の番号をまとめて渡せる（最大 30 件）。ハイフンや空白はあってもよい。
        carrier を省略すると番号の形から会社を推定し、決まらなければ ヤマト → 日本郵便 → 佐川 の順に、見つかるまで問い合わせる
        （12 桁は 3 社とも使うので、どこの番号か分かっているなら carrier を指定すると速い）。
        照会だけで、再配達の申し込みや日時変更はしない（必要なら url のページから）。
        """)]
    public async Task<object> TrackParcels(
        [Description("伝票番号のリスト（例: [\"1234-5678-9012\"]）")] string[] numbers,
        [Description("会社（yamato / sagawa / japanpost）。省略すると自動で判定。全部の番号に同じ会社を使う")] string? carrier = null,
        [Description("日本郵便の履歴（1 件ずつ詳細ページを読む）も取るか。既定 true。false なら最新の状態だけ")] bool history = true,
        CancellationToken ct = default)
    {
        var fixedCarrier = Carriers.Parse(carrier);
        var list = (numbers ?? []).Select(TrackingNumber.Normalize).Where(n => n.Length > 0).Distinct().ToList();
        if (list.Count == 0) throw new McpException("伝票番号を 1 件以上渡してください。");
        if (list.Count > MaxNumbers) throw new McpException($"一度に調べられるのは {MaxNumbers} 件までです（{list.Count} 件ありました）。");

        var candidates = new Dictionary<string, List<Carrier>>();
        var final = new Dictionary<string, ParcelResult>();
        var lastMiss = new Dictionary<string, ParcelResult>();
        var checkedBy = list.ToDictionary(n => n, _ => new List<string>());
        var errors = list.ToDictionary(n => n, _ => new List<string>());

        foreach (var n in list)
        {
            if (fixedCarrier is { } c) { candidates[n] = [c]; continue; }
            var (cands, reason) = TrackingNumber.Detect(n);
            if (cands.Count == 0)
                final[n] = new ParcelResult { Number = n, Status = "番号の形が合いません", Note = $"{reason}。carrier を指定すれば、その会社に問い合わせます。" };
            else candidates[n] = cands;
        }

        foreach (var c in Order)
        {
            var targets = list.Where(n => !final.ContainsKey(n) && candidates.TryGetValue(n, out var cs) && cs.Contains(c)).ToList();
            if (targets.Count == 0) continue;
            List<ParcelResult> results;
            try
            {
                results = c switch
                {
                    Carrier.Yamato => await yamato.TrackAsync(targets, ct),
                    Carrier.Sagawa => await sagawa.TrackAsync(targets, ct),
                    _ => await japanPost.TrackAsync(targets, history, ct),
                };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "{Carrier} の照会に失敗しました", c.Label());
                var msg = e is McpException ? e.Message : $"取得に失敗しました: {e.Message}";
                foreach (var n in targets) errors[n].Add($"{c.Label()}: {msg}");
                continue;
            }
            foreach (var r in results)
            {
                checkedBy[r.Number].Add(c.Label());
                r.Carrier = c.Code();
                r.CarrierName = c.Label();
                if (r.Found) final[r.Number] = r;
                else lastMiss[r.Number] = r;
            }
        }

        var output = list.Select(n =>
        {
            if (final.TryGetValue(n, out var r))
            {
                if (r.Found && fixedCarrier is null && checkedBy[n].Count > 1) r.Checked = checkedBy[n];
            }
            else if (fixedCarrier is not null && lastMiss.TryGetValue(n, out var miss))
            {
                // 会社を指定したときは、その会社の表示（「伝票番号未登録」など）をそのまま返す
                r = miss;
                r.Note ??= "見つかりませんでした。発送直後でまだ登録されていない、番号の誤り、追跡できる期間を過ぎた、などが考えられます。";
            }
            else
            {
                r = new ParcelResult
                {
                    Number = n,
                    Status = "見つかりません",
                    Checked = checkedBy[n],
                    Note = checkedBy[n].Count > 0
                        ? $"{(checkedBy[n].Count == 1 ? checkedBy[n][0] + "には" : string.Join("・", checkedBy[n]) + "のどれにも")}見つかりませんでした。発送直後でまだ登録されていない、番号の誤り、追跡できる期間（日本郵便は約 100 日）を過ぎた、などが考えられます。"
                        : "どの会社にも問い合わせできませんでした（errors を参照）。",
                };
            }
            if (errors[n].Count > 0) r.Errors = errors[n];
            return r;
        }).ToList();

        return new
        {
            count = output.Count,
            found = output.Count(r => r.Found),
            results = output,
        };
    }

    [McpServerTool(Name = "detect_carrier", ReadOnly = true, Idempotent = true)]
    [Description("""
        伝票番号の形（桁数・検査数字・英字の並び）から、どの会社の番号でありうるかを返す。問い合わせはしない。
        12 桁は 3 社とも使うので候補が複数になる。確かめるには track_parcels を使う。
        """)]
    public object DetectCarrier(
        [Description("伝票番号のリスト")] string[] numbers)
    {
        return (numbers ?? []).Select(raw =>
        {
            var n = TrackingNumber.Normalize(raw);
            var (cands, reason) = TrackingNumber.Detect(n);
            return new
            {
                number = n,
                candidates = cands.Select(c => new { carrier = c.Code(), name = c.Label() }).ToList(),
                reason,
            };
        }).ToList();
    }
}
