using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using A = DocumentFormat.OpenXml.Drawing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace StajEvrak.Core;

/*
 * Belge okuma katmanı.
 * DocumentParser soyut sınıfı her dosya türü için ortak arayüzü tanımlar.
 * DocxParser, PdfParser, ImageParser, LegacyDocParser bu arayüzü kendi yöntemleriyle
 * uygular; ParserFactory uzantıya göre doğru nesneyi döndürür (çok biçimlilik).
 * Okunan ham içerik Ek16FieldExtractor ile Ek-16 alanlarına eşlenir.
 */

/// <summary>Belgede bulunan 'etiket → değer' çifti.</summary>
public sealed class Segment
{
    public Segment(string label, string value, string section)
    {
        Label = label;
        Value = value;
        Section = section;
    }

    public string Label { get; }
    public string Value { get; set; }
    public string Section { get; }
}

public sealed class ParsedDocument
{
    public string Source { get; set; }
    public List<Segment> Segments { get; } = new();
    public List<string> Lines { get; } = new();
    public bool Readable { get; set; } = true;
    public string Note { get; set; } = "";
    public int ImageCount { get; set; }
    public bool OcrUsed { get; set; }
    public string OcrEngine { get; set; }
    public string OcrRawText { get; set; }
    public ApprovalDetection Approval { get; set; }
}

public abstract class DocumentParser
{
    public const string SectionStudent = "student";
    public const string SectionCompany = "company";

    private static readonly Regex Separator = new(@"\s*[:：]\s*");
    private static readonly Regex Placeholder = new(@"^[\s._\-…/]*$");
    private static readonly Regex Dots = new(@"[.…_]{3,}");

    public abstract string SourceName { get; }
    public abstract ParsedDocument Parse(byte[] content);

    public static (List<Segment> Segments, string Section) ParseRowCells(IList<string> cells, string section) =>
        SegmentsFromRow(cells, section);

    public static string ParseSingleLine(ParsedDocument result, string line, string section) =>
        HandleTextLine(result, line, section);

    // --- Ortak yardımcılar (alt sınıflar tarafından kalıtımla kullanılır)
    protected static string CleanValue(string value)
    {
        value = (value ?? "").Replace('\u00A0', ' ').Trim();
        value = Dots.Replace(value, " ").Trim(' ', ':');
        return Placeholder.IsMatch(value) ? "" : TextUtils.CollapseSpaces(value);
    }

    protected static string DetectSection(string text, string current)
    {
        var t = TextUtils.Fold(text);
        if (t.Length > 80) return current;
        if (new[] { "isyeri", "isveren", "firma bilgi", "kurum bilgi", "isletme" }.Any(k => t.Contains(k)))
            return SectionCompany;
        if (t.Contains("ogrenci") && (t.Contains("bilgi") || t.Length < 30))
            return SectionStudent;
        return current;
    }

    protected static List<Segment> SegmentsFromLine(string line, string section, bool allowSpacePrefix = false)
    {
        line = (line ?? "").Trim();
        var result = new List<Segment>();
        if (line.Length == 0) return result;
        var parts = Separator.Split(line, 2);
        if (parts.Length == 2 && parts[0].Length > 1 && parts[0].Length <= 60)
        {
            result.Add(new Segment(parts[0].Trim(), CleanValue(parts[1]), section));
            return result;
        }

        if (!allowSpacePrefix) return result;

        // OCR çıktısında ':' işareti okunamazsa bilinen en uzun Ek-16 etiket önekiyle eşleştir
        var foldedLine = TextUtils.Fold(line);
        var allAliases = Ek16Schema.Fields
            .SelectMany(f => new[] { f.Label }.Concat(f.Aliases).Concat(f.SectionAliases))
            .Select(a => new { Raw = a, Folded = TextUtils.Fold(a) })
            .Where(a => a.Folded.Length >= 4)
            .OrderByDescending(a => a.Folded.Length);

        foreach (var alias in allAliases)
        {
            if (foldedLine == alias.Folded) return result;
            if (foldedLine.StartsWith(alias.Folded + " ", StringComparison.Ordinal))
            {
                var rawVal = ExtractAfterPrefix(line, alias.Raw.Length);
                if (rawVal.Length > 0)
                {
                    result.Add(new Segment(alias.Raw, CleanValue(rawVal), section));
                    return result;
                }
            }
        }
        return result;
    }

