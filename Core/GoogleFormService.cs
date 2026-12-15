using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StajEvrak.Core;

/*
 * Bölüm 4.6 — Google Form Otomatik Doldurma / Gönderme Katmanı.
 * Belge "Tamamlandı" statüsüne geçtiğinde, belgedeki ve formdaki bilgiler
 * öğrencinin girdiği Google Form bağlantısına otomatik olarak gönderilir.
 *
 * NYP: FormSubmissionServiceBase soyut sınıfından türetilen GoogleFormSubmissionService.
 */

public sealed class GoogleFormSubmissionResult
{
    public bool Success { get; set; }
    public string AttemptedAt { get; set; } = "";
    public string FormUrl { get; set; } = "";
    public string ResponseUrl { get; set; } = "";
    public string PrefilledUrl { get; set; } = "";
    public int? HttpStatusCode { get; set; }
    public int MatchedFieldCount { get; set; }
    public Dictionary<string, string> MappedFields { get; set; } = new();
    public string Message { get; set; } = "";
    public bool RequiresAuthFallback { get; set; }
}

public abstract class FormSubmissionServiceBase
{
    public abstract Task<GoogleFormSubmissionResult> SubmitAsync(Application app, DatasetRecord dataset = null);
}

public sealed class GoogleFormSubmissionService : FormSubmissionServiceBase
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 8,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private static readonly Regex LoadDataRe = new(
        @"var\s+FB_PUBLIC_LOAD_DATA_\s*=\s*(\[[\s\S]*?\])\s*;\s*(?:</script>|var\s|$)",
        RegexOptions.Compiled);

    public override async Task<GoogleFormSubmissionResult> SubmitAsync(Application app, DatasetRecord dataset = null)
    {
        var result = new GoogleFormSubmissionResult
        {
            AttemptedAt = TextUtils.NowString(),
            FormUrl = app.GoogleFormUrl ?? "",
        };

        if (string.IsNullOrWhiteSpace(app.GoogleFormUrl))
        {
            result.Message = "Başvuruda Google Form URL'si tanımlanmamış.";
            return result;
        }

        if (!ApplicationFormParser.GoogleFormRe.IsMatch(app.GoogleFormUrl.Trim()))
        {
            result.Message = "Google Form URL formatı geçersiz.";
            return result;
        }

        var values = BuildPayloadValues(app, dataset);

        try
        {
            using var getReq = new HttpRequestMessage(HttpMethod.Get, app.GoogleFormUrl.Trim());
            getReq.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh; Intel Mac OS X) StajEvrak/1.0");
            using var getResp = await Http.SendAsync(getReq);
            var finalViewUrl = getResp.RequestMessage?.RequestUri?.ToString() ?? app.GoogleFormUrl.Trim();
            result.HttpStatusCode = (int)getResp.StatusCode;

            if (finalViewUrl.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase))
            {
                result.RequiresAuthFallback = true;
                result.PrefilledUrl = app.GoogleFormUrl.Trim();
                result.Message = "Google Form oturum açma (kurumsal Google hesabı) gerektirdiği için arka plan HTTP isteği yönlendirildi; yönetici tek tıkla ön-doldurulmuş formu açabilir.";
                return result;
            }

            var html = await getResp.Content.ReadAsStringAsync();
            var entries = ParseFormEntries(html);
            var baseFormUrl = NormalizeBaseFormUrl(finalViewUrl);
            var responseUrl = baseFormUrl + "/formResponse";
            result.ResponseUrl = responseUrl;

            if (entries.Count == 0)
            {
                result.RequiresAuthFallback = true;
                result.PrefilledUrl = finalViewUrl;
                result.Message = "Google Form HTML içeriğinden soru alanları (FB_PUBLIC_LOAD_DATA_) okunamadı (form kapalı veya oturum gerektiriyor olabilir).";
                return result;
            }

            var postPairs = new List<KeyValuePair<string, string>>();
            var queryParts = new List<string>();

            foreach (var (title, entryId) in entries)
            {
                var matchedVal = MatchValue(title, values);
                if (string.IsNullOrWhiteSpace(matchedVal)) continue;
                var key = $"entry.{entryId}";
                postPairs.Add(new KeyValuePair<string, string>(key, matchedVal));
                result.MappedFields[title] = matchedVal;
                queryParts.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(matchedVal)}");
            }

            result.MatchedFieldCount = result.MappedFields.Count;
            result.PrefilledUrl = baseFormUrl + "/viewform?usp=pp_url" +
                                  (queryParts.Count > 0 ? "&" + string.Join("&", queryParts) : "");

            if (postPairs.Count == 0)
            {
                result.RequiresAuthFallback = true;
                result.Message = "Google Form'daki soru başlıkları Ek-16 alanlarıyla eşleştirilemedi.";
                return result;
            }

            using var postReq = new HttpRequestMessage(HttpMethod.Post, responseUrl)
            {
                Content = new FormUrlEncodedContent(postPairs)
            };
            postReq.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Macintosh; Intel Mac OS X) StajEvrak/1.0");
            using var postResp = await Http.SendAsync(postReq);
            var postFinalUrl = postResp.RequestMessage?.RequestUri?.ToString() ?? responseUrl;
            result.HttpStatusCode = (int)postResp.StatusCode;

            if (postResp.StatusCode == HttpStatusCode.OK &&
                !postFinalUrl.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase))
            {
                result.Success = true;
                result.Message = $"Google Form'a {result.MatchedFieldCount} alan otomatik olarak kaydedildi.";
                return result;
            }

            result.RequiresAuthFallback = true;
            result.Message = $"Google Form yanıtı HTTP {(int)postResp.StatusCode} döndürdü (oturum veya zorunlu alan kısıtı olabilir). Ön-doldurulmuş bağlantı hazırlandı.";
            return result;
        }
        catch (Exception ex)
        {
            result.RequiresAuthFallback = true;
            result.PrefilledUrl = app.GoogleFormUrl.Trim();
            result.Message = $"Google Form'a erişilirken hata oluştu: {ex.Message}";
            return result;
        }
    }

    private static string NormalizeBaseFormUrl(string url)
    {
        var idx = url.IndexOf("/viewform", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) return url[..idx];
        idx = url.IndexOf("/formResponse", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) return url[..idx];
        idx = url.IndexOf("/edit", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) return url[..idx];
        return url.Split('?', '#')[0].TrimEnd('/');
    }

    private static List<(string Title, string EntryId)> ParseFormEntries(string html)
    {
        var list = new List<(string, string)>();
        var m = LoadDataRe.Match(html ?? "");
        if (!m.Success) return list;

        try
        {
            using var doc = JsonDocument.Parse(m.Groups[1].Value);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2) return list;
            var formMeta = root[1];
            if (formMeta.ValueKind != JsonValueKind.Array || formMeta.GetArrayLength() < 2) return list;
            var questions = formMeta[1];
            if (questions.ValueKind != JsonValueKind.Array) return list;

            foreach (var q in questions.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Array || q.GetArrayLength() < 5) continue;
                var title = q[1].ValueKind == JsonValueKind.String ? q[1].GetString() ?? "" : "";
                var answers = q[4];
                if (string.IsNullOrWhiteSpace(title) || answers.ValueKind != JsonValueKind.Array || answers.GetArrayLength() == 0)
                    continue;
                var firstAns = answers[0];
                if (firstAns.ValueKind != JsonValueKind.Array || firstAns.GetArrayLength() == 0) continue;
                var idElem = firstAns[0];
                string entryId = idElem.ValueKind switch
                {
                    JsonValueKind.Number => idElem.GetInt64().ToString(),
                    JsonValueKind.String => idElem.GetString() ?? "",
                    _ => ""
                };
                if (!string.IsNullOrEmpty(entryId)) list.Add((title.Trim(), entryId));
            }
        }
        catch (JsonException) { }
        return list;
    }

    private static Dictionary<string, string> BuildPayloadValues(Application app, DatasetRecord dataset)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var docExtracted = app.CurrentDocument?.ExtractedData;

        foreach (var f in Ek16Schema.Fields)
        {
            var val = docExtracted != null && docExtracted.TryGetValue(f.Key, out var dv) && !string.IsNullOrWhiteSpace(dv)
                ? dv.Trim()
                : app.Field(f.Key);
            if (f.Kind == "date" && !string.IsNullOrWhiteSpace(val))
                val = TextUtils.FormatDateTr(val);
            values[f.Key] = val;
        }

        values["staj_gunleri"] = string.Join(", ", app.StajGunleri.Select(Ek16Schema.WeekdayName));
        if (dataset?.OncekiStajGun != null)
            values["onceki_staj_gun"] = dataset.OncekiStajGun.Value.ToString();
        return values;
    }

    private static string MatchValue(string questionTitle, Dictionary<string, string> values)
    {
        var folded = TextUtils.Fold(questionTitle).Replace(" ", "");
        if (folded.Length == 0) return "";

        foreach (var f in Ek16Schema.Fields)
        {
            var candidates = new[] { f.Label }.Concat(f.Aliases).Concat(f.SectionAliases)
                .Select(x => TextUtils.Fold(x).Replace(" ", ""))
                .Where(x => x.Length >= 3);

            foreach (var c in candidates)
            {
                if (folded == c || folded.Contains(c) || (c.Length >= 6 && c.Contains(folded)))
                    return values.TryGetValue(f.Key, out var v) ? v : "";
            }
        }

        if (folded.Contains("stajgunleri") || folded.Contains("haftalikgun"))
            return values.TryGetValue("staj_gunleri", out var sg) ? sg : "";
        if (folded.Contains("oncekistaj"))
            return values.TryGetValue("onceki_staj_gun", out var og) ? og : "";

        return "";
    }
}
