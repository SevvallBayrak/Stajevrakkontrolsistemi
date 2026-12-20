using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StajEvrak.Core;

/// <summary>
/// Bölüm 4.5 & 6.4 — Ek-16 onay, imza ve kaşe alanlarının tespit sonucu.
/// </summary>
public sealed class ApprovalDetection
{
    public bool StudentApprovalDetected { get; set; }
    public bool StudentApprovalFilled { get; set; }
    public bool AdvisorApprovalDetected { get; set; }
    public bool AdvisorApprovalFilled { get; set; }
    public bool EmployerSectionDetected { get; set; }
    public bool EmployerHasSignatureOrStamp { get; set; }
    public bool EmployerHasStamp { get; set; }
    public bool EmployerHasSignature { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class OcrLine
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    [JsonPropertyName("w")] public double W { get; set; }
    [JsonPropertyName("h")] public double H { get; set; }
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
}

public sealed class OcrApprovalHints
{
    [JsonPropertyName("studentApprovalDetected")] public bool StudentApprovalDetected { get; set; }
    [JsonPropertyName("studentApprovalFilled")] public bool StudentApprovalFilled { get; set; }
    [JsonPropertyName("advisorApprovalDetected")] public bool AdvisorApprovalDetected { get; set; }
    [JsonPropertyName("advisorApprovalFilled")] public bool AdvisorApprovalFilled { get; set; }
    [JsonPropertyName("employerSectionDetected")] public bool EmployerSectionDetected { get; set; }
    [JsonPropertyName("employerHasSignature")] public bool EmployerHasSignature { get; set; }
    [JsonPropertyName("employerHasStamp")] public bool EmployerHasStamp { get; set; }
    [JsonPropertyName("bottomColorInkRatio")] public double BottomColorInkRatio { get; set; }
}

public sealed class OcrPage
{
    [JsonPropertyName("page")] public int Page { get; set; }
    [JsonPropertyName("lines")] public List<OcrLine> Lines { get; set; } = new();
    [JsonPropertyName("approvalHints")] public OcrApprovalHints ApprovalHints { get; set; }
}

public sealed class OcrResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("engine")] public string Engine { get; set; } = "";
    [JsonPropertyName("pageCount")] public int PageCount { get; set; }
    [JsonPropertyName("fullText")] public string FullText { get; set; } = "";
    [JsonPropertyName("pages")] public List<OcrPage> Pages { get; set; } = new();
    [JsonPropertyName("error")] public string Error { get; set; }
}

/// <summary>Bölüm 4.5 — OCR/HTR sağlayıcı soyut sınıfı (Soyutlama + Çok Biçimlilik).</summary>
public abstract class OcrProviderBase
{
    public abstract string Name { get; }
    public abstract bool IsAvailable();
    public abstract OcrResult Analyze(byte[] content, string extension);
}

/// <summary>macOS Apple Vision (VNRecognizeTextRequest) tabanlı yerel Türkçe OCR / el yazısı (HTR) sağlayıcısı.</summary>
public sealed class AppleVisionOcrProvider : OcrProviderBase
{
    private readonly string _toolPath;

    public AppleVisionOcrProvider(string toolPath) => _toolPath = toolPath ?? "";

    public override string Name => "Apple Vision (macOS)";

    public override bool IsAvailable() =>
        OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(_toolPath) && File.Exists(_toolPath);

