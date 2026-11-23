using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ParcelTrackingMcp;

public enum Carrier { Yamato, Sagawa, JapanPost }

public static class Carriers
{
    public static string Code(this Carrier c) => c switch
    {
        Carrier.Yamato => "yamato",
        Carrier.Sagawa => "sagawa",
        _ => "japanpost",
    };

    public static string Label(this Carrier c) => c switch
    {
        Carrier.Yamato => "ヤマト運輸",
        Carrier.Sagawa => "佐川急便",
        _ => "日本郵便",
    };

    public static Carrier? Parse(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => null,
        "yamato" or "ヤマト" or "ヤマト運輸" or "kuroneko" or "クロネコ" => Carrier.Yamato,
        "sagawa" or "佐川" or "佐川急便" => Carrier.Sagawa,
        "japanpost" or "japan_post" or "jp" or "yubin" or "日本郵便" or "郵便" or "ゆうパック" => Carrier.JapanPost,
        _ => throw new ModelContextProtocol.McpException($"carrier が分かりません: {s}（yamato / sagawa / japanpost）"),
    };
}

/// <summary>荷物の状況の 1 行（履歴）。</summary>
public sealed record ParcelEvent(string Status, string? DateTime, string? Office, string? Detail = null, string? PostalCode = null);

/// <summary>1 件の伝票番号の照会結果。</summary>
public sealed class ParcelResult
{
    public required string Number { get; init; }
    public string? Carrier { get; set; }
    public string? CarrierName { get; set; }
    public bool Found { get; set; }
    /// <summary>現在の状況（例: 配達完了、輸送中、持戻（ご不在））。</summary>
    public string? Status { get; set; }
    public string? StatusDetail { get; set; }
    public bool? Delivered { get; set; }
    public string? Product { get; set; }
    public string? ScheduledDelivery { get; set; }
    public string? ShippedOn { get; set; }
    public string? DeliveredAt { get; set; }
    /// <summary>そのほかページに載っている項目（個数・サイズ・担当店の電話など）。</summary>
    public Dictionary<string, string>? Info { get; set; }
    public List<ParcelEvent>? Events { get; set; }
    public string? Url { get; set; }
    /// <summary>自動判定のときに問い合わせた会社。</summary>
    public List<string>? Checked { get; set; }
    public List<string>? Errors { get; set; }
    public string? Note { get; set; }

    public static bool IsDeliveredStatus(string? s) =>
        s is not null && Regex.IsMatch(s, "配達完了|お届け済み|お届け先にお届け済み|投函完了|受取完了|窓口でお渡し|返品完了");
}

public static partial class TrackingNumber
{
    /// <summary>全角を半角に、ハイフン・空白を取り除き、英字を大文字にする。</summary>
    public static string Normalize(string raw)
    {
        var s = raw.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>先頭 11 桁を 7 で割った余りが末尾の検査数字と一致するか（ヤマト・佐川・日本郵便の 12 桁で使われている）。</summary>
    public static bool Mod7Valid(string digits12) =>
        digits12.Length == 12 && digits12.All(char.IsAsciiDigit) &&
        long.Parse(digits12[..11], CultureInfo.InvariantCulture) % 7 == digits12[11] - '0';

    /// <summary>
    /// 番号の形から、問い合わせる会社を可能性の高い順に返す。空なら形が合わない。
    /// 12 桁は 3 社とも使い、検査数字の計算も同じなので形だけでは決まらない。
    /// </summary>
    public static (List<Carrier> Candidates, string Reason) Detect(string number)
    {
        if (InternationalPost().IsMatch(number))
            return ([Carrier.JapanPost], "国際郵便の番号（英字 2 文字＋数字 9 桁＋国名 2 文字）");
        if (!number.All(char.IsAsciiDigit))
            return ([], "数字以外が含まれていて、どの会社の形にも合わない");
        return number.Length switch
        {
            12 when Mod7Valid(number) => ([Carrier.Yamato, Carrier.JapanPost, Carrier.Sagawa],
                "12 桁で検査数字が合う。ヤマト・日本郵便・佐川のどれでもありうる"),
            12 => ([Carrier.JapanPost, Carrier.Sagawa],
                "12 桁だが検査数字（先頭 11 桁 ÷ 7 の余り）が合わないので、ヤマトではない"),
            11 or 13 => ([Carrier.JapanPost], $"{number.Length} 桁は日本郵便（書留・特定記録など）の形"),
            10 or 14 => ([Carrier.Sagawa, Carrier.JapanPost], $"{number.Length} 桁。佐川か日本郵便の可能性"),
            _ => ([], $"{number.Length} 桁はどの会社の形にも合わない"),
        };
    }

    [GeneratedRegex(@"^[A-Z]{2}\d{9}[A-Z]{2}$")]
    private static partial Regex InternationalPost();
}

/// <summary>各社のページの日時表記（年がないものを含む）を「yyyy-MM-dd HH:mm」にそろえる。</summary>
public static partial class JpDate
{
    private static readonly TimeZoneInfo Jst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    public static DateTime NowJst => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Jst).DateTime;

    public static string? Normalize(string? raw, int? year = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = Clean(raw);
        var m = Pattern().Match(s);
        if (!m.Success) return s;
        int mon = int.Parse(m.Groups["mo"].Value), day = int.Parse(m.Groups["d"].Value);
        int y;
        if (m.Groups["y"].Success) y = int.Parse(m.Groups["y"].Value);
        else
        {
            // 年がないときは今年とし、2 か月以上先になるなら去年とみなす
            var now = NowJst;
            y = year ?? now.Year;
            if (year is null && DateTime.TryParse($"{y}-{mon:00}-{day:00}", CultureInfo.InvariantCulture, out var d) && d > now.AddDays(60)) y--;
        }
        var date = $"{y:0000}-{mon:00}-{day:00}";
        if (m.Groups["h"].Success) date += $" {int.Parse(m.Groups["h"].Value):00}:{int.Parse(m.Groups["mi"].Value):00}";
        var rest = s[(m.Index + m.Length)..].Trim();
        return rest.Length > 0 ? $"{date} {rest}" : date;
    }

    /// <summary>空白をつめ、全角数字などを半角にする。</summary>
    public static string Clean(string s) =>
        Spaces().Replace(s.Normalize(NormalizationForm.FormKC), " ").Trim();

    [GeneratedRegex(@"^(?:(?<y>\d{4})\s*[/年-]\s*)?(?<mo>\d{1,2})\s*[/月-]\s*(?<d>\d{1,2})\s*日?(?:\s*(?<h>\d{1,2})\s*[:時]\s*(?<mi>\d{2})\s*分?)?")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
