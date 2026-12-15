using System.Text.RegularExpressions;

namespace StajEvrak.Core;

/*
 * Bölüm 6 — Doğrulama Kuralları (Kısıtlar):
 *  - 6.1 Alan format kontrolleri (Adres sırası, +90 xxx xxx xx xx telefon, E-posta + Telefon zorunluluğu, Faks opsiyonel)
 *  - 6.2 TC Kimlik / Yabancı Kimlik kontrolü (uyruğa göre algoritma veya 99 ile başlayan 11 hane)
 *  - 6.3 Mantık ve tarih kontrolleri (Öğretim yılı tutarlılığı, 30 gün teslim süresi, resmi tatilsiz staj günü)
 *  - 6.4 İşveren / İmza / Onay alanları (Öğrenci ve danışman boş, işveren dolu + kaşe/imza)
 *  - 6.5 Mühendis sayısı kuralı (En az 1; 5'in altındaysa mezun olduğu bölüm zorunlu)
 *
 * NYP: DocumentRule soyut sınıfı + çok biçimli Evaluate() çağrısı.
 */

public sealed class RuleCheckResult
{
    public string Code { get; init; } = "";
    public string Section { get; init; } = "";
    public string Title { get; init; } = "";
    public string Status { get; init; } = "pass"; // pass | fail | warn
    public string Message { get; init; } = "";
    public string Suggestion { get; init; } = "";
}

public sealed class RuleContext
{
    public Dictionary<string, string> FormData { get; init; } = new();
    public Dictionary<string, string> ExtractedData { get; init; } = new();
    public ParsedDocument Parsed { get; init; }
    public List<string> SelectedWeekdays { get; init; } = new();
    public DatasetRecord Dataset { get; init; }

    public bool Readable => Parsed?.Readable == true;

    public string Value(string key)
    {
        if (Readable && ExtractedData.TryGetValue(key, out var docVal) && !string.IsNullOrWhiteSpace(docVal))
            return docVal.Trim();
        return FormValue(key);
    }

    public string FormValue(string key) =>
        FormData.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";

    public string DocValue(string key) =>
        ExtractedData.TryGetValue(key, out var v) ? (v ?? "").Trim() : "";
}

public abstract class DocumentRule
{
    public abstract string Code { get; }
    public abstract string Section { get; }
    public abstract string Title { get; }

    public abstract RuleCheckResult Evaluate(RuleContext ctx);

    protected RuleCheckResult Pass(string message, string suggestion = "") =>
        new() { Code = Code, Section = Section, Title = Title, Status = "pass", Message = message, Suggestion = suggestion };

    protected RuleCheckResult Warn(string message, string suggestion = "") =>
        new() { Code = Code, Section = Section, Title = Title, Status = "warn", Message = message, Suggestion = suggestion };

    protected RuleCheckResult Fail(string message, string suggestion = "") =>
        new() { Code = Code, Section = Section, Title = Title, Status = "fail", Message = message, Suggestion = suggestion };
}

// 6.1 Adres sırası: Mahalle, Cadde/Sokak, Bina No, Daire No, İlçe/İl
public sealed class AddressFormatRule : DocumentRule
{
    private static readonly Regex MahRe = new(@"\b(mahalle(si)?|mah\.?|mh\.?)\b", RegexOptions.IgnoreCase);
    private static readonly Regex StreetRe = new(@"\b(cadde(si)?|cad\.?|cd\.?|sokak|sokagi|sok\.?|sk\.?|bulvar(i)?|blv\.?)\b", RegexOptions.IgnoreCase);
    private static readonly Regex BinaRe = new(@"(\bbina\s*(no)?\b|\bno\s*[:.]?\s*\d+)", RegexOptions.IgnoreCase);
    private static readonly Regex DaireRe = new(@"(\bdaire\s*(no)?\b|\bd\s*[:.]?\s*\d+|\bkat\s*[:.]?\s*\d+)", RegexOptions.IgnoreCase);
    private static readonly Regex IlceIlRe = new(@"[a-z0-9]{2,}\s*/\s*[a-z0-9]{2,}", RegexOptions.IgnoreCase);

    public override string Code => "address_format";
    public override string Section => "6.1";
    public override string Title => "Adres Formatı (Mahalle → Cadde/Sokak → Bina No → Daire No → İlçe/İl)";

