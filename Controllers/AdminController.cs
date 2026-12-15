using System.Text;
using Microsoft.AspNetCore.Mvc;
using StajEvrak.Core;
using StajEvrak.Web;

namespace StajEvrak.Controllers;

/// <summary>Admin paneli (ROLE_ADMIN).</summary>
[Route("admin")]
[RoleRequired(Role.Admin)]
public class AdminController : AppController
{
    private Admin Me => (Admin)CurrentAccount;

    [HttpGet("")]
    public IActionResult Dashboard()
    {
        var counts = Services.Applications.StatusCounts(onlySubmittedToAdmin: true);
        return View(new AdminDashboardVm
        {
            Counts = counts,
            Recent = Services.Applications.Search(onlySubmittedToAdmin: true).Take(6).ToList(),
            Total = counts.Values.Sum(),
            DatasetCount = Services.Dataset.Count(),
            StudentCount = Services.Users.CountByRole(Role.Student),
            FailedToday = Services.Attempts.FailedCountToday(),
            LockedCount = Services.Users.CountLocked(DateTime.Now),
        });
    }

    [HttpGet("basvurular")]
    public IActionResult Applications(string statu, string q, string yil, string yariyil, string tur, string rapor)
    {
        if (statu == DocumentStatus.TAMAMLANDI.ToString())
            return RedirectToAction(nameof(Completed), new { q, yil, yariyil, tur, rapor });
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var allSubmitted = Services.Applications.Search(onlySubmittedToAdmin: true);
        return View(new ApplicationListVm
        {
            Applications = Services.Applications.Search(statu, q, excludeCompleted: true, onlySubmittedToAdmin: true,
                academicYear: yil, semester: yariyil, docKind: tur, reportFilter: rapor),
            Status = statu,
            Query = q ?? "",
            AcademicYear = yil ?? "",
            Semester = yariyil ?? "",
            DocKind = tur ?? "",
            ReportFilter = rapor ?? "",
            AvailableYears = AvailableYears(allSubmitted),
            Counts = Services.Applications.StatusCounts(onlySubmittedToAdmin: true),
        });
    }