    public override OcrResult Analyze(byte[] content, string extension)
    {
        if (!IsAvailable())
            return new OcrResult { Ok = false, Engine = Name, Error = "macOS Vision OCR aracı bulunamadı." };

        var ext = string.IsNullOrWhiteSpace(extension) ? ".png" : extension;
        if (!ext.StartsWith('.')) ext = "." + ext;
        var tmpFile = Path.Combine(Path.GetTempPath(), $"staj_ocr_{Guid.NewGuid():N}{ext}");
        try
        {
            File.WriteAllBytes(tmpFile, content);
            var psi = new ProcessStartInfo
            {
                FileName = _toolPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(tmpFile);
            psi.ArgumentList.Add(ext);

            using var proc = Process.Start(psi);
            if (proc == null)
                return new OcrResult { Ok = false, Engine = Name, Error = "OCR süreci başlatılamadı." };

            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(45_000))
            {
                try { proc.Kill(true); } catch { }
                return new OcrResult { Ok = false, Engine = Name, Error = "OCR işlemi zaman aşımına uğradı." };
            }

            if (string.IsNullOrWhiteSpace(stdout))
                return new OcrResult { Ok = false, Engine = Name, Error = string.IsNullOrWhiteSpace(stderr) ? "OCR çıktısı boş." : stderr.Trim() };

            var parsed = JsonSerializer.Deserialize<OcrResult>(stdout);
            if (parsed == null)
                return new OcrResult { Ok = false, Engine = Name, Error = "OCR JSON yanıtı çözümlenemedi." };

            if (string.IsNullOrWhiteSpace(parsed.Engine)) parsed.Engine = Name;
            return parsed;
        }
        catch (Exception ex)
        {
            return new OcrResult { Ok = false, Engine = Name, Error = $"OCR hatası: {ex.Message}" };
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }
}

/// <summary>
/// Windows yerleşik OCR (Windows.Media.Ocr) sağlayıcısı. Tools/ocr_windows.ps1 betiğini
/// Windows PowerShell 5.1 ile çalıştırır; betik macOS aracıyla aynı JSON'u (satırlar + imza/kaşe ipuçları) üretir.
/// </summary>
public sealed class WindowsOcrProvider : OcrProviderBase
{
    private readonly string _scriptPath;

    public WindowsOcrProvider(string scriptPath) => _scriptPath = scriptPath ?? "";

    public override string Name => "Windows OCR";

    public override bool IsAvailable() =>
        OperatingSystem.IsWindows() && !string.IsNullOrEmpty(_scriptPath) && File.Exists(_scriptPath);

    public override OcrResult Analyze(byte[] content, string extension)
    {
        if (!IsAvailable())
            return new OcrResult { Ok = false, Engine = Name, Error = "Windows OCR betiği bulunamadı." };

        var ext = string.IsNullOrWhiteSpace(extension) ? ".png" : extension;
        if (!ext.StartsWith('.')) ext = "." + ext;
        var tmpFile = Path.Combine(Path.GetTempPath(), $"staj_ocr_{Guid.NewGuid():N}{ext}");
        try
        {
            File.WriteAllBytes(tmpFile, content);
            var psi = new ProcessStartInfo
            {
                // WinRT erişimi için Windows PowerShell 5.1 (pwsh değil)
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (!File.Exists(psi.FileName)) psi.FileName = "powershell.exe";
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", _scriptPath, tmpFile, ext })
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc == null)
                return new OcrResult { Ok = false, Engine = Name, Error = "PowerShell başlatılamadı." };

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(true); } catch { }
                return new OcrResult { Ok = false, Engine = Name, Error = "OCR işlemi zaman aşımına uğradı." };
            }
            var stdout = stdoutTask.GetAwaiter().GetResult().Trim().TrimStart('\uFEFF');
            var stderr = stderrTask.GetAwaiter().GetResult();

            if (string.IsNullOrWhiteSpace(stdout))
                return new OcrResult { Ok = false, Engine = Name, Error = string.IsNullOrWhiteSpace(stderr) ? "OCR çıktısı boş." : stderr.Trim() };

            var parsed = JsonSerializer.Deserialize<OcrResult>(stdout);
            if (parsed == null)
                return new OcrResult { Ok = false, Engine = Name, Error = "OCR JSON yanıtı çözümlenemedi." };
            if (string.IsNullOrWhiteSpace(parsed.Engine)) parsed.Engine = Name;
            return parsed;
        }
        catch (Exception ex)
        {
            return new OcrResult { Ok = false, Engine = Name, Error = $"OCR hatası: {ex.Message}" };
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }
}

