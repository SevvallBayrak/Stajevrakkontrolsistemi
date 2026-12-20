namespace StajEvrak.Core;

/*
 * Belgeden okunan bilgiler ile kullanıcının sisteme girdiği bilgilerin karşılaştırılması
 * ve Bölüm 6 doğrulama kurallarının raporlanması.
 */

public abstract class ValueComparer
{
    public abstract string Normalize(string value);
    public bool AreEqual(string a, string b) => Normalize(a) == Normalize(b);
    /// <summary>Birebir eşit değil ama fark yalnızca OCR karakter karıştırmasından mı? (bkz. OcrTolerance)</summary>
    public virtual bool AreClose(string entered, string documentValue) => false;
    public virtual string Display(string value) => value ?? "";
}

public sealed class TextComparer : ValueComparer
{
    public override string Normalize(string value) => TextUtils.Fold(value ?? "").Replace(" ", "");
    public override bool AreClose(string entered, string documentValue) => OcrTolerance.TextClose(entered, documentValue);
}

public sealed class DigitsComparer : ValueComparer
{
    public override string Normalize(string value) => TextUtils.DigitsOnly(value);
    public override bool AreClose(string entered, string documentValue) =>
        Normalize(entered).Length > 0 && Normalize(entered) == Normalize(OcrTolerance.FixDigits(documentValue));
}

public sealed class PhoneComparer : ValueComparer
{
    public override string Normalize(string value) => TextUtils.NormalizePhone(value);
    public override bool AreClose(string entered, string documentValue) =>
        Normalize(entered).Length > 0 && Normalize(entered) == Normalize(OcrTolerance.FixDigits(documentValue));
}

public sealed class EmailComparer : ValueComparer
{
    public override string Normalize(string value) => (value ?? "").Trim().ToLowerInvariant();
    public override bool AreClose(string entered, string documentValue)
    {
        // E-posta: benzer karakterler eşitlenir; uzun adreslerde en fazla 1 harf farkı (rakam farkı yok)
        var a = Normalize(entered);
        var b = Normalize(documentValue).Replace(" ", "");
        if (a.Length == 0 || b.Length == 0) return false;
        return OcrTolerance.OcrDistance(a, b) <= (a.Length >= 12 ? 1 : 0);
    }
}

public sealed class DateComparer : ValueComparer
{
    public override string Normalize(string value)
    {
        var d = TextUtils.ParseDate(value);
        return d.HasValue ? d.Value.ToString("yyyy-MM-dd") : (value ?? "").Trim();
    }

    public override string Display(string value) => TextUtils.FormatDateTr(value);

    public override bool AreClose(string entered, string documentValue)
    {
        var a = TextUtils.ParseDate(entered);
        var b = TextUtils.ParseDate(OcrTolerance.FixDigits((documentValue ?? "").Trim()));
        return a.HasValue && b.HasValue && a.Value == b.Value;
    }
}

public sealed class IntComparer : ValueComparer
{
    public override string Normalize(string value)
    {
        var d = TextUtils.DigitsOnly(value);
        return d.Length == 0 ? "" : (long.TryParse(d, out var n) ? n.ToString() : d);
    }

    public override bool AreClose(string entered, string documentValue) =>
        Normalize(entered).Length > 0 && Normalize(entered) == Normalize(OcrTolerance.FixDigits(documentValue));
}

public static class Comparers
{
    private static readonly Dictionary<string, ValueComparer> ByKind = new()
    {
        ["text"] = new TextComparer(),
        ["digits"] = new DigitsComparer(),
        ["phone"] = new PhoneComparer(),
        ["email"] = new EmailComparer(),
        ["date"] = new DateComparer(),
        ["int"] = new IntComparer(),
    };

    public static ValueComparer For(Ek16Field field) =>
        ByKind.TryGetValue(field.Kind, out var c) ? c : ByKind["text"];
}

// ---------------------------------------------------------------------------
// Rapor
// ---------------------------------------------------------------------------
public static class ItemStatus
{
    public const string Match = "match";
    public const string Mismatch = "mismatch";
    public const string Missing = "missing";
    public const string NotEntered = "not_entered";
    public const string OptionalEmpty = "optional_empty";
    public const string Unread = "unread";
    public const string OcrClose = "ocr_close";

    public static readonly Dictionary<string, string> Labels = new()
    {
        [Match] = "Uyumlu",
        [Mismatch] = "Uyuşmuyor",
        [Missing] = "Belgede boş / bulunamadı",
        [NotEntered] = "Sisteme girilmemiş",
        [OptionalEmpty] = "İsteğe bağlı (boş)",
        [Unread] = "Okunamadı",
        [OcrClose] = "Uyumlu (OCR farkı)",
    };
}

public class ReportItem
{
    public string Key { get; set; }
    public string Label { get; set; }
    public string Group { get; set; }
    public string Status { get; set; }
    public string StatusLabel { get; set; }
    public string Entered { get; set; }
    public string DocumentValue { get; set; }
}

