using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using StajEvrak.Data;

namespace StajEvrak.Core;

/// <summary>İş mantığı katmanı: başvuru oluşturma, evrak yükleme, analiz, hocaya gönderim ve statü yönetimi.</summary>
public sealed class OperationResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public List<string> Errors { get; init; } = new();
    public object Payload { get; init; }

    public static OperationResult Success(string message, object payload = null) => new() { Ok = true, Message = message, Payload = payload };
    public static OperationResult Fail(string message, List<string> errors = null, object payload = null) =>
        new() { Ok = false, Message = message, Errors = errors ?? new List<string> { message }, Payload = payload };
}

/// <summary>Formdan okunan Ek-16 verisi.</summary>
public sealed class ApplicationFormData
{
    public Dictionary<string, string> Data { get; init; } = new();
    public List<string> Days { get; init; } = new();
    public string Url { get; init; }
    public List<string> Errors { get; init; } = new();
    public string UrlError { get; init; }

    public bool Ok => Errors.Count == 0 && UrlError == null;
}

/// <summary>Arayüzden gelen Ek-16 form verisini okur ve Bölüm 6 doğrulama kurallarını uygular.</summary>
public sealed class ApplicationFormParser
{
    public static readonly Regex GoogleFormRe = new(
        @"^https://(docs\.google\.com/forms/(u/\d+/)?d/(e/)?[A-Za-z0-9_-]{10,}(/(viewform|edit|formResponse))?([?#].*)?|forms\.gle/[A-Za-z0-9_-]{6,})$");

    public ApplicationFormData Parse(IFormCollection form)
    {
        var data = new Dictionary<string, string>();
        var errors = new List<string>();

        foreach (var f in Ek16Schema.Fields)
        {
            var value = form[f.Key].ToString().Trim();
            if (f.InputType != "textarea") value = TextUtils.CollapseSpaces(value);
            data[f.Key] = value;
            if (f.Required && value.Length == 0) errors.Add($"'{f.Label}' alanı boş bırakılamaz.");
        }

        // 6.2 Uyruğa göre T.C. / Yabancı Kimlik kontrolü
        if (data["tc_kimlik_no"].Length > 0)
        {
            var idErr = IdentityNumberRule.ValidateIdentity(data["uyruk"], data["tc_kimlik_no"]);
            if (idErr != null) errors.Add(idErr);
        }

        // 6.1 E-posta & Telefon formatları
        foreach (var key in new[] { "eposta", "firma_eposta" })
            if (data[key].Length > 0 && !RegistrationValidator.EmailRe.IsMatch(data[key]))
                errors.Add($"'{Ek16Schema.FieldsByKey[key].Label}' geçerli bir e-posta değil.");

        foreach (var key in new[] { "telefon", "firma_telefon" })
            if (data[key].Length > 0 && !PhoneFormatRule.PhoneRe.IsMatch(data[key]))
                errors.Add($"'{Ek16Schema.FieldsByKey[key].Label}' '+90 xxx xxx xx xx' formatında olmalıdır (Örn. +90 532 111 22 33).");

        // 6.1 Adres sıra ve bileşen kontrolü
        if (data["ikametgah_adresi"].Length > 0)
        {
            var err = AddressFormatRule.ValidateSingle(data["ikametgah_adresi"], "İkametgâh Adresi");
            if (err != null) errors.Add(err + " Örnek: Yeni Mah., Atatürk Cad., No:12, D:4, İzmit/Kocaeli");
        }
        if (data["firma_adresi"].Length > 0)
        {
            var err = AddressFormatRule.ValidateSingle(data["firma_adresi"], "İşyeri Adresi");
            if (err != null) errors.Add(err + " Örnek: Yeni Mah., Atatürk Cad., No:12, D:4, İzmit/Kocaeli");
        }

        // 6.3 Öğretim yılı, tarih ve 30 gün teslim süresi kontrolü
        var start = TextUtils.ParseDate(data["staj_baslangic"]);
        var end = TextUtils.ParseDate(data["staj_bitis"]);
        if (start.HasValue && end.HasValue && end < start)
            errors.Add("Staj bitiş tarihi başlangıç tarihinden önce olamaz.");

        if (data["ogretim_yili"].Length > 0 && data["yariyil"].Length > 0 && start.HasValue && end.HasValue && end >= start)
        {
            var yearErr = AcademicYearConsistencyRule.Validate(data["ogretim_yili"], data["yariyil"], data["staj_baslangic"], data["staj_bitis"]);
            if (yearErr != null) errors.Add(yearErr);
        }

        if (start.HasValue)
        {
            var (deadlineOk, deadlineMsg, suggestion) = SubmissionDeadlineRule.Check(data["staj_baslangic"], data["teslim_tarihi"]);
            if (!deadlineOk) errors.Add($"{deadlineMsg} {suggestion}");
        }

        // 6.5 Sayısal alanlar ve mühendis sayısı kuralı
        if (data["staj_gun_sayisi"].Length > 0 && !data["staj_gun_sayisi"].All(char.IsAsciiDigit))
            errors.Add($"'{Ek16Schema.FieldsByKey["staj_gun_sayisi"].Label}' sayı olmalıdır.");

        var engRaw = data["muhendis_sayisi"];
        if (engRaw.Length > 0)
        {
            if (!int.TryParse(engRaw, out var engCount) || engCount < 1)
                errors.Add("İşyerindeki mühendis sayısı en az 1 olmalıdır.");
            else if (engCount < 5 && string.IsNullOrWhiteSpace(data["muhendis_bolumu"]))
                errors.Add("Mühendis sayısı 5'in altında olduğu için 'Mühendisin Mezun Olduğu Bölüm' alanı zorunludur.");
        }

        var valid = Ek16Schema.Weekdays.Select(w => w.Value).ToHashSet();
        var days = form["staj_gunleri"].Where(d => d != null && valid.Contains(d)).Distinct().ToList();
        if (days.Count == 0) errors.Add("Staj yapılacak haftalık günlerden en az birini seçiniz.");

        var url = form["google_form_url"].ToString().Trim();
        string urlError = null;
        if (url.Length > 0 && !GoogleFormRe.IsMatch(url))
            urlError = "Girilen Google Form URL'si geçerli değil. Örnek: https://docs.google.com/forms/d/e/.../viewform veya https://forms.gle/...";

        return new ApplicationFormData
        {
            Data = data, Days = days, Url = url.Length > 0 ? url : null, Errors = errors, UrlError = urlError
        };
    }
}

