using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StajEvrak.Core;

/*
 * Bölüm 4.6 — Google Form soru başlıklarını sistemdeki değerlere eşleme.
 *
 * Duyuruya göre Google Form'da bulunması gereken bilgiler:
 *   Ek-17 sütunları (Adı, Soyadı, T.C. No / Uyruğu, Doğum Tarihi, Sağlık Yardım Statüsü,
 *   Staj Başlangıç / Bitiş Tarihi, Staj Yaptığı Gün Sayısı, Devam Etmediği Günler,
 *   Yurtdışı Stajı mı? (E/H), İşletme Adı-Adresi)
 *   + öğrenci numarası, öğrencinin iletişim (telefon) numarası, öğrencinin e-posta adresi.
 *
 * Soru başlıkları serbest yazıldığı için anahtar kelime kuralları sırayla denenir
 * (özelden genele). Hiçbir kural tutmazsa Ek16Schema etiketleriyle genel eşleme yapılır.
 */

/// <summary>Google Form'daki tek bir soru (FB_PUBLIC_LOAD_DATA_ içinden okunur).</summary>
public sealed class GoogleFormQuestion
{
    // Google Forms soru tipleri
    public const int ShortAnswer = 0;
    public const int Paragraph = 1;
    public const int MultipleChoice = 2;
    public const int Dropdown = 3;
    public const int Checkboxes = 4;
    public const int Date = 9;

    public string Title { get; init; } = "";
    public string EntryId { get; init; } = "";
    public int Type { get; init; }
    public bool Required { get; init; }
    public List<string> Options { get; init; } = new();

    public bool IsChoice => Type is MultipleChoice or Dropdown or Checkboxes;
}

/// <summary>Bir soru için gönderilecek form alanları.</summary>
public sealed class GoogleFormAnswer
{
    public List<KeyValuePair<string, string>> PostPairs { get; } = new();
    public List<KeyValuePair<string, string>> PrefillPairs { get; } = new();
    public string DisplayValue { get; set; } = "";
    public bool Ok => PostPairs.Count > 0;
}

public static class GoogleFormFieldMapper
{
    private static readonly Regex LoadDataRe = new(
        @"var\s+FB_PUBLIC_LOAD_DATA_\s*=\s*(\[[\s\S]*?\])\s*;\s*(?:</script>|var\s|$)",
        RegexOptions.Compiled);

    // ------------------------------------------------------------------ form okuma
    public static List<GoogleFormQuestion> ParseQuestions(string html)
    {
        var list = new List<GoogleFormQuestion>();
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
                // q = [itemId, başlık, açıklama, tip, [[entryId, seçenekler, zorunlu, ...]]]
                if (q.ValueKind != JsonValueKind.Array || q.GetArrayLength() < 5) continue;
                var title = q[1].ValueKind == JsonValueKind.String ? q[1].GetString() ?? "" : "";
                var type = q[3].ValueKind == JsonValueKind.Number ? q[3].GetInt32() : -1;
                var answers = q[4];
                if (string.IsNullOrWhiteSpace(title) || answers.ValueKind != JsonValueKind.Array || answers.GetArrayLength() == 0)
                    continue;
                var firstAns = answers[0];
                if (firstAns.ValueKind != JsonValueKind.Array || firstAns.GetArrayLength() == 0) continue;

                var idElem = firstAns[0];
                var entryId = idElem.ValueKind switch
                {
                    JsonValueKind.Number => idElem.GetInt64().ToString(CultureInfo.InvariantCulture),
                    JsonValueKind.String => idElem.GetString() ?? "",
                    _ => ""
                };
                if (string.IsNullOrEmpty(entryId)) continue;

                var options = new List<string>();
                if (firstAns.GetArrayLength() > 1 && firstAns[1].ValueKind == JsonValueKind.Array)
                {
                    foreach (var opt in firstAns[1].EnumerateArray())
                    {
                        if (opt.ValueKind == JsonValueKind.Array && opt.GetArrayLength() > 0 &&
                            opt[0].ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(opt[0].GetString()))
                            options.Add(opt[0].GetString()!.Trim());
                    }
                }

                var required = firstAns.GetArrayLength() > 2 && firstAns[2].ValueKind == JsonValueKind.Number && firstAns[2].GetInt32() == 1;
                list.Add(new GoogleFormQuestion
                {
                    Title = title.Trim(), EntryId = entryId, Type = type, Required = required, Options = options
                });
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return list;
    }