    public static string ValidateSingle(string raw, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return $"{fieldLabel} boş.";
        var folded = TextUtils.Fold(raw.Replace("/", " / "));
        // Fold() '/' işaretini boşluğa çevirdiği için İlçe/İl kontrolünü orijinal metnin küçültülmüşüyle yap
        var lower = TextUtils.TrLower(raw);

        var mMah = MahRe.Match(folded);
        var mStreet = StreetRe.Match(folded);
        var mBina = BinaRe.Match(folded);
        var mDaire = DaireRe.Match(folded);
        var mIlceIl = IlceIlRe.Match(TextUtils.Fold(raw.Replace("/", "SLASHMARK")).Replace("slashmark", "/"));

        var missing = new List<string>();
        if (!mMah.Success) missing.Add("Mahalle");
        if (!mStreet.Success) missing.Add("Cadde/Sokak");
        if (!mBina.Success) missing.Add("Bina No (No:...)");
        if (!mDaire.Success) missing.Add("Daire No (D:...)");
        if (!mIlceIl.Success) missing.Add("İlçe/İl (Örn. İzmit/Kocaeli)");

        if (missing.Count > 0)
            return $"{fieldLabel} eksik bileşen(ler) içeriyor: {string.Join(", ", missing)}.";

        // Sıra kontrolü (ham metindeki konumlara paralel yaklaşık sıra)
        var rawFolded = raw; // index'ler folded ile hizalı olmayabileceği için folded üzerinde ilce/il bul
        var idxIlce = folded.LastIndexOf(' ');
        if (mIlceIl.Success)
        {
            var slashIdx = lower.LastIndexOf('/');
            if (slashIdx >= 0) idxIlce = slashIdx;
        }
        if (!(mMah.Index < mStreet.Index && mStreet.Index < mBina.Index && mBina.Index < mDaire.Index && mDaire.Index < mIlceIl.Index))
            return $"{fieldLabel} bileşenleri 'Mahalle, Cadde/Sokak, Bina No, Daire No, İlçe/İl' sırasıyla yazılmalıdır.";

        return null;
    }

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var errors = new List<string>();
        var ikamet = ctx.Value("ikametgah_adresi");
        var firma = ctx.Value("firma_adresi");

        var err1 = ValidateSingle(ikamet, "İkametgâh Adresi");
        if (err1 != null) errors.Add(err1);
        var err2 = ValidateSingle(firma, "İşyeri Adresi");
        if (err2 != null) errors.Add(err2);

        return errors.Count == 0
            ? Pass("İkametgâh ve işyeri adresleri beklenen sıra ve formatta.")
            : Fail(string.Join(" ", errors), "Örnek format: Yeni Mah., Atatürk Cad., No:12, D:4, İzmit/Kocaeli");
    }
}

// 6.1 Telefon formatı: +90 xxx xxx xx xx
public sealed class PhoneFormatRule : DocumentRule
{
    public static readonly Regex PhoneRe = new(@"^\+90 \d{3} \d{3} \d{2} \d{2}$");

    public override string Code => "phone_format";
    public override string Section => "6.1";
    public override string Title => "Telefon Formatı (+90 xxx xxx xx xx)";

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var errors = new List<string>();
        var tel = ctx.Value("telefon");
        var ftel = ctx.Value("firma_telefon");

        if (!PhoneRe.IsMatch(tel)) errors.Add($"Öğrenci telefonu ('{tel}') '+90 xxx xxx xx xx' formatında değil.");
        if (!PhoneRe.IsMatch(ftel)) errors.Add($"İşyeri telefonu ('{ftel}') '+90 xxx xxx xx xx' formatında değil.");

        return errors.Count == 0
            ? Pass("Öğrenci ve işyeri telefonları '+90 xxx xxx xx xx' formatına uygun.")
            : Fail(string.Join(" ", errors), "Örnek: +90 532 111 22 33");
    }
}

// 6.1 E-posta + Telefon zorunluluğu ve Faks opsiyonel
public sealed class EmailPhoneFaxRule : DocumentRule
{
    public override string Code => "email_phone_fax";
    public override string Section => "6.1";
    public override string Title => "E-posta + Telefon Zorunluluğu ve Faks (Opsiyonel)";

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var errors = new List<string>();
        var eposta = ctx.Value("eposta");
        var tel = ctx.Value("telefon");
        var feposta = ctx.Value("firma_eposta");
        var ftel = ctx.Value("firma_telefon");

        if (string.IsNullOrWhiteSpace(eposta) || !RegistrationValidator.EmailRe.IsMatch(eposta))
            errors.Add("Geçerli öğrenci e-postası zorunludur.");
        if (string.IsNullOrWhiteSpace(tel))
            errors.Add("Öğrenci telefonu zorunludur.");
        if (string.IsNullOrWhiteSpace(feposta) || !RegistrationValidator.EmailRe.IsMatch(feposta))
            errors.Add("Geçerli işyeri e-postası zorunludur.");
        if (string.IsNullOrWhiteSpace(ftel))
            errors.Add("İşyeri telefonu zorunludur.");