public sealed class ApplicationService
{
    private readonly ApplicationRepository _apps;
    private readonly DocumentRepository _docs;
    private readonly DatasetRepository _dataset;
    private readonly string _uploadFolder;
    private readonly UploadValidationPipeline _pipeline;
    private readonly OcrService _ocr;
    private readonly FormSubmissionServiceBase _googleForms;
    private readonly ApplicationFormParser _formParser = new();
    private readonly Ek16FieldExtractor _extractor = new();
    private readonly DocumentComparator _comparator = new();

    public ApplicationService(ApplicationRepository apps, DocumentRepository docs, DatasetRepository dataset,
                              string uploadFolder, UploadValidationPipeline pipeline,
                              OcrService ocr, FormSubmissionServiceBase googleForms)
    {
        _apps = apps;
        _docs = docs;
        _dataset = dataset;
        _uploadFolder = uploadFolder;
        _pipeline = pipeline;
        _ocr = ocr;
        _googleForms = googleForms;
    }

    public IReadOnlyList<string> ValidationChecks => _pipeline.Checks;

    public ApplicationFormData ParseForm(IFormCollection form) => _formParser.Parse(form);

    // ------------------------------------------------------------------ form
    public OperationResult Create(Student student, ApplicationFormData form)
    {
        if (!form.Ok) return OperationResult.Fail("Form hatalı", form.Errors);
        var id = _apps.Create(student.Id, form.Data, form.Days, form.Url);
        return OperationResult.Success("Başvuru bilgileri kaydedildi. Şimdi Ek-16 belgenizi yükleyebilirsiniz.", id);
    }