public class DatasetItem
{
    public string Key { get; set; }
    public string Label { get; set; }
    public string Status { get; set; }
    public string StatusLabel { get; set; }
    public string Value { get; set; }
    public string DatasetValue { get; set; }
}

public class ComparisonReport
{
    public string GeneratedAt { get; set; }
    public string Source { get; set; }
    public bool Readable { get; set; }
    public int ImageCount { get; set; }
    public bool OcrUsed { get; set; }
    public string OcrEngine { get; set; }
    public string OcrRawText { get; set; }
    public ApprovalDetection Approval { get; set; }
    public List<ReportItem> Items { get; set; } = new();
    public List<DatasetItem> DatasetItems { get; set; } = new();
    public List<RuleCheckResult> RuleChecks { get; set; } = new();
    public bool DatasetFound { get; set; }
    public Dictionary<string, int> Counts { get; set; } = new();
    public int DatasetMismatch { get; set; }
    public int RuleErrorCount { get; set; }
    public int RuleWarningCount { get; set; }
    public int? CalculatedInternshipDays { get; set; }
    public List<SkippedHoliday> SkippedHolidays { get; set; } = new();
    public string SuggestedSubmissionDate { get; set; }
    public bool Ready { get; set; }
    public bool ManualReview { get; set; }
    public List<string> Messages { get; set; } = new();

    public int Count(string status) => Counts != null && Counts.TryGetValue(status, out var n) ? n : 0;
    public int ProblemCount => Count(ItemStatus.Mismatch) + Count(ItemStatus.Missing) + Count(ItemStatus.NotEntered);
    public int TotalProblems => ProblemCount + RuleErrorCount + (DatasetFound ? DatasetMismatch : 0);
}

public sealed class DocumentComparator
{
    private static readonly (string DocKey, string DatasetKey)[] DatasetMap =
    {
        ("ad_soyad", "ad_soyad"), ("tc_kimlik_no", "tc_kimlik_no"), ("uyruk", "uyruk"),
        ("ogrenci_no", "ogrenci_no"), ("dogum_tarihi", "dogum_tarihi"), ("bolum", "bolum"),
        ("ikametgah_adresi", "ikametgah_adresi"), ("eposta", "eposta"), ("telefon", "telefon"),
        ("saglik_yardimi", "saglik_yardimi"), ("ogretim_yili", "teslim_yili"),
    };

    private readonly DocumentRuleEngine _ruleEngine = new();