    private static string ExtractAfterPrefix(string line, int minChars)
    {
        if (line.Length <= minChars) return "";
        var rest = line[Math.Min(line.Length, minChars)..].TrimStart(' ', ':', '-', '–', '|');
        return rest;
    }

    /// <summary>Tablo satırı: [etiket, değer, etiket, değer, ...] veya 'etiket: değer' hücreleri.</summary>
    protected static (List<Segment> Segments, string Section) SegmentsFromRow(IList<string> cells, string section)
    {
        var uniq = new List<string>();
        foreach (var raw in cells)
        {
            var c = (raw ?? "").Trim();
            if (uniq.Count == 0 || uniq[^1] != c) uniq.Add(c);
        }
        var segs = new List<Segment>();
        var nonEmpty = uniq.Where(c => c.Length > 0).ToList();
        if (nonEmpty.Count == 1 && uniq.Count <= 2)
        {
            var newSection = DetectSection(nonEmpty[0], section);
            if (newSection != section) return (segs, newSection);
            return (SegmentsFromLine(nonEmpty[0], section, allowSpacePrefix: true), section);
        }
        var i = 0;
        while (i < uniq.Count)
        {
            var cell = uniq[i];
            if (cell.Length == 0) { i++; continue; }
            var inline = SegmentsFromLine(cell, section, allowSpacePrefix: false);
            if (inline.Count > 0 && inline[0].Value.Length > 0)
            {
                segs.AddRange(inline);
                i++;
                continue;
            }
            var label = cell.TrimEnd(' ', ':');
            var value = i + 1 < uniq.Count ? uniq[i + 1] : "";
            segs.Add(new Segment(label, CleanValue(value), section));
            i += 2;
        }
        return (segs, section);
    }

    /// <summary>Tek satırlık metni işler: bölüm başlığı mı, 'etiket: değer' mi?</summary>
    protected static string HandleTextLine(ParsedDocument result, string line, string section)
    {
        result.Lines.Add(line);
        if (!line.Contains(':')) section = DetectSection(line, section);
        result.Segments.AddRange(SegmentsFromLine(line, section, allowSpacePrefix: true));
        return section;
    }
}

// ---------------------------------------------------------------------------
public sealed class DocxParser : DocumentParser
{
    public override string SourceName => "Word (.docx)";