    public OperationResult Update(User actor, Application app, ApplicationFormData form)
    {
        if (!actor.CanModify(app)) return OperationResult.Fail("Tamamlandı statüsündeki belgeler güncellenemez.");
        if (!form.Ok) return OperationResult.Fail("Form hatalı", form.Errors);
        app.FormData = form.Data;
        app.StajGunleri = form.Days;
        app.GoogleFormUrl = form.Url;
        if (actor is Student) app.ResetAdminSubmission();
        _apps.Save(app);
        if (app.CurrentDocument != null && app.Status != DocumentStatus.TAMAMLANDI)
            Analyze(app, actor, "Form bilgileri güncellendi, yeniden karşılaştırıldı");
        return OperationResult.Success("Başvuru bilgileri güncellendi.");
    }

    // ------------------------------------------------------------------ yükleme
    public OperationResult Upload(User actor, Application app, UploadedFile file)
    {
        if (!actor.CanModify(app)) return OperationResult.Fail("Tamamlandı statüsündeki belgeye yeni evrak yüklenemez.");
        var check = _pipeline.Run(file);
        if (!check.Ok) return OperationResult.Fail(check.Errors[0], check.Errors);

        var folder = Path.Combine(_uploadFolder, app.Id.ToString());
        Directory.CreateDirectory(folder);
        var stored = Guid.NewGuid().ToString("N") + file.Extension;
        File.WriteAllBytes(Path.Combine(folder, stored), file.Content);

        var name = file.FileName.Length > 200 ? file.FileName[..200] : file.FileName;
        var doc = new Document
        {
            ApplicationId = app.Id, OriginalName = name, StoredName = stored,
            Extension = file.Extension, SizeBytes = file.Size,
        };
        doc.Id = _docs.Add(doc);
        foreach (var d in app.Documents) d.IsCurrent = false;
        app.Documents.Insert(0, doc);
        if (actor is Student) app.ResetAdminSubmission();

        Transition(app, DocumentStatus.YUKLENDI, actor, $"Evrak yüklendi: {doc.OriginalName}");
        Analyze(app, actor);
        return OperationResult.Success("Evrak başarıyla yüklendi ve analiz edildi.", doc);
    }

    // analiz
    public ComparisonReport Analyze(Application app, User actor, string note = "")
    {
        var doc = app.CurrentDocument;
        if (doc == null) return null;
        Transition(app, DocumentStatus.INCELENIYOR, actor, string.IsNullOrEmpty(note) ? "Belge analiz ediliyor" : note);

        var parser = ParserFactory.ForExtension(doc.Extension, _ocr); // çok biçimli okuyucu + OCR seçimi
        ParsedDocument parsed;
        try
        {
            parsed = parser.Parse(File.ReadAllBytes(FilePath(app, doc)));
        }
        catch (Exception ex)
        {
            parsed = new ParsedDocument { Source = parser.SourceName, Readable = false, Note = $"Belge okunurken hata oluştu: {ex.Message}" };
        }

        var extracted = parsed.Readable ? _extractor.Extract(parsed) : new Dictionary<string, string>();
        var dataset = _dataset.FindForStudent(app.Field("tc_kimlik_no"), app.Field("ogrenci_no"));
        var report = _comparator.Compare(app.FormData, parsed, extracted, dataset, app.StajGunleri);
        // Uyumlu bulunan alanlarda doğrulanmış değer saklanır (Google Form / Ek-17 doğru biçimi kullansın);
        // belgeden okunan ham değer raporda görünmeye devam eder.
        foreach (var item in report.Items.Where(i => i.Status is ItemStatus.Match or ItemStatus.OcrClose))
            if (!string.IsNullOrWhiteSpace(app.Field(item.Key)))
                extracted[item.Key] = app.Field(item.Key);
        _docs.UpdateAnalysis(doc.Id, extracted, report);
        doc.ExtractedData = extracted;
        doc.Report = report;

        if (report.ManualReview)
            _apps.Save(app); // İnceleniyor statüsünde kalır (manuel inceleme)
        else if (report.Ready)
            Transition(app, DocumentStatus.ONAYLANDI, actor, "Otomatik kontrol başarılı — teslime hazır");
        else
            Transition(app, DocumentStatus.HATALI_EKSIK, actor, string.Join("; ", report.Messages.Take(2)));
        return report;
    }