    public ComparisonReport Compare(Dictionary<string, string> formData, ParsedDocument parsed,
                                    Dictionary<string, string> extracted, DatasetRecord dataset,
                                    List<string> selectedWeekdays = null)
    {
        formData ??= new();
        extracted ??= new();
        selectedWeekdays ??= new();

        var report = new ComparisonReport
        {
            GeneratedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm"),
            Source = parsed.Source,
            Readable = parsed.Readable,
            ImageCount = parsed.ImageCount,
            OcrUsed = parsed.OcrUsed,
            OcrEngine = parsed.OcrEngine,
            OcrRawText = parsed.OcrRawText,
            Approval = parsed.Approval,
            DatasetFound = dataset != null,
        };

        foreach (var f in Ek16Schema.Fields)
        {
            var cmp = Comparers.For(f);
            var entered = formData.TryGetValue(f.Key, out var e) ? e ?? "" : "";
            var docVal = extracted.TryGetValue(f.Key, out var d) ? d ?? "" : "";
            string status;
            if (!parsed.Readable) status = ItemStatus.Unread;
            else if (cmp.Normalize(docVal).Length == 0) status = f.Required ? ItemStatus.Missing : ItemStatus.OptionalEmpty;
            else if (cmp.Normalize(entered).Length == 0) status = f.Required ? ItemStatus.NotEntered : ItemStatus.Match;
            else if (cmp.AreEqual(entered, docVal)) status = ItemStatus.Match;
            else status = cmp.AreClose(entered, docVal) ? ItemStatus.OcrClose : ItemStatus.Mismatch;

            report.Items.Add(new ReportItem
            {
                Key = f.Key, Label = f.Label, Group = f.Group, Status = status,
                StatusLabel = ItemStatus.Labels[status], Entered = cmp.Display(entered), DocumentValue = cmp.Display(docVal),
            });
        }

        // Belgedeki değeri sisteme girilenle uyumlu (birebir veya OCR farkıyla) bulunan alanlarda
        // doğrulanmış (sisteme girilen) değer kullanılır. Böylece OCR'ın okuyamadığı boşluk/karakter
        // farkları ("+90 5321234567", "No:S") veri seti ve Bölüm 6 kurallarında yanlış hata üretmez.
        var effective = new Dictionary<string, string>(extracted);
        foreach (var it in report.Items.Where(i => i.Status is ItemStatus.Match or ItemStatus.OcrClose))
            if (formData.TryGetValue(it.Key, out var fv) && !string.IsNullOrWhiteSpace(fv))
                effective[it.Key] = fv;

        report.DatasetItems = CompareDataset(formData, effective, dataset, parsed.Readable);
        foreach (var key in ItemStatus.Labels.Keys)
            report.Counts[key] = report.Items.Count(i => i.Status == key);
        report.DatasetMismatch = report.DatasetItems.Count(i => i.Status is ItemStatus.Mismatch or ItemStatus.Missing);

        // Bölüm 6 kuralları
        var ruleCtx = new RuleContext
        {
            FormData = formData,
            ExtractedData = effective,
            Parsed = parsed,
            SelectedWeekdays = selectedWeekdays,
            Dataset = dataset,
        };
        report.RuleChecks = _ruleEngine.Run(ruleCtx);
        report.RuleErrorCount = report.RuleChecks.Count(r => r.Status == "fail");
        report.RuleWarningCount = report.RuleChecks.Count(r => r.Status == "warn");

        var start = TextUtils.ParseDate(ruleCtx.Value("staj_baslangic"));
        var end = TextUtils.ParseDate(ruleCtx.Value("staj_bitis"));
        if (start.HasValue && end.HasValue && end >= start)
        {
            var wdays = selectedWeekdays.Select(x => int.TryParse(x, out var n) ? n : -1).Where(n => n >= 0 && n <= 5).ToList();
            if (wdays.Count == 0) wdays = new List<int> { 0, 1, 2, 3, 4 };
            var calc = new TurkishHolidayCalendar().CountInternshipDays(start.Value, end.Value, wdays);
            report.CalculatedInternshipDays = calc.Count;
            report.SkippedHolidays = calc.SkippedHolidays;
        }

        var deadlineRule = report.RuleChecks.FirstOrDefault(r => r.Code == "submission_deadline" && r.Status == "fail");
        if (deadlineRule != null) report.SuggestedSubmissionDate = deadlineRule.Suggestion;

        report.ManualReview = !parsed.Readable;
        report.Ready = parsed.Readable
                       && report.ProblemCount == 0
                       && report.RuleErrorCount == 0
                       && (!report.DatasetFound || report.DatasetMismatch == 0);

        if (!string.IsNullOrEmpty(parsed.Note)) report.Messages.Add(parsed.Note);
        if (report.Count(ItemStatus.OcrClose) > 0)
            report.Messages.Add($"{report.Count(ItemStatus.OcrClose)} alanda belgedeki değer OCR okuma farkıyla uyumlu kabul edildi (sarı ile işaretli).");
        if (report.Count(ItemStatus.Mismatch) > 0)
            report.Messages.Add($"{report.Count(ItemStatus.Mismatch)} alanda belgedeki değer ile sisteme girilen değer uyuşmuyor.");
        if (report.Count(ItemStatus.Missing) > 0)
            report.Messages.Add($"{report.Count(ItemStatus.Missing)} zorunlu alan belgede boş veya okunamadı.");
        if (report.Count(ItemStatus.NotEntered) > 0)
            report.Messages.Add($"{report.Count(ItemStatus.NotEntered)} alan belgede dolu ancak sisteme girilmemiş.");
        if (report.RuleErrorCount > 0)
            report.Messages.Add($"Bölüm 6 doğrulama kurallarında {report.RuleErrorCount} hata tespit edildi.");
        if (dataset == null)
            report.Messages.Add("Öğrenci, admin tarafından yüklenen veri setinde bulunamadı.");
        else if (report.DatasetMismatch > 0)
            report.Messages.Add($"Öğrenci bilgileri veri setiyle {report.DatasetMismatch} alanda uyuşmuyor.");
        if (report.Ready)
            report.Messages.Insert(0, "Belgedeki bilgiler, manuel form ve tüm doğrulama kuralları uyumlu. Başvuruyu 'Hocaya Gönder' butonuyla iletebilirsiniz.");
        return report;
    }

    private static List<DatasetItem> CompareDataset(Dictionary<string, string> formData, Dictionary<string, string> extracted,
                                                    DatasetRecord dataset, bool readable)
    {
        var items = new List<DatasetItem>();
        if (dataset == null) return items;
        foreach (var (docKey, dsKey) in DatasetMap)
        {
            var f = Ek16Schema.FieldsByKey[docKey];
            var cmp = Comparers.For(f);
            var value = readable && extracted.TryGetValue(docKey, out var ex) && !string.IsNullOrEmpty(ex)
                ? ex
                : (formData.TryGetValue(docKey, out var fv) ? fv : "");
            var dsVal = dataset.Get(dsKey);
            string status;
            if (cmp.Normalize(dsVal).Length == 0) status = ItemStatus.OptionalEmpty;
            else if (cmp.Normalize(value).Length == 0) status = ItemStatus.Missing;
            else if (cmp.AreEqual(value, dsVal)) status = ItemStatus.Match;
            else status = cmp.AreClose(dsVal, value) ? ItemStatus.OcrClose : ItemStatus.Mismatch;

            items.Add(new DatasetItem
            {
                Key = docKey,
                Label = Ek16Schema.DatasetLabels.TryGetValue(dsKey, out var l) ? l : f.Label,
                Status = status,
                StatusLabel = ItemStatus.Labels[status],
                Value = cmp.Display(value),
                DatasetValue = cmp.Display(dsVal),
            });
        }
        return items;
    }
}