        return errors.Count == 0
            ? Pass("Öğrenci ve işyeri için e-posta ile telefon mevcut; faks alanı opsiyonel olarak kontrol edildi.")
            : Fail(string.Join(" ", errors));
    }
}

// 6.2 TC Kimlik / Yabancı Kimlik Kontrolü
public sealed class IdentityNumberRule : DocumentRule
{
    public override string Code => "identity_number";
    public override string Section => "6.2";
    public override string Title => "T.C. / Yabancı Kimlik Numarası Kontrolü";

    public static string ValidateIdentity(string uyruk, string kimlik)
    {
        var id = (kimlik ?? "").Trim();
        var foldedUyruk = TextUtils.Fold(uyruk ?? "");
        var isForeign = foldedUyruk.Contains("yabanci") || (!string.IsNullOrEmpty(foldedUyruk) && foldedUyruk != "tc" && foldedUyruk != "t c");

        if (id.Length != 11 || !id.All(char.IsAsciiDigit))
            return "Kimlik numarası tam 11 rakamdan oluşmalıdır.";

        if (isForeign)
        {
            if (!id.StartsWith("99", StringComparison.Ordinal))
                return "Yabancı uyruklu öğrenciler için kimlik numarası '99' ile başlamalıdır.";
            return null;
        }

        if (id[0] == '0')
            return "T.C. kimlik numarasının ilk hanesi 0 olamaz.";
        if (id.StartsWith("99", StringComparison.Ordinal))
            return "99 ile başlayan kimlik numaraları için Uyruk alanı 'Yabancı' seçilmelidir.";
        if (!IsValidTcChecksum(id))
            return "T.C. kimlik numarası doğrulama algoritmasından geçmedi (10. ve 11. haneler geçersiz).";

        return null;
    }

    public static bool IsValidTcChecksum(string tc)
    {
        if (tc.Length != 11 || tc[0] == '0' || !tc.All(char.IsAsciiDigit)) return false;
        var d = tc.Select(c => c - '0').ToArray();
        var odd = d[0] + d[2] + d[4] + d[6] + d[8];
        var even = d[1] + d[3] + d[5] + d[7];
        var d10 = ((odd * 7 - even) % 10 + 10) % 10;
        var d11 = (d.Take(10).Sum()) % 10;
        return d[9] == d10 && d[10] == d11;
    }

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var uyruk = ctx.Value("uyruk");
        var tc = ctx.Value("tc_kimlik_no");
        var err = ValidateIdentity(uyruk, tc);
        return err == null
            ? Pass($"Kimlik numarası uyruk ({(string.IsNullOrWhiteSpace(uyruk) ? "T.C." : uyruk)}) kuralına uygun.")
            : Fail(err);
    }
}

// 6.3 Öğretim yılı tutarlılığı
public sealed class AcademicYearConsistencyRule : DocumentRule
{
    private static readonly Regex YearRe = new(@"^(\d{4})\s*-\s*(\d{4})$");

    public override string Code => "academic_year";
    public override string Section => "6.3";
    public override string Title => "Öğretim Yılı ve Yarıyıl Tutarlılığı";

    public static string Validate(string academicYear, string semester, string startStr, string endStr)
    {
        var oy = (academicYear ?? "").Trim();
        var m = YearRe.Match(oy);
        if (!m.Success)
            return "Öğretim yılı 'YYYY-YYYY' (ör. 2025-2026) formatında olmalıdır.";

        var y1 = int.Parse(m.Groups[1].Value);
        var y2 = int.Parse(m.Groups[2].Value);
        if (y2 != y1 + 1)
            return $"Öğretim yılı ardışık olmalıdır (ör. {y1}-{y1 + 1}).";

        var semFolded = TextUtils.Fold(semester ?? "");
        if (semFolded != "guz" && semFolded != "bahar" && semFolded != "yaz")
            return "Yarıyıl bilgisi (Güz, Bahar veya Yaz) belirtilmelidir.";

        var start = TextUtils.ParseDate(startStr);
        var end = TextUtils.ParseDate(endStr);
        if (!start.HasValue || !end.HasValue)
            return "Staj başlangıç ve bitiş tarihleri geçerli olmalıdır.";
        if (end < start)
            return "Staj bitiş tarihi başlangıç tarihinden önce olamaz.";

        var (winStart, winEnd, label) = semFolded switch
        {
            "guz" => (new DateTime(y1, 9, 1), new DateTime(y2, 2, DateTime.DaysInMonth(y2, 2)), "Güz (Eylül–Şubat)"),
            "bahar" => (new DateTime(y2, 1, 1), new DateTime(y2, 9, 30), "Bahar (Ocak–Eylül)"),
            _ => (new DateTime(y2, 6, 1), new DateTime(y2, 10, 15), "Yaz (Haziran–Ekim)")
        };

        if (start.Value < winStart || end.Value > winEnd)
            return $"Staj tarihleri ({start:dd.MM.yyyy} – {end:dd.MM.yyyy}) '{y1}-{y2} {semester}' dönemi ({label}) ile uyumlu değil.";

        return null;
    }

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var err = Validate(ctx.Value("ogretim_yili"), ctx.Value("yariyil"), ctx.Value("staj_baslangic"), ctx.Value("staj_bitis"));
        return err == null
            ? Pass($"{ctx.Value("ogretim_yili")} {ctx.Value("yariyil")} öğretim yılı ve staj tarihleri tutarlı.")
            : Fail(err);
    }
}