    // ------------------------------------------------------------------ hocaya gönderim (kapsam kapısı)
    public OperationResult SubmitToAdmin(Student student, Application app)
    {
        if (!student.CanModify(app) || app.Status == DocumentStatus.TAMAMLANDI)
            return OperationResult.Fail("Tamamlandı statüsündeki belge tekrar gönderilemez.");

        var report = app.CurrentDocument?.Report;
        if (report == null || !report.Ready || app.Status != DocumentStatus.ONAYLANDI)
            return OperationResult.Fail("Ek-16 belgesi, manuel girilen bilgiler ve doğrulama kuralları tamamen uyumlu olmadan başvuru hocaya gönderilemez.");

        if (app.SubmittedToAdmin)
            return OperationResult.Success("Başvurunuz zaten hocaya gönderilmiş.");

        app.MarkSubmittedToAdmin();
        _apps.Save(app);
        _apps.LogStatus(app.Id, app.Status, app.Status, student.Id, "Başvuru öğrenci tarafından hocaya (admin onayına) gönderildi");
        return OperationResult.Success("Başvurunuz hocaya (admin paneline) başarıyla gönderildi.");
    }

    // statü
    private void Transition(Application app, DocumentStatus target, User actor, string note)
    {
        var old = app.ChangeStatus(target, actor);
        _apps.Save(app);
        if (old != target) _apps.LogStatus(app.Id, old, target, actor.Id, note);
    }

    public async Task<OperationResult> AdminSetStatusAsync(User actor, Application app, DocumentStatus target, string note)
    {
        if (actor is not Admin) return OperationResult.Fail("Bu işlem için yetkiniz yok.");
        var old = app.ChangeStatus(target, actor);
        if (old == target) return OperationResult.Success("Statü zaten bu durumda.");

        if (target == DocumentStatus.HATALI_EKSIK)
            app.ResetAdminSubmission();
        else if (target == DocumentStatus.TAMAMLANDI)
            app.MarkSubmittedToAdmin();

        if (!string.IsNullOrWhiteSpace(note)) app.AdminNote = note;
        _apps.Save(app);
        _apps.LogStatus(app.Id, old, target, actor.Id, string.IsNullOrWhiteSpace(note) ? "Yönetici tarafından değiştirildi" : note);

        var msg = $"Statü '{old.Label()}' → '{target.Label()}' olarak güncellendi.";
        if (target == DocumentStatus.HATALI_EKSIK)
            msg += " Başvuru düzeltme için öğrenciye iade edildi.";
        else if (target == DocumentStatus.TAMAMLANDI && !string.IsNullOrWhiteSpace(app.GoogleFormUrl))
        {
            var gfResult = await SubmitGoogleFormAsync(app, actor);
            msg += " " + gfResult.Message;
        }
        return OperationResult.Success(msg);
    }

    public async Task<GoogleFormSubmissionResult> SubmitGoogleFormAsync(Application app, User actor)
    {
        var dataset = _dataset.FindForStudent(app.Field("tc_kimlik_no"), app.Field("ogrenci_no"));
        var res = await _googleForms.SubmitAsync(app, dataset);
        app.GoogleFormResult = res;
        app.GoogleFormSubmitted = res.Success;
        app.GoogleFormSubmittedAt = res.Success ? TextUtils.NowString() : app.GoogleFormSubmittedAt;
        _apps.Save(app);
        _apps.LogStatus(app.Id, app.Status, app.Status, actor.Id,
            res.Success ? $"Google Form otomatik gönderildi ({res.MatchedFieldCount} alan)" : $"Google Form denemesi: {res.Message}");
        return res;
    }

    public OperationResult Delete(User actor, Application app)
    {
        if (!actor.CanModify(app)) return OperationResult.Fail("Tamamlandı statüsündeki belgeler silinemez.");
        _apps.Delete(app.Id);
        var folder = Path.Combine(_uploadFolder, app.Id.ToString());
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        return OperationResult.Success("Başvuru silindi.");
    }

    public string FilePath(Application app, Document doc) => Path.Combine(_uploadFolder, app.Id.ToString(), doc.StoredName);
}

public sealed class DatasetService
{
    private readonly DatasetRepository _repo;
    private readonly UploadValidationPipeline _pipeline;
    private readonly string _archiveFolder;

    public DatasetService(DatasetRepository repo, UploadValidationPipeline pipeline, string archiveFolder)
    {
        _repo = repo;
        _pipeline = pipeline;
        _archiveFolder = archiveFolder;
    }