    public override ParsedDocument Parse(byte[] content)
    {
        var result = new ParsedDocument { Source = SourceName };
        var approval = new ApprovalDetection();
        using var stream = new MemoryStream(content);
        using var doc = WordprocessingDocument.Open(stream, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        string section = null;

        if (body != null)
        {
            foreach (var block in body.Elements())
            {
                if (block is W.Paragraph p)
                {
                    section = HandleTextLine(result, p.InnerText, section);
                    InspectParagraphApproval(p, approval);
                }
                else if (block is W.Table table)
                {
                    foreach (var row in table.Elements<W.TableRow>())
                    {
                        var cellElems = row.Elements<W.TableCell>().ToList();
                        var cells = cellElems
                            .Select(c => string.Join(" ", c.Elements<W.Paragraph>().Select(x => x.InnerText)))
                            .ToList();
                        result.Lines.Add(string.Join(" | ", cells));
                        var (segs, newSection) = SegmentsFromRow(cells, section);
                        section = newSection;
                        result.Segments.AddRange(segs);
                        InspectTableRowApproval(cellElems, cells, approval);
                    }
                }
            }
        }

        result.ImageCount = doc.MainDocumentPart?.ImageParts.Count() ?? 0;
        OcrService.MergeTextApprovalSignals(result, approval);
        if (result.ImageCount > 0 && approval.EmployerSectionDetected && !approval.EmployerHasSignatureOrStamp)
        {
            approval.EmployerHasStamp = true;
            approval.EmployerHasSignatureOrStamp = true;
        }
        approval.Summary = OcrService.BuildApprovalSummary(approval);
        result.Approval = approval;

        if (result.Segments.Count == 0)
        {
            result.Readable = false;
            result.Note = "Word belgesinde okunabilir alan bulunamadı.";
        }
        return result;
    }

    private static bool HasEmbeddedDrawing(W.TableCell cell) =>
        cell.Descendants<W.Drawing>().Any() ||
        cell.Descendants<W.Picture>().Any() ||
        cell.Descendants<A.Blip>().Any();

    private static void InspectParagraphApproval(W.Paragraph p, ApprovalDetection approval)
    {
        var t = TextUtils.Fold(p.InnerText);
        if (t.Contains("isveren") || t.Contains("kase") || t.Contains("onaylayan yetkili"))
            approval.EmployerSectionDetected = true;
    }

    private static void InspectTableRowApproval(List<W.TableCell> cellElems, List<string> cells, ApprovalDetection approval)
    {
        for (var i = 0; i < cellElems.Count; i++)
        {
            var lbl = TextUtils.Fold(cells[i]);
            var nextText = i + 1 < cells.Count ? CleanValue(cells[i + 1]) : "";
            var nextHasImg = i + 1 < cellElems.Count && HasEmbeddedDrawing(cellElems[i + 1]);
            var selfHasImg = HasEmbeddedDrawing(cellElems[i]);

            if (lbl.Contains("ogrenci onay") || lbl.Contains("ogrenci imza"))
            {
                approval.StudentApprovalDetected = true;
                if ((nextText.Length > 0 && !TextUtils.Fold(nextText).Contains("bos")) || nextHasImg || selfHasImg)
                    approval.StudentApprovalFilled = true;
            }
            else if (lbl.Contains("staj danismani") || lbl.Contains("danisman onay") || lbl.Contains("komisyon onay"))
            {
                approval.AdvisorApprovalDetected = true;
                if ((nextText.Length > 0 && !TextUtils.Fold(nextText).Contains("bos")) || nextHasImg || selfHasImg)
                    approval.AdvisorApprovalFilled = true;
            }
            else if (lbl.Contains("isveren") || lbl.Contains("kase") || lbl.Contains("imza") || lbl.Contains("firma onay"))
            {
                approval.EmployerSectionDetected = true;
                if (nextHasImg || selfHasImg)
                {
                    approval.EmployerHasStamp = true;
                    approval.EmployerHasSignature = true;
                    approval.EmployerHasSignatureOrStamp = true;
                }
                else if (nextText.Length > 0 && !TextUtils.Fold(nextText).Contains("bos"))
                {
                    approval.EmployerHasSignature = true;
                    approval.EmployerHasSignatureOrStamp = true;
                }
            }
        }
    }
}

/// <summary>
/// PDF metin katmanını okur; metin katmanı yoksa (taranmış PDF) OCR servisine devreder.
/// </summary>
public sealed class PdfParser : DocumentParser
{
    private const double LineTolerance = 3.0;
    private const double CellGap = 10.0;
    private readonly OcrService _ocr;

    public PdfParser(OcrService ocr = null) => _ocr = ocr;

    public override string SourceName => "PDF";

    private sealed class Cell
    {
        public double X;
        public double Bottom;
        public string Text;
    }