    [HttpGet("tamamlandi")]
    public IActionResult Completed(string q, string yil, string yariyil, string tur, string rapor)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var allSubmitted = Services.Applications.Search(onlySubmittedToAdmin: true);
        return View(new ApplicationListVm
        {
            Applications = Services.Applications.Search(DocumentStatus.TAMAMLANDI.ToString(), q,
                onlySubmittedToAdmin: true, academicYear: yil, semester: yariyil, docKind: tur, reportFilter: rapor),
            Query = q ?? "",
            AcademicYear = yil ?? "",
            Semester = yariyil ?? "",
            DocKind = tur ?? "",
            ReportFilter = rapor ?? "",
            AvailableYears = AvailableYears(allSubmitted),
            Counts = Services.Applications.StatusCounts(onlySubmittedToAdmin: true),
            ShowSelection = true,
        });
    }

    [HttpGet("basvuru/{appId:int}")]
    public IActionResult Detail(int appId)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        if (!app.SubmittedToAdmin && app.Status != DocumentStatus.TAMAMLANDI)
        {
            this.Flash("warning", "Bu başvuru henüz öğrenci tarafından doğrulanıp hocaya gönderilmemiş.");
            return RedirectToAction(nameof(Applications));
        }
        return View(new ApplicationDetailVm
        {
            Application = app,
            History = Services.Applications.History(app.Id),
            CanModify = true,
            Record = Services.Dataset.FindForStudent(app.Field("tc_kimlik_no"), app.Field("ogrenci_no")),
        });
    }

    [HttpGet("basvuru/{appId:int}/duzenle")]
    public IActionResult Edit(int appId)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        return View("ApplicationForm", new ApplicationFormVm
        {
            Data = app.FormData, Days = app.StajGunleri, Url = app.GoogleFormUrl, Application = app, AdminMode = true
        });
    }

    [HttpPost("basvuru/{appId:int}/duzenle")]
    public IActionResult Edit(int appId, IFormCollection form)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        var parsed = Services.ApplicationService.ParseForm(form);
        var result = Services.ApplicationService.Update(Me, app, parsed);
        if (result.Ok)
        {
            this.Flash("success", result.Message);
            return RedirectToAction(nameof(Detail), new { appId });
        }
        foreach (var e in result.Errors) this.Flash("error", e);
        return View("ApplicationForm", new ApplicationFormVm
        {
            Data = parsed.Data, Days = parsed.Days, Url = parsed.Url, UrlError = parsed.UrlError,
            Application = app, AdminMode = true
        });
    }

    [HttpPost("basvuru/{appId:int}/statu")]
    public async Task<IActionResult> ChangeStatus(int appId, string status, string quickStatus, string note)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        var effectiveStatus = !string.IsNullOrWhiteSpace(quickStatus) ? quickStatus : status;
        if (!DocumentStatusExtensions.TryParseStatus(effectiveStatus, out var target)) return BadRequest();
        var result = await Services.ApplicationService.AdminSetStatusAsync(Me, app, target, note?.Trim());
        this.Flash(result.Ok ? "success" : "error", result.Message);
        if (result.Ok && target == DocumentStatus.HATALI_EKSIK)
            return RedirectToAction(nameof(Applications));
        return RedirectToAction(nameof(Detail), new { appId });
    }

    [HttpPost("basvuru/{appId:int}/google-form-gonder")]
    public async Task<IActionResult> SubmitGoogleForm(int appId)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        var res = await Services.ApplicationService.SubmitGoogleFormAsync(app, Me);
        this.Flash(res.Success ? "success" : "warning", res.Message);
        return RedirectToAction(nameof(Detail), new { appId });
    }

    [HttpPost("basvuru/{appId:int}/yukle")]
    public async Task<IActionResult> Upload(int appId, IFormFile document)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        var result = Services.ApplicationService.Upload(Me, app, await UploadedFile.FromFormFileAsync(document));
        this.Flash(result.Ok ? "success" : "upload_error", result.Message);
        return RedirectToAction(nameof(Detail), new { appId });
    }

    [HttpPost("basvuru/{appId:int}/yeniden-analiz")]
    public IActionResult Reanalyze(int appId)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        if (app.CurrentDocument == null)
        {
            this.Flash("error", "Analiz edilecek belge yok.");
        }
        else
        {
            Services.ApplicationService.Analyze(app, Me, "Yönetici yeniden analiz başlattı");
            this.Flash("success", "Belge yeniden analiz edildi.");
        }
        return RedirectToAction(nameof(Detail), new { appId });
    }

    [HttpPost("basvuru/{appId:int}/sil")]
    public IActionResult Delete(int appId)
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        var wasCompleted = app.Status == DocumentStatus.TAMAMLANDI;
        var result = Services.ApplicationService.Delete(Me, app);
        this.Flash(result.Ok ? "success" : "error", result.Message);
        return RedirectToAction(wasCompleted ? nameof(Completed) : nameof(Applications));
    }

    [HttpGet("basvuru/{appId:int}/belge/{docId:int}")]
    public IActionResult Download(int appId, int docId)
    {
        var app = Services.Applications.Get(appId);
        var doc = app?.Documents.FirstOrDefault(d => d.Id == docId);
        if (doc == null) return NotFound();
        var path = Services.ApplicationService.FilePath(app, doc);
        if (!System.IO.File.Exists(path)) return NotFound();
        return PhysicalFile(path, MimeTypes.For(doc.Extension), doc.OriginalName);
    }

    // ---------------------------------------------------------------- Ek-17 Üretimi (Bölüm 4.7)
    [HttpPost("tamamlandi/ek17")]
    public IActionResult GenerateEk17Batch(int[] appIds, string format = "xlsx")
    {
        var completed = Services.Applications.Search(DocumentStatus.TAMAMLANDI.ToString(), onlySubmittedToAdmin: true);
        var selected = appIds != null && appIds.Length > 0
            ? completed.Where(a => appIds.Contains(a.Id)).ToList()
            : completed;

        if (selected.Count == 0)
        {
            this.Flash("warning", "Ek-17 oluşturmak için 'Tamamlandı' statüsünde en az bir başvuru bulunmalıdır.");
            return RedirectToAction(nameof(Completed));
        }

        return ProduceEk17File(selected, format);
    }

    [HttpGet("basvuru/{appId:int}/ek17")]
    public IActionResult GenerateEk17Single(int appId, string format = "xlsx")
    {
        var app = Services.Applications.Get(appId);
        if (app == null) return NotFound();
        if (app.Status != DocumentStatus.TAMAMLANDI)
        {
            this.Flash("warning", "Ek-17 belgesi yalnızca 'Tamamlandı' statüsündeki başvurulardan üretilebilir.");
            return RedirectToAction(nameof(Detail), new { appId });
        }
        return ProduceEk17File(new List<Application> { app }, format);
    }

    private IActionResult ProduceEk17File(IReadOnlyList<Application> apps, string format)
    {
        var dsMap = apps.ToDictionary(
            a => a.Id,
            a => Services.Dataset.FindForStudent(a.Field("tc_kimlik_no"), a.Field("ogrenci_no")));
        var settings = HttpContext.RequestServices.GetRequiredService<AppSettings>();
        var file = Ek17GeneratorFactory.ForFormat(format).Generate(apps, dsMap, Me.FullName, settings.Ek17TemplatePath);
        return File(file.Bytes, file.ContentType, file.FileName);
    }

    // ---------------------------------------------------------------- Raporlar & Gelişmiş Filtreleme
    [HttpGet("raporlar")]
    public IActionResult Reports(string q, string yil, string yariyil, string tur, string rapor)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var all = Services.Applications.Search(onlySubmittedToAdmin: true);
        var filtered = Services.Applications.Search(null, q, onlySubmittedToAdmin: true,
            academicYear: yil, semester: yariyil, docKind: tur, reportFilter: rapor);

        var docKinds = new Dictionary<string, int>
        {
            ["Word (.doc/.docx)"] = all.Count(a => a.CurrentDocument?.Extension is ".docx" or ".doc"),
            ["PDF"] = all.Count(a => a.CurrentDocument?.Extension == ".pdf"),
            ["Görüntü (OCR)"] = all.Count(a => a.CurrentDocument?.Extension is ".jpg" or ".jpeg" or ".png"),
        };

        var ruleFails = new Dictionary<string, int>();
        foreach (var app in all)
        {
            var checks = app.CurrentDocument?.Report?.RuleChecks;
            if (checks == null) continue;
            foreach (var r in checks.Where(x => x.Status == "fail"))
                ruleFails[r.Title] = ruleFails.TryGetValue(r.Title, out var c) ? c + 1 : 1;
        }

        var companies = all
            .Select(a => a.Field("firma_adi"))
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .GroupBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Company: g.First(), Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(8)
            .ToList();

        return View(new AdminReportsVm
        {
            TotalSubmitted = all.Count,
            CompletedCount = all.Count(a => a.Status == DocumentStatus.TAMAMLANDI),
            ApprovedWaitingCount = all.Count(a => a.Status == DocumentStatus.ONAYLANDI),
            OcrCount = all.Count(a => a.CurrentDocument?.Report?.OcrUsed == true),
            GoogleFormCount = all.Count(a => a.GoogleFormSubmitted),
            StatusCounts = Services.Applications.StatusCounts(onlySubmittedToAdmin: true),
            DocKindCounts = docKinds,
            RuleFailCounts = ruleFails,
            TopCompanies = companies,
            AvailableYears = AvailableYears(all),
            Applications = filtered,
            AcademicYear = yil ?? "",
            Semester = yariyil ?? "",
            DocKind = tur ?? "",
            ReportFilter = rapor ?? "",
            Query = q ?? "",
        });
    }

    [HttpGet("raporlar/disa-aktar")]
    public IActionResult ExportReportsCsv(string q, string yil, string yariyil, string tur, string rapor)
    {
        q = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var rows = Services.Applications.Search(null, q, onlySubmittedToAdmin: true,
            academicYear: yil, semester: yariyil, docKind: tur, reportFilter: rapor);

        var sb = new StringBuilder();
        sb.AppendLine("Başvuru No;Öğrenci Adı;Öğrenci No;Bölüm;Öğretim Yılı;Yarıyıl;Firma;Başlangıç;Bitiş;Gün;Belge Türü;OCR;Statü;Gönderim Tarihi;Google Form");
        foreach (var a in rows)
        {
            var doc = a.CurrentDocument;
            var cols = new[]
            {
                a.Id.ToString(),
                a.StudentName ?? "",
                a.StudentNo ?? "",
                a.Field("bolum"),
                a.Field("ogretim_yili"),
                a.Field("yariyil"),
                a.Field("firma_adi"),
                TextUtils.FormatDateTr(a.Field("staj_baslangic")),
                TextUtils.FormatDateTr(a.Field("staj_bitis")),
                a.Field("staj_gun_sayisi"),
                doc?.KindLabel ?? "—",
                doc?.Report?.OcrUsed == true ? "Evet" : "Hayır",
                a.Status.Label(),
                a.SubmittedAt ?? "",
                a.GoogleFormSubmitted ? "Gönderildi" : "Hayır"
            };
            sb.AppendLine(string.Join(";", cols.Select(c => c.Replace(';', ',').Replace('\r', ' ').Replace('\n', ' '))));
        }

        var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv", $"staj_rapor_{DateTime.Now:yyyyMMdd_HHmm}.csv");
    }

    private static List<string> AvailableYears(IEnumerable<Application> apps) =>
        apps.Select(a => a.Field("ogretim_yili"))
            .Where(y => !string.IsNullOrWhiteSpace(y))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(y => y)
            .ToList();

    // ---------------------------------------------------------------- Veri seti
    [HttpGet("veri-seti")]
    public IActionResult Dataset(string q) => View(BuildDatasetVm(q, null));

    [HttpPost("veri-seti")]
    public async Task<IActionResult> Dataset(IFormFile dataset, string replace)
    {
        var (op, import) = Services.DatasetService.ImportFile(await UploadedFile.FromFormFileAsync(dataset),
            !string.IsNullOrEmpty(replace));
        this.Flash(op.Ok ? "success" : "upload_error", op.Message);
        return View(BuildDatasetVm(null, import));
    }

    private DatasetVm BuildDatasetVm(string q, ImportResult import)
    {
        q = (q ?? "").Trim();
        return new DatasetVm
        {
            Records = q.Length > 0 ? Services.Dataset.Search(q) : Services.Dataset.AllOrdered(),
            Query = q,
            Import = import,
        };
    }

    [HttpPost("veri-seti/temizle")]
    public IActionResult ClearDataset()
    {
        Services.Dataset.Clear();
        this.Flash("info", "Veri seti temizlendi.");
        return RedirectToAction(nameof(Dataset));
    }

    [HttpGet("veri-seti/sablon.csv")]
    public IActionResult DatasetTemplate()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(";", Ek16Schema.DatasetKeys.Select(k => Ek16Schema.DatasetLabels[k])));
        sb.AppendLine("Ayşe Yılmaz;10000000146;T.C.;220201001;15.03.2003;Yeni Mah., Atatürk Cad., No:12, D:4, İzmit/Kocaeli;" +
                      "Yazılım Mühendisliği;2025-2026;20;ayse.yilmaz@example.com;+90 532 111 22 33;Anne/Baba üzerinden");
        var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv", "veri_seti_sablonu.csv");
    }

    // Kullanıcılar & loglar
    [HttpGet("kullanicilar")]
    public IActionResult Users() =>
        View(new UsersVm { Users = Services.Users.ListWithStats(), Now = DateTime.Now });

    [HttpPost("kullanicilar/{userId:int}/kilit-ac")]
    public IActionResult UnlockUser(int userId)
    {
        var user = Services.Users.Get(userId);
        if (user == null) return NotFound();
        Services.Auth.Unlock(user);
        this.Flash("success", $"{user.FullName} kullanıcısının kilidi açıldı.");
        return RedirectToAction(nameof(Users));
    }

    [HttpGet("giris-kayitlari")]
    public IActionResult LoginLogs(string hatali)
    {
        var onlyFailed = hatali == "1";
        return View(new LoginLogsVm { Logs = Services.Attempts.Recent(300, onlyFailed), OnlyFailed = onlyFailed });
    }
}
