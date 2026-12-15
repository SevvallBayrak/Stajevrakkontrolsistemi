using Microsoft.AspNetCore.Mvc;
using StajEvrak.Core;
using StajEvrak.Web;

namespace StajEvrak.Controllers;

/// <summary>Bölüm 4.5 — Görüntü işleme ve OCR/HTR analiz API'si.</summary>
[Route("api/ocr")]
public class OcrApiController : AppController
{
    [HttpGet("status")]
    public IActionResult Status()
    {
        var active = Services.Ocr.ActiveProvider;
        return Json(new
        {
            available = active != null,
            engine = active?.Name ?? "Yok",
            providers = Services.Ocr.Providers.Select(p => new { name = p.Name, available = p.IsAvailable() })
        });
    }

    [HttpPost("analyze")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Analyze(IFormFile file, int? applicationId)
    {
        var user = CurrentAccount;
        if (user == null)
            return Unauthorized(new { ok = false, message = "Oturum gerekli." });

        var uploaded = await UploadedFile.FromFormFileAsync(file);
        var pipeline = UploadValidationPipeline.ForDocuments(AppSettings.AllowedDocumentExtensions, 10L * 1024 * 1024);
        var check = pipeline.Run(uploaded);
        if (!check.Ok)
            return BadRequest(new { ok = false, message = check.Errors[0], errors = check.Errors });

        Application app = null;
        if (applicationId.HasValue)
        {
            app = Services.Applications.Get(applicationId.Value);
            if (app == null)
                return NotFound(new { ok = false, message = "Başvuru bulunamadı." });
            if (!user.CanView(app))
                return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, message = "Bu başvuruya erişim yetkiniz yok." });
        }

        var parser = ParserFactory.ForExtension(uploaded.Extension, Services.Ocr);
        var parsed = parser.Parse(uploaded.Content);
        var extractor = new Ek16FieldExtractor();
        var extracted = parsed.Readable ? extractor.Extract(parsed) : new Dictionary<string, string>();

        var formData = app?.FormData ?? extracted;
        var days = app?.StajGunleri ?? new List<string> { "0", "1", "2", "3", "4" };
        var dataset = app != null
            ? Services.Dataset.FindForStudent(app.Field("tc_kimlik_no"), app.Field("ogrenci_no"))
            : null;
        var report = new DocumentComparator().Compare(formData, parsed, extracted, dataset, days);

        var missingFields = report.Items
            .Where(i => i.Status == ItemStatus.Missing || i.Status == ItemStatus.Mismatch || i.Status == ItemStatus.NotEntered)
            .Select(i => new { i.Key, i.Label, i.Status, i.StatusLabel, i.Entered, i.DocumentValue })
            .ToList();

        return Json(new
        {
            ok = true,
            source = parsed.Source,
            readable = parsed.Readable,
            ocrUsed = parsed.OcrUsed,
            ocrEngine = parsed.OcrEngine,
            rawText = parsed.OcrRawText,
            extractedFields = extracted,
            missingOrMismatchedFields = missingFields,
            approval = parsed.Approval,
            ruleChecks = report.RuleChecks,
            ready = report.Ready,
            messages = report.Messages,
        });
    }
}