    public override ParsedDocument Parse(byte[] content)
    {
        var result = new ParsedDocument { Source = SourceName };
        var approval = new ApprovalDetection();
        string section = null;

        using (var pdf = PdfDocument.Open(content))
        {
            foreach (var page in pdf.GetPages())
            {
                double? lastValueX = null;
                Segment lastSegment = null;
                var images = page.GetImages().ToList();
                var lines = BuildLines(page);

                foreach (var cells in lines)
                {
                    if (cells.Count >= 2)
                    {
                        var texts = cells.Select(c => c.Text).ToList();
                        result.Lines.Add(string.Join(" | ", texts));
                        var (segs, newSection) = SegmentsFromRow(texts, section);
                        section = newSection;
                        result.Segments.AddRange(segs);
                        lastValueX = cells[1].X;
                        lastSegment = segs.LastOrDefault();
                        CheckApprovalLine(cells, images, lines, approval);
                        continue;
                    }

                    var single = cells[0];
                    if (lastValueX.HasValue && lastSegment != null && single.X >= lastValueX.Value - 3)
                    {
                        lastSegment.Value = TextUtils.CollapseSpaces(lastSegment.Value + " " + CleanValue(single.Text));
                        result.Lines.Add(single.Text);
                        continue;
                    }
                    lastValueX = null;
                    lastSegment = null;
                    section = HandleTextLine(result, single.Text, section);
                    CheckApprovalLine(cells, images, lines, approval);
                }
                result.ImageCount += images.Count;
            }
        }

        if (result.Lines.All(string.IsNullOrWhiteSpace))
        {
            if (_ocr != null && _ocr.ActiveProvider != null)
                return _ocr.ParseWithOcr(content, ".pdf", "PDF (OCR)");

            result.Readable = false;
            result.Note = "PDF içinde metin katmanı yok (taranmış belge) ve OCR motoru kullanılamıyor; belge manuel incelemeye alındı.";
            return result;
        }

        OcrService.MergeTextApprovalSignals(result, approval);
        if (result.ImageCount > 0 && approval.EmployerSectionDetected && !approval.EmployerHasSignatureOrStamp)
        {
            approval.EmployerHasStamp = true;
            approval.EmployerHasSignatureOrStamp = true;
        }
        approval.Summary = OcrService.BuildApprovalSummary(approval);
        result.Approval = approval;
        return result;
    }

    private static bool IsApprovalHeader(string folded) =>
        folded.Contains("ogrenci onay") || folded.Contains("ogrenci imza") ||
        folded.Contains("staj danismani") || folded.Contains("danisman onay") ||
        folded.Contains("komisyon onay") || folded.Contains("isveren") ||
        folded.Contains("kase") || folded.Contains("firma onay") ||
        folded.Contains("onaylayan yetkili");

    private static string ExtractApprovalValue(List<Cell> cells, int idx)
    {
        var text = cells[idx].Text ?? "";
        var colonIdx = text.IndexOfAny(new[] { ':', '：' });
        if (colonIdx >= 0)
            return CleanValue(text[(colonIdx + 1)..]);

        if (idx + 1 < cells.Count)
        {
            var nextText = cells[idx + 1].Text ?? "";
            if (!IsApprovalHeader(TextUtils.Fold(nextText)))
                return CleanValue(nextText);
        }
        return "";
    }

    private static void CheckApprovalLine(List<Cell> cells, List<IPdfImage> images, List<List<Cell>> allLines, ApprovalDetection approval)
    {
        var approvalTargets = allLines
            .SelectMany(row => row.Select((c, idx) => new
            {
                Cell = c,
                Folded = TextUtils.Fold(c.Text),
                NextX = idx + 1 < row.Count ? row[idx + 1].X : double.MaxValue
            }))
            .Where(x => IsApprovalHeader(x.Folded))
            .ToList();

        for (var i = 0; i < cells.Count; i++)
        {
            var folded = TextUtils.Fold(cells[i].Text);
            if (!IsApprovalHeader(folded)) continue;

            var y = cells[i].Bottom;
            var x = cells[i].X;

            // Her görseli sayfadaki en yakın onay alanına ata (üst satıra taşmayı önler)
            var hasNearbyImage = images.Any(img =>
            {
                var imgMidY = (img.Bounds.Bottom + img.Bounds.Top) / 2.0;
                var candidates = approvalTargets
                    .Where(t => img.Bounds.Bottom <= t.Cell.Bottom + 25 && img.Bounds.Top >= t.Cell.Bottom - 95 &&
                                img.Bounds.Right >= t.Cell.X - 20 && img.Bounds.Left < t.NextX - 10)
                    .OrderBy(t =>
                    {
                        var crosses = img.Bounds.Bottom <= t.Cell.Bottom + 5 && img.Bounds.Top >= t.Cell.Bottom - 5 ? 0.0 : 100.0;
                        return crosses + Math.Abs(imgMidY - t.Cell.Bottom);
                    })
                    .FirstOrDefault();
                return candidates != null && candidates.Cell == cells[i];
            });

            var val = ExtractApprovalValue(cells, i);
            var valFolded = TextUtils.Fold(val);
            var filled = valFolded.Length > 0 && !valFolded.Contains("bos");

            if (folded.Contains("ogrenci onay") || folded.Contains("ogrenci imza"))
            {
                approval.StudentApprovalDetected = true;
                if (filled || hasNearbyImage) approval.StudentApprovalFilled = true;
            }
            else if (folded.Contains("staj danismani") || folded.Contains("danisman onay") || folded.Contains("komisyon onay"))
            {
                approval.AdvisorApprovalDetected = true;
                if (filled || hasNearbyImage) approval.AdvisorApprovalFilled = true;
            }
            else if (folded.Contains("isveren") || folded.Contains("kase") || folded.Contains("onaylayan yetkili") || folded.Contains("firma onay"))
            {
                approval.EmployerSectionDetected = true;
                if (hasNearbyImage || filled)
                {
                    approval.EmployerHasStamp = hasNearbyImage;
                    approval.EmployerHasSignature = true;
                    approval.EmployerHasSignatureOrStamp = true;
                }
            }
        }
    }