    public (OperationResult Result, ImportResult Import) ImportFile(UploadedFile file, bool replace)
    {
        var check = _pipeline.Run(file);
        if (!check.Ok) return (OperationResult.Fail(check.Errors[0]), null);

        var import = ImporterFactory.ForExtension(file.Extension).Import(file.Content);
        if (!import.Ok)
            return (OperationResult.Fail(import.Errors.FirstOrDefault() ?? "Geçerli satır bulunamadı."), import);

        Directory.CreateDirectory(_archiveFolder);
        File.WriteAllBytes(Path.Combine(_archiveFolder, $"{Guid.NewGuid().ToString("N")[..8]}_{file.FileName}"), file.Content);
        if (replace) _repo.Clear();
        var (inserted, updated) = _repo.UpsertMany(import.Records, file.FileName);
        var msg = $"{inserted} yeni kayıt eklendi, {updated} kayıt güncellendi.";
        if (import.Errors.Count > 0) msg += $" {import.Errors.Count} satır hatalı olduğu için atlandı.";
        return (OperationResult.Success(msg), import);
    }
}

/// <summary>Bağımlılıkların tek noktada oluşturulduğu servis kabı</summary>
public sealed class ServiceContainer
{
    private readonly AppSettings _settings;

    public ServiceContainer(AppSettings settings)
    {
        _settings = settings;
        var factory = new AppDbContextFactory(settings.DatabasePath);
        DbFactory = factory;
        Users = new UserRepository(factory);
        Sessions = new SessionRepository(factory);
        Attempts = new LoginAttemptRepository(factory);
        Dataset = new DatasetRepository(factory);
        Applications = new ApplicationRepository(factory);
        Documents = new DocumentRepository(factory);

        Ocr = new OcrService(settings);
        GoogleForms = new GoogleFormSubmissionService();

        Auth = new AuthService(Users, Sessions, Attempts, new Pbkdf2PasswordHasher(),
            settings.MaxFailedLogins, settings.LockMinutes, settings.SessionHours);
        ApplicationService = new ApplicationService(Applications, Documents, Dataset, settings.UploadFolder,
            UploadValidationPipeline.ForDocuments(AppSettings.AllowedDocumentExtensions, settings.MaxDocumentBytes),
            Ocr, GoogleForms);
        DatasetService = new DatasetService(Dataset,
            UploadValidationPipeline.ForDatasets(AppSettings.AllowedDatasetExtensions, settings.MaxDocumentBytes),
            settings.DatasetFolder);
    }

    public AppDbContextFactory DbFactory { get; }
    public UserRepository Users { get; }
    public SessionRepository Sessions { get; }
    public LoginAttemptRepository Attempts { get; }
    public DatasetRepository Dataset { get; }
    public ApplicationRepository Applications { get; }
    public DocumentRepository Documents { get; }
    public OcrService Ocr { get; }
    public FormSubmissionServiceBase GoogleForms { get; }
    public AuthService Auth { get; }
    public ApplicationService ApplicationService { get; }
    public DatasetService DatasetService { get; }

    /// <summary>
    /// Bekleyen migration'ları uygular (dotnet ef migrations add ... ile oluşturulanlar),
    /// hiç admin yoksa varsayılan admin hesabını ekler.
    /// </summary>
    public void Initialize()
    {
        using (var db = DbFactory.Create())
        {
            if (db.Database.GetMigrations().Any())
            {
                try
                {
                    db.Database.Migrate();
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        "Veritabanı migration ile güncellenemedi. Eski sürümden kalan App_Data/staj.db dosyası " +
                        "olabilir: uygulamayı durdurup App_Data klasörünü silin ve tekrar çalıştırın. Ayrıntı: " + ex.Message, ex);
                }
            }
            else
            {
                Console.WriteLine("UYARI: Migration bulunamadı, tablolar EnsureCreated ile oluşturuluyor. " +
                                  "Migration için: dotnet ef migrations add IlkKurulum");
                db.Database.EnsureCreated();
            }
        }
        Directory.CreateDirectory(_settings.UploadFolder);
        if (Users.CountByRole(Role.Admin) == 0)
            Users.Create(_settings.DefaultAdminUsername, _settings.DefaultAdminEmail,
                Auth.Hasher.Hash(_settings.DefaultAdminPassword), Role.Admin, "Sistem Yöneticisi");
    }
}