/// <summary>Harici REST OCR API sağlayıcısı (appsettings.json → App:OcrApiUrl yapılandırıldığında aktif olur).</summary>
public sealed class ExternalOcrApiProvider : OcrProviderBase
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _apiUrl;
    private readonly string _apiKey;

    public ExternalOcrApiProvider(string apiUrl, string apiKey)
    {
        _apiUrl = (apiUrl ?? "").Trim();
        _apiKey = (apiKey ?? "").Trim();
    }

    public override string Name => "Harici OCR API";

    public override bool IsAvailable() => Uri.TryCreate(_apiUrl, UriKind.Absolute, out _);

    public override OcrResult Analyze(byte[] content, string extension)
    {
        if (!IsAvailable())
            return new OcrResult { Ok = false, Engine = Name, Error = "Harici OCR API URL tanımlı değil." };

        try
        {
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(content);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "file", "document" + (extension ?? ".png"));
            form.Add(new StringContent("tur"), "language");
            form.Add(new StringContent("true"), "isOverlayRequired");
            if (!string.IsNullOrEmpty(_apiKey)) form.Add(new StringContent(_apiKey), "apikey");

            using var req = new HttpRequestMessage(HttpMethod.Post, _apiUrl) { Content = form };
            if (!string.IsNullOrEmpty(_apiKey)) req.Headers.TryAddWithoutValidation("apikey", _apiKey);

            var resp = Http.Send(req);
            var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                return new OcrResult { Ok = false, Engine = Name, Error = $"API HTTP {(int)resp.StatusCode}" };

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("fullText", out var ft))
                return JsonSerializer.Deserialize<OcrResult>(body) ?? new OcrResult { Ok = false, Engine = Name };

            var text = "";
            if (root.TryGetProperty("ParsedResults", out var pr) && pr.GetArrayLength() > 0)
                text = pr[0].TryGetProperty("ParsedText", out var pt) ? pt.GetString() ?? "" : "";

            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select((l, idx) => new OcrLine { Text = l.Trim(), X = 0.05, Y = idx * 0.03, W = 0.9, H = 0.02, Confidence = 0.85 })
                .ToList();
            return new OcrResult
            {
                Ok = lines.Count > 0,
                Engine = Name,
                PageCount = 1,
                FullText = text,
                Pages = new List<OcrPage> { new() { Page = 1, Lines = lines } },
                Error = lines.Count == 0 ? "API metin döndürmedi." : null,
            };
        }
        catch (Exception ex)
        {
            return new OcrResult { Ok = false, Engine = Name, Error = ex.Message };
        }
    }
}

/// <summary>Tesseract CLI yedek sağlayıcısı (PATH üzerinde tesseract kuruluysa çalışır).</summary>
public sealed class TesseractOcrProvider : OcrProviderBase
{
    public override string Name => "Tesseract OCR";