    // ------------------------------------------------------------------ başlık → değer anahtarı
    /// <summary>Soru başlığına karşılık gelen değer anahtarını döndürür; eşleşme yoksa null.</summary>
    public static string ResolveKey(string questionTitle)
    {
        var spaced = TextUtils.Fold(questionTitle);
        var f = spaced.Replace(" ", "");
        if (f.Length == 0) return null;
        var tokens = spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Has(params string[] parts) => parts.Any(p => f.Contains(p, StringComparison.Ordinal));
        bool Token(params string[] words) => tokens.Any(t => words.Contains(t));

        // --- Ek-17'ye özgü sütunlar
        if (Has("yurtdisi")) return "yurtdisi";
        if (Has("devametmedig", "devamsiz", "gelmedig", "gelmeyeceg", "calismadig", "calismayacag")) return "devam_etmedigi_gunler";
        if (Has("saglik")) return "saglik_ek17";

        // --- Mühendis bilgileri
        if (Has("muhendis"))
            return Has("bolum", "mezun") ? "muhendis_bolumu" : "muhendis_sayisi";

        // --- İşletme / firma bilgileri (öğrenci alanlarından önce: "İşyeri Telefonu" öğrenci telefonu değildir)
        var company = Has("isletme", "firma", "isyeri", "kurum", "sirket");
        if (company && !Has("yetkili"))
        {
            var hasName = Has("adi", "unvan", "ismi");
            var hasAddress = Has("adres");
            if (hasName && hasAddress) return "isletme_adi_adresi";
            if (hasAddress) return "firma_adresi";
            if (Has("faks", "fax")) return "firma_faks";
            if (Has("eposta", "email", "mail")) return "firma_eposta";
            if (Has("telefon") || Token("tel")) return "firma_telefon";
            return "firma_adi";
        }

        // --- Öğrenci bilgileri
        if (Has("kimlik", "tcno") || Token("tc") || spaced.StartsWith("t c ", StringComparison.Ordinal))
            return Has("uyruk", "uyrug") ? "tc_uyruk" : "tc_kimlik_no";
        if (Has("uyruk", "uyrug")) return "uyruk";
        if (Has("dogum")) return "dogum_tarihi";
        if (Has("baslangic", "baslama")) return "staj_baslangic";
        if (Has("bitis")) return "staj_bitis";
        if (Has("oncekistaj", "dahaonce", "oncedenyapilan", "oncedenyaptigi")) return "onceki_staj_gun";
        if (Has("gunsayisi", "kacgun", "yaptigigun", "stajsuresi", "toplamgun")) return "staj_gun_sayisi";
        if (Has("stajgunleri", "haftalikgun", "calisacagigun", "stajyapacagigun")) return "staj_gunleri";
        if (Has("eposta", "email", "mail")) return "eposta";
        if (Has("iletisim", "telefon", "gsm", "ceptel", "cepno") || Token("tel", "cep")) return "telefon";
        if (Has("ogrencino", "ogrencinumara", "okulno", "okulnumara") || f is "no" or "numara" or "numaraniz") return "ogrenci_no";
        if (Has("ikamet", "adres")) return "ikametgah_adresi";
        if (Has("ogretimyili", "akademikyil")) return "ogretim_yili";
        if (Has("yariyil", "donem")) return "yariyil";
        if (Has("bolum", "program")) return "bolum";

        // --- Ad / Soyad (Ek-17'de ayrı sütunlar)
        if (Has("adisoyad", "adsoyad", "adivesoyad", "advesoyad", "isimsoyisim", "isimvesoyisim", "adsoyisim"))
            return "ad_soyad";
        if (Has("soyad", "soyisim")) return "soyad";
        if (f is "ad" or "adi" or "adiniz" or "isim" or "isminiz" ||
            Has("ogrenciadi", "ogrencininadi", "ogrenciismi", "ogrencininismi"))
            return "ad";

        // --- Genel yedek: Ek-16 şema etiketleri
        return ResolveBySchema(f);
    }