    private static readonly Regex LigatureTiRe = new(@"(?<=\p{L})\+(?=\p{L})", RegexOptions.Compiled);

    private static string NormalizePdfWord(string text) =>
        string.IsNullOrEmpty(text) ? "" : LigatureTiRe.Replace(text, "ti");

    private static List<List<Cell>> BuildLines(Page page)
    {
        var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left).ToList();

        var lines = new List<List<Word>>();
        foreach (var w in words)
        {
            var current = lines.Count > 0 ? lines[^1] : null;
            if (current != null && Math.Abs(current[0].BoundingBox.Bottom - w.BoundingBox.Bottom) <= LineTolerance)
                current.Add(w);
            else
                lines.Add(new List<Word> { w });
        }

        var result = new List<List<Cell>>();
        foreach (var line in lines)
        {
            var sorted = line.OrderBy(w => w.BoundingBox.Left).ToList();
            var cells = new List<Cell>();
            Cell cell = null;
            double prevRight = 0;
            foreach (var w in sorted)
            {
                var wText = NormalizePdfWord(w.Text);
                if (cell == null || w.BoundingBox.Left - prevRight > CellGap)
                {
                    cell = new Cell { X = w.BoundingBox.Left, Bottom = w.BoundingBox.Bottom, Text = wText };
                    cells.Add(cell);
                }
                else
                {
                    cell.Text += " " + wText;
                }
                prevRight = w.BoundingBox.Right;
            }
            result.Add(cells);
        }
        return result;
    }
}

/// <summary>JPEG / PNG: Bölüm 4.5 — OCR / el yazısı tanıma (HTR) ile okur.</summary>
public sealed class ImageParser : DocumentParser
{
    private readonly string _extension;
    private readonly OcrService _ocr;

    public ImageParser(string extension = ".png", OcrService ocr = null)
    {
        _extension = string.IsNullOrWhiteSpace(extension) ? ".png" : extension;
        _ocr = ocr;
    }

    public override string SourceName => "Görüntü (OCR/HTR)";

    public override ParsedDocument Parse(byte[] content)
    {
        if (_ocr != null && _ocr.ActiveProvider != null)
            return _ocr.ParseWithOcr(content, _extension, SourceName);

        return new ParsedDocument
        {
            Source = SourceName,
            ImageCount = 1,
            Readable = false,
            Note = "Görüntü için aktif OCR motoru bulunamadı; belge manuel incelemeye alındı."
        };
    }
}

/// <summary>Eski Word 97-2003 (.doc) ikili formatı: kabul edilir ancak otomatik okunmaz.</summary>
public sealed class LegacyDocParser : DocumentParser
{
    public override string SourceName => "Word 97-2003 (.doc)";