    public override bool IsAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "tesseract",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            return p != null && p.WaitForExit(3000) && p.ExitCode == 0;
        }
        catch { return false; }
    }

    public override OcrResult Analyze(byte[] content, string extension)
    {
        var ext = string.IsNullOrWhiteSpace(extension) ? ".png" : extension;
        var tmpFile = Path.Combine(Path.GetTempPath(), $"staj_tess_{Guid.NewGuid():N}{ext}");
        try
        {
            File.WriteAllBytes(tmpFile, content);
            var psi = new ProcessStartInfo
            {
                FileName = "tesseract",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(tmpFile);
            psi.ArgumentList.Add("stdout");
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add("tur+eng");
            using var proc = Process.Start(psi);
            if (proc == null) return new OcrResult { Ok = false, Engine = Name, Error = "Tesseract başlatılamadı." };
            var text = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(30_000);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select((l, idx) => new OcrLine { Text = l.Trim(), X = 0.05, Y = idx * 0.03, W = 0.9, H = 0.02, Confidence = 0.80 })
                .ToList();
            return new OcrResult
            {
                Ok = lines.Count > 0,
                Engine = Name,
                PageCount = 1,
                FullText = text,
                Pages = new List<OcrPage> { new() { Page = 1, Lines = lines } },
                Error = lines.Count == 0 ? "Metin tanınamadı." : null,
            };
        }
        catch (Exception ex)
        {
            return new OcrResult { Ok = false, Engine = Name, Error = ex.Message };
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }
}

/// <summary>Kullanılabilir OCR sağlayıcılarını yönetir ve tanınan satırları Ek-16 segmentlerine dönüştürür.</summary>
public sealed class OcrService
{
    private const double RowTolerance = 0.015;
    private const double CellGap = 0.035;

    private readonly List<OcrProviderBase> _providers;

    public OcrService(AppSettings settings)
    {
        _providers = new List<OcrProviderBase>
        {
            new ExternalOcrApiProvider(settings?.OcrApiUrl, settings?.OcrApiKey),
            new AppleVisionOcrProvider(settings?.OcrToolPath),
            new WindowsOcrProvider(settings?.WindowsOcrScriptPath),
            new TesseractOcrProvider(),
        };
    }

    public OcrProviderBase ActiveProvider => _providers.FirstOrDefault(p => p.IsAvailable());
    public IReadOnlyList<OcrProviderBase> Providers => _providers;

    public OcrResult RunOcr(byte[] content, string extension)
    {
        var provider = ActiveProvider;
        if (provider == null)
            return new OcrResult { Ok = false, Engine = "Yok", Error = "Sistemde kullanılabilir OCR motoru bulunamadı." };
        return provider.Analyze(content, extension);
    }

    public ParsedDocument ParseWithOcr(byte[] content, string extension, string sourceName)
    {
        var ocr = RunOcr(content, extension);
        var result = new ParsedDocument
        {
            Source = sourceName,
            ImageCount = Math.Max(1, ocr.PageCount),
            OcrUsed = true,
            OcrEngine = ocr.Engine,
            OcrRawText = ocr.FullText ?? "",
        };

        if (!ocr.Ok || ocr.Pages.Count == 0 || ocr.Pages.All(p => p.Lines.Count == 0))
        {
            result.Readable = false;
            result.Note = $"OCR ({ocr.Engine}) belgeden metin çıkaramadı" +
                          (string.IsNullOrWhiteSpace(ocr.Error) ? "." : $": {ocr.Error}");
            return result;
        }

        string section = null;
        var approval = new ApprovalDetection();

        foreach (var page in ocr.Pages)
        {
            if (page.ApprovalHints != null)
            {
                approval.StudentApprovalDetected |= page.ApprovalHints.StudentApprovalDetected;
                approval.StudentApprovalFilled |= page.ApprovalHints.StudentApprovalFilled;
                approval.AdvisorApprovalDetected |= page.ApprovalHints.AdvisorApprovalDetected;
                approval.AdvisorApprovalFilled |= page.ApprovalHints.AdvisorApprovalFilled;
                approval.EmployerSectionDetected |= page.ApprovalHints.EmployerSectionDetected;
                approval.EmployerHasSignature |= page.ApprovalHints.EmployerHasSignature;
                approval.EmployerHasStamp |= page.ApprovalHints.EmployerHasStamp;
            }

            foreach (var cells in GroupRows(page.Lines))
            {
                if (cells.Count >= 2)
                {
                    result.Lines.Add(string.Join(" | ", cells));
                    var (segs, newSection) = DocumentParser.ParseRowCells(cells, section);
                    section = newSection;
                    result.Segments.AddRange(segs);
                }
                else if (cells.Count == 1)
                {
                    section = DocumentParser.ParseSingleLine(result, cells[0], section);
                }
            }
        }

        // Metin tabanlı onay boş/dolu kontrolünü de birleştir
        MergeTextApprovalSignals(result, approval);
        approval.EmployerHasSignatureOrStamp = approval.EmployerHasSignature || approval.EmployerHasStamp;
        approval.Summary = BuildApprovalSummary(approval);
        result.Approval = approval;

        if (result.Segments.Count == 0 && string.IsNullOrWhiteSpace(result.OcrRawText))
        {
            result.Readable = false;
            result.Note = $"OCR ({ocr.Engine}) metin okuyabildi ancak Ek-16 alanları ayrıştırılamadı.";
        }
        else
        {
            result.Readable = true;
            result.Note = $"Belge {ocr.Engine} ile otomatik okundu ({result.Lines.Count} satır).";
        }
        return result;
    }

    private static List<List<string>> GroupRows(List<OcrLine> lines)
    {
        var sorted = lines.Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .OrderBy(l => l.Y).ThenBy(l => l.X).ToList();

        var rows = new List<List<OcrLine>>();
        foreach (var line in sorted)
        {
            var current = rows.Count > 0 ? rows[^1] : null;
            if (current != null && Math.Abs(current[0].Y - line.Y) <= RowTolerance)
                current.Add(line);
            else
                rows.Add(new List<OcrLine> { line });
        }

        var result = new List<List<string>>();
        foreach (var row in rows)
        {
            var ordered = row.OrderBy(l => l.X).ToList();
            var cells = new List<string>();
            double prevRight = -1;
            foreach (var item in ordered)
            {
                if (cells.Count == 0 || item.X - prevRight > CellGap)
                    cells.Add(item.Text.Trim());
                else
                    cells[^1] = (cells[^1] + " " + item.Text).Trim();
                prevRight = item.X + item.W;
            }
            result.Add(cells);
        }
        return result;
    }

    public static void MergeTextApprovalSignals(ParsedDocument doc, ApprovalDetection approval)
    {
        static bool IsHeaderOrEmpty(string val) =>
            string.IsNullOrEmpty(val) || val.Contains("bos") ||
            val.Contains("danisman") || val.Contains("komisyon") ||
            val.Contains("isveren") || val.Contains("kase") ||
            val.Contains("imza") || val.Contains("ogrenci onay");

        foreach (var seg in doc.Segments)
        {
            var lbl = TextUtils.Fold(seg.Label);
            var val = TextUtils.Fold(seg.Value);
            if (lbl.Contains("ogrenci onay") || lbl.Contains("ogrenci imza"))
            {
                approval.StudentApprovalDetected = true;
                if (!IsHeaderOrEmpty(val)) approval.StudentApprovalFilled = true;
            }
            else if (lbl.Contains("staj danismani") || lbl.Contains("danisman onay") || lbl.Contains("komisyon onay"))
            {
                approval.AdvisorApprovalDetected = true;
                if (!IsHeaderOrEmpty(val)) approval.AdvisorApprovalFilled = true;
            }
            else if (lbl.Contains("kase") || lbl.Contains("isveren onay") || lbl.Contains("firma onay"))
            {
                approval.EmployerSectionDetected = true;
                if (!IsHeaderOrEmpty(val)) approval.EmployerHasSignatureOrStamp = true;
            }
        }
    }

    public static string BuildApprovalSummary(ApprovalDetection a)
    {
        var parts = new List<string>
        {
            a.StudentApprovalFilled ? "Öğrenci onayı DOLU (boş olmalı)" : "Öğrenci onayı boş (uygun)",
            a.AdvisorApprovalFilled ? "Danışman onayı DOLU (boş olmalı)" : "Danışman onayı boş (uygun)",
            a.EmployerHasSignatureOrStamp ? "İşveren kaşe/imza tespit edildi" : "İşveren kaşe/imza tespit edilemedi"
        };
        return string.Join(" · ", parts);
    }
}