// 6.3 Teslim tarihi (en az 30 gün önce + önerilen tarih)
public sealed class SubmissionDeadlineRule : DocumentRule
{
    public override string Code => "submission_deadline";
    public override string Section => "6.3";
    public override string Title => "Teslim Tarihi (En Az 30 Gün Önce)";

    public static (bool Ok, string Message, string SuggestedDate) Check(string startStr, string submitDateStr)
    {
        var start = TextUtils.ParseDate(startStr);
        if (!start.HasValue)
            return (false, "Staj başlangıç tarihi geçersiz.", "");

        var submitDate = TextUtils.ParseDate(submitDateStr) ?? DateTime.Today;
        var diffDays = (start.Value.Date - submitDate.Date).Days;
        var recommendedSubmit = start.Value.AddDays(-30);
        var recommendedStart = submitDate.AddDays(30);

        if (diffDays >= 30)
            return (true, $"Teslim tarihi ({submitDate:dd.MM.yyyy}) staj başlangıcından {diffDays} gün önce (≥ 30 gün).", "");

        return (false,
            $"Belge staj başlangıcından ({start:dd.MM.yyyy}) en az 30 gün önce teslim edilmelidir (mevcut fark: {diffDays} gün).",
            $"Önerilen en geç teslim tarihi: {recommendedSubmit:dd.MM.yyyy} (veya en erken staj başlangıcı: {recommendedStart:dd.MM.yyyy})");
    }

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var (ok, msg, suggestion) = Check(ctx.Value("staj_baslangic"), ctx.Value("teslim_tarihi"));
        return ok ? Pass(msg) : Fail(msg, suggestion);
    }
}

// 6.3 Staj gün sayısı kontrolü (seçilen günler - resmi tatiller ↔ form ve belge)
public sealed class InternshipDayCountRule : DocumentRule
{
    public override string Code => "internship_days";
    public override string Section => "6.3";
    public override string Title => "Staj Gün Sayısı ve Resmi Tatil Kontrolü";

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var start = TextUtils.ParseDate(ctx.Value("staj_baslangic"));
        var end = TextUtils.ParseDate(ctx.Value("staj_bitis"));
        if (!start.HasValue || !end.HasValue || end < start)
            return Fail("Staj gün sayısı hesaplanabilmesi için geçerli başlangıç ve bitiş tarihi gerekir.");

        var weekdays = ctx.SelectedWeekdays
            .Select(d => int.TryParse(d, out var n) ? n : -1)
            .Where(n => n >= 0 && n <= 5)
            .Distinct()
            .ToList();
        if (weekdays.Count == 0)
            weekdays = new List<int> { 0, 1, 2, 3, 4 };

        var calc = new TurkishHolidayCalendar().CountInternshipDays(start.Value, end.Value, weekdays);
        var enteredStr = ctx.FormValue("staj_gun_sayisi");
        var docStr = ctx.DocValue("staj_gun_sayisi");

        var holidaysNote = calc.SkippedHolidays.Count > 0
            ? $" Çıkarılan resmi tatiller ({calc.SkippedHolidays.Count}): {string.Join(", ", calc.SkippedHolidays.Select(h => $"{h.Date} {h.Name}"))}."
            : " Bu aralıkta seçilen günlere denk gelen resmi tatil yok.";