    public override ParsedDocument Parse(byte[] content) => new()
    {
        Source = SourceName,
        Readable = false,
        Note = ".doc formatındaki belge otomatik okunamadı. Daha doğru sonuç için belgeyi .docx, PDF veya görüntü olarak " +
               "yükleyebilirsiniz; belge manuel incelemeye alındı."
    };
}

public static class ParserFactory
{
    public static DocumentParser ForExtension(string ext, OcrService ocr = null)
    {
        var e = (ext ?? "").ToLowerInvariant();
        return e switch
        {
            ".docx" => new DocxParser(),
            ".pdf" => new PdfParser(ocr),
            ".jpg" or ".jpeg" or ".png" => new ImageParser(e, ocr),
            ".doc" => new LegacyDocParser(),
            _ => throw new ArgumentException($"{ext} için okuyucu yok")
        };
    }
}

// ---------------------------------------------------------------------------
/// <summary>Ham etiket/değer çiftlerini Ek-16 alanlarına eşler.</summary>
public sealed class Ek16FieldExtractor
{
    private static readonly Regex YearAndTermRe = new(@"(\d{4}\s*-\s*\d{4})\s*(Güz|Bahar|Yaz)", RegexOptions.IgnoreCase);

    private static string Compact(string text) => TextUtils.Fold(text).Replace(" ", "");

    private static int Score(Ek16Field field, Segment seg)
    {
        var label = Compact(seg.Label);
        if (label.Length == 0) return 0;
        var aliases = new[] { field.Label }.Concat(field.Aliases).Select(Compact).ToList();

        var sectionOk = field.Group == Ek16Schema.GroupCompany || seg.Section != DocumentParser.SectionCompany;
        if (field.Group == Ek16Schema.GroupStudent && seg.Section == DocumentParser.SectionCompany) sectionOk = false;

        if (aliases.Contains(label)) return sectionOk ? 4 : 1;
        if (field.Group == Ek16Schema.GroupCompany && seg.Section == DocumentParser.SectionCompany &&
            field.SectionAliases.Select(Compact).Contains(label))
            return 3;
        if (sectionOk && aliases.Any(a => a.Length >= 5 && label.StartsWith(a))) return 2;
        return 0;
    }

    public Dictionary<string, string> Extract(ParsedDocument parsed)
    {
        var used = new HashSet<int>();
        var found = new Dictionary<string, string>();
        foreach (var field in Ek16Schema.Fields)
        {
            int best = -1, bestScore = 0;
            for (var i = 0; i < parsed.Segments.Count; i++)
            {
                if (used.Contains(i)) continue;
                var s = Score(field, parsed.Segments[i]);
                var better = s > bestScore ||
                             (s == bestScore && s > 0 && best >= 0 && parsed.Segments[best].Value.Length == 0 &&
                              parsed.Segments[i].Value.Length > 0);
                if (better)
                {
                    best = i;
                    bestScore = s;
                }
            }
            if (best >= 0 && bestScore >= 2)
            {
                used.Add(best);
                found[field.Key] = parsed.Segments[best].Value;
            }
        }

        // Öğretim yılı içinde "2025-2026 Bahar" gibi yarıyıl da varsa ayır
        if (found.TryGetValue("ogretim_yili", out var oy) && !string.IsNullOrWhiteSpace(oy))
        {
            var m = YearAndTermRe.Match(oy);
            if (m.Success)
            {
                found["ogretim_yili"] = Regex.Replace(m.Groups[1].Value, @"\s+", "");
                if (!found.ContainsKey("yariyil") || string.IsNullOrWhiteSpace(found["yariyil"]))
                    found["yariyil"] = NormalizeTerm(m.Groups[2].Value);
            }
        }

        return found;
    }

    private static string NormalizeTerm(string raw)
    {
        var f = TextUtils.Fold(raw);
        if (f.StartsWith("guz")) return "Güz";
        if (f.StartsWith("bahar")) return "Bahar";
        if (f.StartsWith("yaz")) return "Yaz";
        return raw.Trim();
    }
}