    private static string ResolveBySchema(string folded)
    {
        foreach (var field in Ek16Schema.Fields)
        {
            var candidates = new[] { field.Label }.Concat(field.Aliases)
                .Select(x => TextUtils.Fold(x).Replace(" ", ""))
                .Where(x => x.Length >= 4);
            if (candidates.Any(c => folded == c || folded.Contains(c, StringComparison.Ordinal)))
                return field.Key;
        }
        return null;
    }

    // ------------------------------------------------------------------ soru tipine göre cevap
    /// <summary>Değeri soru tipine uygun Google Form alan(lar)ına dönüştürür.</summary>
    public static GoogleFormAnswer BuildAnswer(GoogleFormQuestion q, string value)
    {
        var answer = new GoogleFormAnswer();
        value = (value ?? "").Trim();
        if (value.Length == 0) return answer;
        var key = $"entry.{q.EntryId}";

        if (q.Type == GoogleFormQuestion.Date)
        {
            var d = TextUtils.ParseDate(value);
            if (!d.HasValue) return answer;
            answer.PostPairs.Add(new(key + "_year", d.Value.Year.ToString(CultureInfo.InvariantCulture)));
            answer.PostPairs.Add(new(key + "_month", d.Value.Month.ToString(CultureInfo.InvariantCulture)));
            answer.PostPairs.Add(new(key + "_day", d.Value.Day.ToString(CultureInfo.InvariantCulture)));
            answer.PrefillPairs.Add(new(key, d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            answer.DisplayValue = d.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            return answer;
        }

        if (q.IsChoice && q.Options.Count > 0)
        {
            var parts = q.Type == GoogleFormQuestion.Checkboxes
                ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : new[] { value };
            var chosen = parts.Select(p => MatchOption(p, q.Options)).Where(o => o != null).Distinct().ToList();
            foreach (var option in chosen)
            {
                answer.PostPairs.Add(new(key, option));
                answer.PrefillPairs.Add(new(key, option));
            }
            answer.DisplayValue = string.Join(", ", chosen);
            return answer;
        }

        // Kısa yanıt, paragraf veya bilinmeyen tip: metin olarak gönder
        answer.PostPairs.Add(new(key, value));
        answer.PrefillPairs.Add(new(key, value));
        answer.DisplayValue = value;
        return answer;
    }

    /// <summary>Değere en uygun seçeneği bulur (tam eşleşme → başlangıç → rakam → kelime).</summary>
    public static string MatchOption(string value, IReadOnlyList<string> options)
    {
        var v = TextUtils.Fold(value);
        if (v.Length == 0) return null;
        var folded = options.Select(o => (Option: o, Fold: TextUtils.Fold(o))).Where(x => x.Fold.Length > 0).ToList();

        var exact = folded.FirstOrDefault(x => x.Fold == v);
        if (exact.Option != null) return exact.Option;

        // "E" → "Evet", "H" → "Hayır", "Pzt" → "Pazartesi" gibi kısaltmalar ve "Evet" → "E"
        var prefix = folded.FirstOrDefault(x => x.Fold.StartsWith(v, StringComparison.Ordinal) || v.StartsWith(x.Fold + " ", StringComparison.Ordinal));
        if (prefix.Option != null) return prefix.Option;

        // "1 (Anne/Baba)" → "1" veya "1 - Anne/Baba üzerinden"
        var digit = Regex.Match(v, @"^\d+").Value;
        if (digit.Length > 0)
        {
            var byDigit = folded.FirstOrDefault(x => Regex.Match(x.Fold, @"^\d+").Value == digit);
            if (byDigit.Option != null) return byDigit.Option;
        }

        var contains = folded.FirstOrDefault(x => x.Fold.Contains(v, StringComparison.Ordinal) || (x.Fold.Length >= 3 && v.Contains(x.Fold, StringComparison.Ordinal)));
        if (contains.Option != null) return contains.Option;

        // Ortak anlamlı kelime ("Anne/Baba üzerinden" ↔ "Anne veya babadan")
        var words = v.Split(' ').Where(w => w.Length >= 4 && !w.All(char.IsDigit)).ToList();
        var byWord = folded.FirstOrDefault(x => words.Any(w => x.Fold.Split(' ').Contains(w)));
        return byWord.Option;
    }
}