        var mismatches = new List<string>();
        if (!int.TryParse(TextUtils.DigitsOnly(enteredStr), out var enteredDays) || enteredDays != calc.Count)
            mismatches.Add($"sistemdeki gün sayısı ({enteredStr}) hesaplanan ({calc.Count}) ile uyuşmuyor");
        if (ctx.Readable && !string.IsNullOrWhiteSpace(docStr))
        {
            if (!int.TryParse(TextUtils.DigitsOnly(docStr), out var docDays) || docDays != calc.Count)
                mismatches.Add($"belgedeki gün sayısı ({docStr}) hesaplanan ({calc.Count}) ile uyuşmuyor");
        }

        if (mismatches.Count == 0)
            return Pass($"Hesaplanan net staj günü: {calc.Count} iş günü.{holidaysNote}");

        return Fail($"Net staj günü {calc.Count} olarak hesaplandı ancak {string.Join(" ve ", mismatches)}.{holidaysNote}",
            $"Staj Gün Sayısı alanını {calc.Count} olarak güncelleyin.");
    }
}

// 6.4 İşveren / İmza / Onay alanları
public sealed class ApprovalAreasRule : DocumentRule
{
    public override string Code => "approval_areas";
    public override string Section => "6.4";
    public override string Title => "İşveren Kaşe/İmza ve Onay Alanları";

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        if (ctx.Parsed == null || ctx.Parsed.Approval == null)
            return Warn("Belge henüz analiz edilmediği için imza/kaşe alanları doğrulanamadı.");

        var a = ctx.Parsed.Approval;
        var issues = new List<string>();

        if (a.StudentApprovalFilled)
            issues.Add("Öğrenci onay kısmı boş olmalıdır ancak belgede dolu/imzalı görünüyor.");
        if (a.AdvisorApprovalFilled)
            issues.Add("Staj danışmanı onay kısmı boş olmalıdır ancak belgede dolu/imzalı görünüyor.");

        var employerTextFilled = !string.IsNullOrWhiteSpace(ctx.Value("firma_adi")) &&
                                 !string.IsNullOrWhiteSpace(ctx.Value("yetkili_ad_soyad")) &&
                                 !string.IsNullOrWhiteSpace(ctx.Value("yetkili_unvan"));
        if (!employerTextFilled)
            issues.Add("İşveren / yetkili metin alanları eksiksiz doldurulmalıdır.");

        if (!a.EmployerHasSignatureOrStamp && ctx.Parsed.ImageCount == 0)
            issues.Add("İşveren bölümünde kaşe veya imza tespit edilemedi.");

        if (issues.Count == 0)
            return Pass("Öğrenci ve staj danışmanı onay kısımları boş; işveren kısmı kaşe/imza dahil dolu.");

        return Fail(string.Join(" ", issues),
            "Öğrenci/danışman onaylarını boş bırakın; işveren alanını doldurup kaşe ve imza ekleyin.");
    }
}

// 6.5 Mühendis Sayısı Kuralı
public sealed class EngineerCountRule : DocumentRule
{
    public override string Code => "engineer_count";
    public override string Section => "6.5";
    public override string Title => "Mühendis Sayısı ve Mezuniyet Bölümü Kuralı";

    public override RuleCheckResult Evaluate(RuleContext ctx)
    {
        var raw = ctx.Value("muhendis_sayisi");
        if (!int.TryParse(TextUtils.DigitsOnly(raw), out var count) || count < 1)
            return Fail("İşyerindeki mühendis sayısı en az 1 olmalıdır.");

        if (count < 5)
        {
            var dept = ctx.Value("muhendis_bolumu");
            if (string.IsNullOrWhiteSpace(dept))
                return Fail($"İşyerindeki mühendis sayısı 5'in altında ({count}) olduğu için mühendisin mezun olduğu bölüm belirtilmelidir.",
                    "Mühendisin mezun olduğu bölümü (ör. Yazılım Mühendisliği) girin.");

            return Warn($"Mühendis sayısı 5'in altında ({count}). Mezun olduğu bölüm belirtildi: {dept}.");
        }

        return Pass($"İşyerinde {count} mühendis bulunuyor (≥ 5).");
    }
}

/// <summary>Tüm Bölüm 6 kurallarını çok biçimli olarak çalıştıran doğrulama motoru.</summary>
public sealed class DocumentRuleEngine
{
    private readonly IReadOnlyList<DocumentRule> _rules = new DocumentRule[]
    {
        new AddressFormatRule(),
        new PhoneFormatRule(),
        new EmailPhoneFaxRule(),
        new IdentityNumberRule(),
        new AcademicYearConsistencyRule(),
        new SubmissionDeadlineRule(),
        new InternshipDayCountRule(),
        new ApprovalAreasRule(),
        new EngineerCountRule(),
    };

    public List<RuleCheckResult> Run(RuleContext ctx) => _rules.Select(r => r.Evaluate(ctx)).ToList();
}
