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
    /// <summary>Formda olup sistemdeki bir değerle eşleştirilemeyen (veya değeri boş olan) sorular.</summary>
    public List<string> UnmatchedFields { get; set; } = new();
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
            var questions = GoogleFormFieldMapper.ParseQuestions(html);
            var baseFormUrl = NormalizeBaseFormUrl(finalViewUrl);
            var responseUrl = baseFormUrl + "/formResponse";
            result.ResponseUrl = responseUrl;

            if (questions.Count == 0)
            {
                result.RequiresAuthFallback = true;
                result.PrefilledUrl = finalViewUrl;
                result.Message = "Google Form HTML içeriğinden soru alanları (FB_PUBLIC_LOAD_DATA_) okunamadı (form kapalı veya oturum gerektiriyor olabilir).";
                return result;
            }

            var postPairs = new List<KeyValuePair<string, string>>();
            var queryParts = new List<string>();
            var missingRequired = new List<string>();

            foreach (var q in questions)
            {
                var valueKey = GoogleFormFieldMapper.ResolveKey(q.Title);
                var raw = valueKey != null && values.TryGetValue(valueKey, out var v) ? v : "";
                var answer = GoogleFormFieldMapper.BuildAnswer(q, raw);
                if (!answer.Ok)
                {
                    result.UnmatchedFields.Add(q.Title);
                    if (q.Required) missingRequired.Add(q.Title);
                    continue;
                }
                postPairs.AddRange(answer.PostPairs);
                queryParts.AddRange(answer.PrefillPairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
                result.MappedFields[q.Title] = answer.DisplayValue;
            }

            result.MatchedFieldCount = result.MappedFields.Count;
            result.PrefilledUrl = baseFormUrl + "/viewform?usp=pp_url" +
                                  (queryParts.Count > 0 ? "&" + string.Join("&", queryParts) : "");

            if (postPairs.Count == 0)
            {
                result.RequiresAuthFallback = true;
                result.Message = "Google Form'daki soru başlıkları Ek-16 / Ek-17 alanlarıyla eşleştirilemedi.";
                return result;
            }

            if (missingRequired.Count > 0)
            {
                result.RequiresAuthFallback = true;
                result.Message = "Google Form'daki zorunlu soru(lar) doldurulamadı: " + string.Join(", ", missingRequired) +
                                 ". Ön-doldurulmuş bağlantı hazırlandı; eksik alanlar elle tamamlanabilir.";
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
                result.Message = $"Google Form'a {result.MatchedFieldCount} alan otomatik olarak kaydedildi." +
                                 (result.UnmatchedFields.Count > 0 ? $" Eşleşmeyen (zorunlu olmayan) soru: {string.Join(", ", result.UnmatchedFields)}." : "");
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

    /// <summary>
    /// Forma gönderilebilecek tüm değerler. Ek-17 sütunları, Ek-17 üreticisiyle aynı biçimlendirme
    /// fonksiyonlarından geçirilir; böylece Google Form ile Ek-17 belgesi aynı bilgileri içerir.
    /// Öncelik: belgeden okunan değer → başvuru formu → veri seti.
    /// </summary>
    internal static Dictionary<string, string> BuildPayloadValues(Application app, DatasetRecord dataset)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in Ek16Schema.Fields)
        {
            var val = Ek17GeneratorBase.ValueFor(app, f.Key);
            if (string.IsNullOrWhiteSpace(val) && dataset != null) val = dataset.Get(f.Key) ?? "";
            if (f.Kind == "date" && !string.IsNullOrWhiteSpace(val))
                val = TextUtils.FormatDateTr(val);
            values[f.Key] = val ?? "";
        }

        // Ek-17 sütunları
        var fullName = Ek17GeneratorBase.Fallback(values["ad_soyad"], app.StudentName);
        var (firstName, lastName) = Ek17GeneratorBase.SplitName(fullName);
        values["ad_soyad"] = fullName;
        values["ad"] = firstName;
        values["soyad"] = lastName;
        values["tc_uyruk"] = Ek17GeneratorBase.FormatTcAndNationality(app).Replace("\n", " / ");
        values["saglik_ek17"] = Ek17GeneratorBase.FormatHealthStatus(
            Ek17GeneratorBase.Fallback(values["saglik_yardimi"], dataset?.SaglikYardimi));
        values["devam_etmedigi_gunler"] = Ek17GeneratorBase.FormatAbsentDays(app);
        values["yurtdisi"] = Ek17GeneratorBase.FormatAbroadFlag(app);
        values["isletme_adi_adresi"] = Ek17GeneratorBase.FormatCompanyBlock(app).Replace("\n", " - ");

        // Diğer bilgiler
        values["staj_gunleri"] = string.Join(", ", (app.StajGunleri ?? new List<string>()).Select(Ek16Schema.WeekdayName));
        if (dataset?.OncekiStajGun != null)
            values["onceki_staj_gun"] = dataset.OncekiStajGun.Value.ToString();
        if (string.IsNullOrWhiteSpace(values["ogrenci_no"])) values["ogrenci_no"] = app.StudentNo ?? "";
        return values;
    }
}
