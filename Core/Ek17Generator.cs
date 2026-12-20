using System.Globalization;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace StajEvrak.Core;

/*
 * Bölüm 4.7 — Tamamlandı statüsündeki başvurulardan resmi MF-OGR-EK-17 şablonuna göre
 * otomatik Ek-17 belgesi üretimi (.xlsx resmi şablon + .docx uyumlu çıktı).
 * NYP: Ek17GeneratorBase soyut sınıfı, Ek17XlsxGenerator ve Ek17DocxGenerator alt sınıfları,
 * Ek17GeneratorFactory çok biçimli üreticisi.
 */

public sealed class Ek17FileResult
{
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
    public string ContentType { get; init; } = "";
    public string FileName { get; init; } = "";
}

public abstract class Ek17GeneratorBase
{
    private static readonly CultureInfo Tr = new("tr-TR");

    public abstract string Format { get; }

    public abstract Ek17FileResult Generate(IReadOnlyList<Application> completedApps,
                                            IReadOnlyDictionary<int, DatasetRecord> datasetByAppId,
                                            string preparedBy = null,
                                            string templatePath = null);

    protected internal static string ValueFor(Application app, string key)
    {
        var ext = app.CurrentDocument?.ExtractedData;
        if (ext != null && ext.TryGetValue(key, out var dv) && !string.IsNullOrWhiteSpace(dv))
            return dv.Trim();
        return app.Field(key);
    }

    protected internal static string Fallback(string primary, string secondary) =>
        !string.IsNullOrWhiteSpace(primary) ? primary.Trim() : (secondary ?? "").Trim();

    protected internal static (string FirstName, string LastName) SplitName(string fullName)
    {
        var parts = (fullName ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return ("", "");
        if (parts.Length == 1) return (parts[0], "");
        return (string.Join(" ", parts[..^1]), parts[^1]);
    }

    protected internal static string FormatTcAndNationality(Application app)
    {
        var tc = ValueFor(app, "tc_kimlik_no");
        var uyruk = ValueFor(app, "uyruk");
        var f = TextUtils.Fold(uyruk);
        if (tc.StartsWith("99", StringComparison.Ordinal) || f.Contains("yabanci"))
            return string.IsNullOrWhiteSpace(uyruk) ? tc : $"{tc}\n{uyruk}";
        return tc;
    }

    /// <summary>Resmi ** dipnotuna uygun kısa ve okunaklı sağlık yardım statüsü.</summary>
    protected internal static string FormatHealthStatus(string raw)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0) return "";
        var f = TextUtils.Fold(t);
        if (f.Contains("anne") || f.Contains("baba")) return "1 (Anne/Baba)";
        if (f.Contains("kendi") || f.Contains("gss")) return "2 (Kendi/GSS)";
        if (f == "yok") return "6 (Yok)";
        return t;
    }

    protected internal static string FormatCompanyBlock(Application app)
    {
        var name = ValueFor(app, "firma_adi");
        var addr = ValueFor(app, "firma_adresi");
        if (string.IsNullOrWhiteSpace(name)) return addr;
        if (string.IsNullOrWhiteSpace(addr)) return name;
        return $"{name}\n{addr}";
    }

    protected internal static string FormatAbsentDays(Application app)
    {
        var selected = app.StajGunleri?.ToHashSet() ?? new HashSet<string>();
        var shortNames = new Dictionary<string, string>
        {
            ["0"] = "Pzt", ["1"] = "Sal", ["2"] = "Çar", ["3"] = "Per", ["4"] = "Cum", ["5"] = "Cmt"
        };
        var weekdayAbsent = new[] { "0", "1", "2", "3", "4" }
            .Where(d => !selected.Contains(d))
            .Select(d => shortNames[d])
            .ToList();
        if (!selected.Contains("5")) weekdayAbsent.Add("Cmt");
        weekdayAbsent.Add("Paz");
        return string.Join(", ", weekdayAbsent);
    }

    protected internal static string FormatAbroadFlag(Application app)
    {
        var addr = TextUtils.Fold(ValueFor(app, "firma_adresi"));
        if (addr.Contains("yurtdisi") || addr.Contains("yurt disi") || addr.Contains("germany") ||
            addr.Contains("almanya") || addr.Contains("usa") || addr.Contains("ingiltere"))
            return "E";
        return "H";
    }

    protected static string DepartmentHeading(Application first)
    {
        var dept = first != null ? ValueFor(first, "bolum") : "";
        if (string.IsNullOrWhiteSpace(dept)) dept = "YAZILIM MÜHENDİSLİĞİ";
        var upper = dept.ToUpper(Tr);
        if (!upper.Contains("BÖLÜM")) upper += " BÖLÜMÜ";
        return $"KOCAELİ ÜNİVERSİTESİ {upper}";
    }

    protected static string TermHeading(Application first)
    {
        if (first == null) return "EĞİTİM ÖĞRETİM DÖNEMİ STAJ BAŞVURU LİSTESİ";
        var yil = ValueFor(first, "ogretim_yili");
        var yariyil = ValueFor(first, "yariyil").ToUpper(Tr);
        var prefix = string.Join(" ", new[] { yil, yariyil }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrEmpty(prefix)
            ? "EĞİTİM ÖĞRETİM DÖNEMİ STAJ BAŞVURU LİSTESİ"
            : $"{prefix} EĞİTİM ÖĞRETİM DÖNEMİ STAJ BAŞVURU LİSTESİ";
    }
}

/// <summary>Resmi MF-OGR-EK-17 Excel şablonunu okunaklı sütun genişlikleri, wrapText ve tek sayfa sığdırma ile doldurur.</summary>
public sealed class Ek17XlsxGenerator : Ek17GeneratorBase
{
    private const int FirstStudentRow = 6;
    private const int TemplateStudentSlots = 17; // Satır 6..22
    private static readonly Regex CellRefRe = new(@"^([A-Z]+)(\d+)$", RegexOptions.Compiled);

    private static readonly (uint Index, double Width)[] OfficialWidths =
    {
        (1, 2.5),   // A: sol boşluk
        (2, 6.0),   // B: Sıra No
        (3, 17.0),  // C: Adı
        (4, 15.0),  // D: Soyadı
        (5, 15.0),  // E: * T.C. No / Uyruğu
        (6, 13.5),  // F: Doğum Tarihi
        (7, 15.0),  // G: **Sağlık Yardım Statüsü
        (8, 13.5),  // H: Staj Başlangıç Tarihi
        (9, 13.5),  // I: Staj Bitiş Tarihi
        (10, 9.5),  // J: Staj Yaptığı Gün Sayısı
        (11, 13.5), // K: Devam Etmediği Günler
        (12, 10.5), // L: ***Yurtdışı Stajı mı?
        (13, 42.0), // M: İşletme Adı-Adresi
    };

    public override string Format => "xlsx";

    public override Ek17FileResult Generate(IReadOnlyList<Application> completedApps,
                                            IReadOnlyDictionary<int, DatasetRecord> datasetByAppId,
                                            string preparedBy = null,
                                            string templatePath = null)
    {
        var bytes = !string.IsNullOrWhiteSpace(templatePath) && File.Exists(templatePath)
            ? GenerateFromTemplate(completedApps, datasetByAppId, preparedBy, templatePath)
            : GenerateFallbackWorkbook(completedApps, datasetByAppId, preparedBy);

        var suffix = completedApps.Count == 1 ? $"_{completedApps[0].StudentNo ?? completedApps[0].Id.ToString()}" : "";
        return new Ek17FileResult
        {
            Bytes = bytes,
            ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            FileName = $"MF-OGR-EK-17{suffix}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };
    }

    private static byte[] GenerateFromTemplate(IReadOnlyList<Application> apps,
                                               IReadOnlyDictionary<int, DatasetRecord> datasetByAppId,
                                               string preparedBy, string templatePath)
    {
        using var ms = new MemoryStream();
        ms.Write(File.ReadAllBytes(templatePath));
        ms.Position = 0;

        using (var doc = SpreadsheetDocument.Open(ms, true))
        {
            var wbPart = doc.WorkbookPart!;
            var wsPart = (WorksheetPart)wbPart.GetPartById(wbPart.Workbook.Sheets!.Elements<S.Sheet>().First().Id!);
            var worksheet = wsPart.Worksheet;
            var sheetData = worksheet.GetFirstChild<S.SheetData>()!;

            PolishStyles(wbPart);
            ApplyColumnWidths(worksheet);
            ConfigurePrintFit(worksheet);

            var extraRows = Math.Max(0, apps.Count - TemplateStudentSlots);
            if (extraRows > 0)
                ExpandTemplateRows(worksheet, sheetData, extraRows);

            var first = apps.FirstOrDefault();
            SetInlineCell(sheetData, "B2", DepartmentHeading(first));
            SetInlineCell(sheetData, "B3", TermHeading(first));

            // Boş şablon satırlarını da düzenli yükseklikte tut
            for (var r = FirstStudentRow; r < FirstStudentRow + TemplateStudentSlots + extraRows; r++)
            {
                var emptyRow = sheetData.Elements<S.Row>().FirstOrDefault(x => x.RowIndex?.Value == (uint)r);
                if (emptyRow != null)
                {
                    emptyRow.Height = 18;
                    emptyRow.CustomHeight = true;
                }
            }

            for (var i = 0; i < apps.Count; i++)
            {
                var app = apps[i];
                datasetByAppId.TryGetValue(app.Id, out var ds);
                var r = FirstStudentRow + i;
                var row = FindOrCreateRow(sheetData, r);

                var fullName = Fallback(ValueFor(app, "ad_soyad"), app.StudentName);
                var (firstName, lastName) = SplitName(fullName);
                var tc = FormatTcAndNationality(app);
                var dob = TextUtils.FormatDateTr(ValueFor(app, "dogum_tarihi"));
                var sgk = FormatHealthStatus(Fallback(ValueFor(app, "saglik_yardimi"), ds?.SaglikYardimi));
                var start = TextUtils.FormatDateTr(ValueFor(app, "staj_baslangic"));
                var end = TextUtils.FormatDateTr(ValueFor(app, "staj_bitis"));
                var days = ValueFor(app, "staj_gun_sayisi");
                var absent = FormatAbsentDays(app);
                var abroad = FormatAbroadFlag(app);
                var company = FormatCompanyBlock(app);

                var companyLines = EstimateLines(company, 36);
                var tcLines = tc.Split('\n').Length;
                var maxLines = Math.Max(2, Math.Max(companyLines, tcLines));
                row.Height = Math.Max(30, maxLines * 15 + 10);
                row.CustomHeight = true;

                SetNumberCell(sheetData, $"B{r}", (i + 1).ToString());
                SetInlineCell(sheetData, $"C{r}", firstName);
                SetInlineCell(sheetData, $"D{r}", lastName);
                SetInlineCell(sheetData, $"E{r}", tc);
                SetInlineCell(sheetData, $"F{r}", dob);
                SetInlineCell(sheetData, $"G{r}", sgk);
                SetInlineCell(sheetData, $"H{r}", start);
                SetInlineCell(sheetData, $"I{r}", end);
                SetInlineCell(sheetData, $"J{r}", days);
                SetInlineCell(sheetData, $"K{r}", absent);
                SetInlineCell(sheetData, $"L{r}", abroad);
                SetInlineCell(sheetData, $"M{r}", company);
            }

            var footerShift = extraRows;
            SetInlineCell(sheetData, $"D{27 + footerShift}", DateTime.Now.ToString("dd.MM.yyyy"));
            SetInlineCell(sheetData, $"D{29 + footerShift}", string.IsNullOrWhiteSpace(preparedBy) ? "Sistem Yöneticisi" : preparedBy);

            // D29:F29 birleştir ki uzun düzenleyen adları kesilmesin
            var merges = worksheet.GetFirstChild<S.MergeCells>() ?? worksheet.InsertAfter(new S.MergeCells(), sheetData);
            var d29Ref = $"D{29 + footerShift}:F{29 + footerShift}";
            if (!merges.Elements<S.MergeCell>().Any(m => m.Reference?.Value == d29Ref))
                merges.AppendChild(new S.MergeCell { Reference = d29Ref });
            merges.Count = (uint)merges.Elements<S.MergeCell>().Count();

            worksheet.Save();
            wbPart.Workbook.Save();
        }
        return ms.ToArray();
    }

    private static int EstimateLines(string text, int charsPerLine)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        var total = 0;
        foreach (var part in text.Split('\n'))
            total += Math.Max(1, (int)Math.Ceiling(part.Length / (double)charsPerLine));
        return total;
    }

    private static void PolishStyles(WorkbookPart wbPart)
    {
        var ss = wbPart.WorkbookStylesPart?.Stylesheet;
        var xfs = ss?.CellFormats?.Elements<S.CellFormat>().ToList();
        if (xfs == null) return;

        static void SetAlign(S.CellFormat xf, S.HorizontalAlignmentValues horiz, bool wrap)
        {
            xf.ApplyAlignment = true;
            var al = xf.Alignment ?? xf.AppendChild(new S.Alignment());
            al.ShrinkToFit = null;
            al.WrapText = wrap;
            al.Horizontal = horiz;
            al.Vertical = S.VerticalAlignmentValues.Center;
        }

        // M sütunu (İşletme Adı-Adresi): shrinkToFit kaldır, sola yaslı wrapText yap
        foreach (var idx in new[] { 11, 25 })
            if (idx < xfs.Count) SetAlign(xfs[idx], S.HorizontalAlignmentValues.Left, true);

        // C, D sütunları (Adı / Soyadı): sola yaslı wrapText
        foreach (var idx in new[] { 14, 19 })
            if (idx < xfs.Count) SetAlign(xfs[idx], S.HorizontalAlignmentValues.Left, true);

        // E..L sütunları (Kimlik, Tarih, Sağlık, Günler, Yurtdışı): ortalı wrapText
        foreach (var idx in new[] { 12, 13, 15, 16, 17, 18, 20, 21, 22 })
            if (idx < xfs.Count) SetAlign(xfs[idx], S.HorizontalAlignmentValues.Center, true);

        // Düzenleyen alt satır değerleri (D27, D29)
        if (38 < xfs.Count) SetAlign(xfs[38], S.HorizontalAlignmentValues.Left, false);

        ss!.Save();
    }

    private static void ApplyColumnWidths(S.Worksheet worksheet)
    {
        var cols = worksheet.GetFirstChild<S.Columns>();
        if (cols == null) return;

        var defaultTail = cols.Elements<S.Column>().FirstOrDefault(c => c.Min?.Value >= 14);
        var defaultStyle = defaultTail?.Style?.Value ?? 1U;
        cols.RemoveAllChildren<S.Column>();

        foreach (var (idx, width) in OfficialWidths)
        {
            cols.AppendChild(new S.Column
            {
                Min = idx,
                Max = idx,
                Width = width,
                Style = defaultStyle,
                CustomWidth = true
            });
        }
        cols.AppendChild(new S.Column { Min = 14, Max = 16384, Width = 9.140625, Style = defaultStyle });
    }

    private static void ConfigurePrintFit(S.Worksheet worksheet)
    {
        var sheetPr = worksheet.GetFirstChild<S.SheetProperties>() ?? worksheet.PrependChild(new S.SheetProperties());
        var pageSetUpPr = sheetPr.GetFirstChild<S.PageSetupProperties>() ?? sheetPr.AppendChild(new S.PageSetupProperties());
        pageSetUpPr.FitToPage = true;

        var pageSetup = worksheet.GetFirstChild<S.PageSetup>();
        if (pageSetup != null)
        {
            pageSetup.Orientation = S.OrientationValues.Landscape;
            pageSetup.PaperSize = 9; // A4
            pageSetup.FitToWidth = 1;
            pageSetup.FitToHeight = 0;
        }
    }

    private static void ExpandTemplateRows(S.Worksheet worksheet, S.SheetData sheetData, int extraRows)
    {
        var templateRow = sheetData.Elements<S.Row>().First(r => r.RowIndex?.Value == 7);
        var styleMap = templateRow.Elements<S.Cell>()
            .ToDictionary(c => CellRefRe.Match(c.CellReference!.Value!).Groups[1].Value, c => c.StyleIndex);

        foreach (var row in sheetData.Elements<S.Row>().Where(r => r.RowIndex?.Value >= 23).OrderByDescending(r => r.RowIndex!.Value).ToList())
        {
            var newIdx = (uint)(row.RowIndex!.Value + extraRows);
            row.RowIndex = newIdx;
            foreach (var cell in row.Elements<S.Cell>())
            {
                var col = CellRefRe.Match(cell.CellReference!.Value!).Groups[1].Value;
                cell.CellReference = $"{col}{newIdx}";
            }
        }

        var merges = worksheet.GetFirstChild<S.MergeCells>();
        if (merges != null)
        {
            foreach (var mc in merges.Elements<S.MergeCell>())
            {
                if (mc.Reference?.Value == "B23:J23")
                    mc.Reference = $"B{23 + extraRows}:J{23 + extraRows}";
            }
        }

        var insertBefore = sheetData.Elements<S.Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)(23 + extraRows));
        for (var k = 0; k < extraRows; k++)
        {
            var rNum = (uint)(23 + k);
            var newRow = new S.Row { RowIndex = rNum };
            foreach (var kv in styleMap)
                newRow.AppendChild(new S.Cell { CellReference = $"{kv.Key}{rNum}", StyleIndex = kv.Value });
            if (insertBefore != null) sheetData.InsertBefore(newRow, insertBefore);
            else sheetData.AppendChild(newRow);
        }
    }

    private static S.Row FindOrCreateRow(S.SheetData sheetData, int rowNumber)
    {
        var existing = sheetData.Elements<S.Row>().FirstOrDefault(r => r.RowIndex?.Value == (uint)rowNumber);
        if (existing != null) return existing;
        var row = new S.Row { RowIndex = (uint)rowNumber };
        sheetData.AppendChild(row);
        return row;
    }

    private static S.Cell FindOrCreateCell(S.SheetData sheetData, string cellRef)
    {
        var m = CellRefRe.Match(cellRef);
        var rowNum = int.Parse(m.Groups[2].Value);
        var row = FindOrCreateRow(sheetData, rowNum);
        var cell = row.Elements<S.Cell>().FirstOrDefault(c => c.CellReference?.Value == cellRef);
        if (cell != null) return cell;
        cell = new S.Cell { CellReference = cellRef };
        row.AppendChild(cell);
        return cell;
    }

    private static void SetInlineCell(S.SheetData sheetData, string cellRef, string value)
    {
        var cell = FindOrCreateCell(sheetData, cellRef);
        cell.RemoveAllChildren<S.CellValue>();
        cell.RemoveAllChildren<S.InlineString>();
        cell.DataType = S.CellValues.InlineString;
        cell.InlineString = new S.InlineString(new S.Text(value ?? "") { Space = SpaceProcessingModeValues.Preserve });
    }

    private static void SetNumberCell(S.SheetData sheetData, string cellRef, string numberStr)
    {
        var cell = FindOrCreateCell(sheetData, cellRef);
        cell.RemoveAllChildren<S.CellValue>();
        cell.RemoveAllChildren<S.InlineString>();
        cell.DataType = null;
        cell.CellValue = new S.CellValue(numberStr ?? "");
    }

    private static byte[] GenerateFallbackWorkbook(IReadOnlyList<Application> apps,
                                                 IReadOnlyDictionary<int, DatasetRecord> datasetByAppId,
                                                 string preparedBy)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook, true))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new S.Workbook();
            var wsPart = wbPart.AddNewPart<WorksheetPart>();
            var sd = new S.SheetData();
            wsPart.Worksheet = new S.Worksheet(sd);
            wbPart.Workbook.AppendChild(new S.Sheets()).AppendChild(new S.Sheet
            {
                Id = wbPart.GetIdOfPart(wsPart), SheetId = 1, Name = "Ek17 Formu"
            });
            sd.AppendChild(MakeSimpleRow(new[] { DepartmentHeading(apps.FirstOrDefault()), "MF-OGR-EK-17" }));
            sd.AppendChild(MakeSimpleRow(new[] { TermHeading(apps.FirstOrDefault()) }));
            sd.AppendChild(MakeSimpleRow(new[]
            {
                "Sıra No", "Adı", "Soyadı", "* T.C. No / Uyruğu", "Doğum Tarihi", "**Sağlık Yardım Statüsü",
                "Staj Başlangıç Tarihi", "Staj Bitiş Tarihi", "Staj Yaptığı Gün Sayısı",
                "Devam Etmediği Günler", "***Yurtdışı Stajı mı? (E/H)", "İşletme Adı-Adresi"
            }));
            for (var i = 0; i < apps.Count; i++)
            {
                var app = apps[i];
                datasetByAppId.TryGetValue(app.Id, out var ds);
                var (fn, ln) = SplitName(Fallback(ValueFor(app, "ad_soyad"), app.StudentName));
                sd.AppendChild(MakeSimpleRow(new[]
                {
                    (i + 1).ToString(), fn, ln, FormatTcAndNationality(app),
                    TextUtils.FormatDateTr(ValueFor(app, "dogum_tarihi")),
                    FormatHealthStatus(Fallback(ValueFor(app, "saglik_yardimi"), ds?.SaglikYardimi)),
                    TextUtils.FormatDateTr(ValueFor(app, "staj_baslangic")),
                    TextUtils.FormatDateTr(ValueFor(app, "staj_bitis")),
                    ValueFor(app, "staj_gun_sayisi"),
                    FormatAbsentDays(app), FormatAbroadFlag(app),
                    FormatCompanyBlock(app)
                }));
            }
            sd.AppendChild(MakeSimpleRow(new[] { "Tarih :", DateTime.Now.ToString("dd.MM.yyyy"), "Düzenleyen:", preparedBy ?? "" }));
            wbPart.Workbook.Save();
        }
        return ms.ToArray();
    }

    private static S.Row MakeSimpleRow(IEnumerable<string> values)
    {
        var row = new S.Row();
        foreach (var v in values)
            row.AppendChild(new S.Cell
            {
                DataType = S.CellValues.InlineString,
                InlineString = new S.InlineString(new S.Text(v ?? "") { Space = SpaceProcessingModeValues.Preserve })
            });
        return row;
    }
}

/// <summary>Resmi MF-OGR-EK-17 düzenini sabit sütun genişlikleriyle (tblGrid) Word (.docx) olarak üretir.</summary>
public sealed class Ek17DocxGenerator : Ek17GeneratorBase
{
    public override string Format => "docx";

    public override Ek17FileResult Generate(IReadOnlyList<Application> completedApps,
                                            IReadOnlyDictionary<int, DatasetRecord> datasetByAppId,
                                            string preparedBy = null,
                                            string templatePath = null)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document();
            var body = main.Document.AppendChild(new W.Body());

            var secPr = new W.SectionProperties(
                new W.PageSize { Width = 16838, Height = 11906, Orient = W.PageOrientationValues.Landscape },
                new W.PageMargin { Top = 600, Bottom = 600, Left = 600, Right = 600 });

            var first = completedApps.FirstOrDefault();

            var titleTbl = new W.Table();
            titleTbl.AppendChild(new W.TableProperties(
                new W.TableWidth { Width = "15638", Type = W.TableWidthUnitValues.Dxa },
                new W.TableLayout { Type = W.TableLayoutValues.Fixed },
                NoBorders()));
            titleTbl.AppendChild(MakeGrid(13200, 2438));
            var tRow1 = new W.TableRow();
            tRow1.AppendChild(MakeCell(DepartmentHeading(first), 13200, true, 20, "FFFFFF", "0D0D0F", W.JustificationValues.Center));
            tRow1.AppendChild(MakeCell("MF-OGR-EK-17", 2438, true, 16, "FFFFFF", "B30F22", W.JustificationValues.Right));
            titleTbl.AppendChild(tRow1);
            var tRow2 = new W.TableRow();
            tRow2.AppendChild(MakeCell(TermHeading(first), 13200, true, 18, "FFFFFF", "34343B", W.JustificationValues.Center));
            tRow2.AppendChild(MakeCell("", 2438, false, 16, "FFFFFF", "34343B"));
            titleTbl.AppendChild(tRow2);
            body.AppendChild(titleTbl);

            body.AppendChild(MakeParagraph("", false, 10, W.JustificationValues.Left, "000000", 60));

            var widths = new[] { 560, 1280, 1180, 1320, 1020, 1460, 1020, 1020, 720, 1180, 780, 4098 };
            var table = new W.Table();
            table.AppendChild(new W.TableProperties(
                new W.TableWidth { Width = "15638", Type = W.TableWidthUnitValues.Dxa },
                new W.TableLayout { Type = W.TableLayoutValues.Fixed },
                ThinBorders()));
            table.AppendChild(MakeGrid(widths));

            var grpRow = new W.TableRow(new W.TableRowProperties(new W.TableHeader(), new W.CantSplit()));
            var stuW = widths[..6].Sum();
            var stajW = widths[6..11].Sum();
            var empW = widths[11];
            grpRow.AppendChild(MakeMergedCell("Öğrenci Bilgileri", stuW, 6, true, 16, "17171A", "FFFFFF", W.JustificationValues.Center));
            grpRow.AppendChild(MakeMergedCell("Staj Bilgileri", stajW, 5, true, 16, "17171A", "FFFFFF", W.JustificationValues.Center));
            grpRow.AppendChild(MakeCell("İşletme Bilgileri", empW, true, 16, "17171A", "FFFFFF", W.JustificationValues.Center));
            table.AppendChild(grpRow);

            var headers = new[]
            {
                "Sıra No", "Adı", "Soyadı", "* T.C. No\nUyruğu", "Doğum Tarihi", "**Sağlık Yardım Statüsü",
                "Staj Başlangıç Tarihi", "Staj Bitiş Tarihi", "Staj Yaptığı Gün Sayısı",
                "Devam Etmediği Günler", "***Yurtdışı Stajı mı? (E/H)", "İşletme Adı-Adresi"
            };
            var hdrRow = new W.TableRow(new W.TableRowProperties(new W.TableHeader(), new W.CantSplit()));
            for (var i = 0; i < headers.Length; i++)
                hdrRow.AppendChild(MakeCell(headers[i], widths[i], true, 14, "F4F3F1", "0D0D0F", W.JustificationValues.Center));
            table.AppendChild(hdrRow);

            for (var i = 0; i < completedApps.Count; i++)
            {
                var app = completedApps[i];
                datasetByAppId.TryGetValue(app.Id, out var ds);
                var bg = i % 2 == 1 ? "FAF9F7" : "FFFFFF";
                var (fn, ln) = SplitName(Fallback(ValueFor(app, "ad_soyad"), app.StudentName));

                var cells = new[]
                {
                    (i + 1).ToString(),
                    fn,
                    ln,
                    FormatTcAndNationality(app),
                    TextUtils.FormatDateTr(ValueFor(app, "dogum_tarihi")),
                    FormatHealthStatus(Fallback(ValueFor(app, "saglik_yardimi"), ds?.SaglikYardimi)),
                    TextUtils.FormatDateTr(ValueFor(app, "staj_baslangic")),
                    TextUtils.FormatDateTr(ValueFor(app, "staj_bitis")),
                    ValueFor(app, "staj_gun_sayisi"),
                    FormatAbsentDays(app),
                    FormatAbroadFlag(app),
                    FormatCompanyBlock(app)
                };
                var row = new W.TableRow(new W.TableRowProperties(new W.CantSplit()));
                for (var c = 0; c < cells.Length; c++)
                {
                    var align = c is 0 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 ? W.JustificationValues.Center : W.JustificationValues.Left;
                    row.AppendChild(MakeCell(cells[c], widths[c], false, 15, bg, "16161A", align));
                }
                table.AppendChild(row);
            }

            body.AppendChild(table);
            body.AppendChild(MakeParagraph("", false, 10, W.JustificationValues.Left, "000000", 80));

            body.AppendChild(MakeParagraph("* 99 ile başlayan T.C. Numaraları Yabancı Uyruk olup, uyruk bilgisinin yazılması gerekmektedir.", false, 14, W.JustificationValues.Left, "55545A", 25));
            body.AppendChild(MakeParagraph("** Ek-16 formunda öğrencinin işaretlediği rakam / sağlık statüsü yazılacaktır. (25 Yaşından Gün Almış Erkek Öğrenciler 6 nolu Sağlık Statüsünü İşaretler)", false, 14, W.JustificationValues.Left, "55545A", 25));
            body.AppendChild(MakeParagraph("*** E İse Öğrenci Kendi İmkanlarıyla SGK Yaptırır", false, 14, W.JustificationValues.Left, "55545A", 120));

            var signTbl = new W.Table();
            signTbl.AppendChild(new W.TableProperties(
                new W.TableWidth { Width = "15638", Type = W.TableWidthUnitValues.Dxa },
                new W.TableLayout { Type = W.TableLayoutValues.Fixed },
                NoBorders()));
            signTbl.AppendChild(MakeGrid(5212, 5213, 5213));
            var sRow = new W.TableRow();
            sRow.AppendChild(MakeCell($"Tarih : {DateTime.Now:dd.MM.yyyy}", 5212, true, 16, "FFFFFF", "16161A"));
            sRow.AppendChild(MakeCell($"Düzenleyenin\nAdı-Soyadı : {(string.IsNullOrWhiteSpace(preparedBy) ? "Sistem Yöneticisi" : preparedBy)}\nTelefon : ", 5213, false, 16, "FFFFFF", "16161A"));
            sRow.AppendChild(MakeCell("İmza :\n\n________________________", 5213, false, 16, "FFFFFF", "16161A", W.JustificationValues.Center));
            signTbl.AppendChild(sRow);
            body.AppendChild(signTbl);

            body.AppendChild(secPr);
            main.Document.Save();
        }

        var suffix = completedApps.Count == 1 ? $"_{completedApps[0].StudentNo ?? completedApps[0].Id.ToString()}" : "";
        return new Ek17FileResult
        {
            Bytes = ms.ToArray(),
            ContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            FileName = $"MF-OGR-EK-17{suffix}_{DateTime.Now:yyyyMMdd_HHmm}.docx"
        };
    }

    private static W.TableGrid MakeGrid(params int[] widths)
    {
        var grid = new W.TableGrid();
        foreach (var w in widths)
            grid.AppendChild(new W.GridColumn { Width = w.ToString() });
        return grid;
    }

    private static W.TableBorders ThinBorders() => new(
        new W.TopBorder { Val = W.BorderValues.Single, Size = 6, Color = "BFBDB8" },
        new W.BottomBorder { Val = W.BorderValues.Single, Size = 6, Color = "BFBDB8" },
        new W.LeftBorder { Val = W.BorderValues.Single, Size = 6, Color = "BFBDB8" },
        new W.RightBorder { Val = W.BorderValues.Single, Size = 6, Color = "BFBDB8" },
        new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4, Color = "D9D6D0" },
        new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4, Color = "D9D6D0" });

    private static W.TableBorders NoBorders() => new(
        new W.TopBorder { Val = W.BorderValues.None },
        new W.BottomBorder { Val = W.BorderValues.None },
        new W.LeftBorder { Val = W.BorderValues.None },
        new W.RightBorder { Val = W.BorderValues.None },
        new W.InsideHorizontalBorder { Val = W.BorderValues.None },
        new W.InsideVerticalBorder { Val = W.BorderValues.None });

    private static W.Paragraph MakeParagraph(string text, bool bold, int halfPoints, W.JustificationValues align, string hexColor, int spaceAfter = 40)
    {
        var p = new W.Paragraph(new W.ParagraphProperties(
            new W.Justification { Val = align },
            new W.SpacingBetweenLines { Before = "0", After = spaceAfter.ToString() }));
        var rp = new W.RunProperties(
            new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
            new W.FontSize { Val = halfPoints.ToString() },
            new W.Color { Val = hexColor });
        if (bold) rp.AppendChild(new W.Bold());
        p.AppendChild(new W.Run(rp, new W.Text(text ?? "") { Space = SpaceProcessingModeValues.Preserve }));
        return p;
    }

    private static W.TableCell MakeMergedCell(string text, int widthDxa, int span, bool bold, int halfPoints, string fillHex, string textHex,
                                              W.JustificationValues align)
    {
        var cell = MakeCell(text, widthDxa, bold, halfPoints, fillHex, textHex, align);
        cell.TableCellProperties!.AppendChild(new W.GridSpan { Val = span });
        return cell;
    }

    private static W.TableCell MakeCell(string text, int widthDxa, bool bold, int halfPoints, string fillHex, string textHex,
                                        W.JustificationValues? align = null)
    {
        var jVal = align ?? W.JustificationValues.Left;
        var cell = new W.TableCell(new W.TableCellProperties(
            new W.TableCellWidth { Width = widthDxa.ToString(), Type = W.TableWidthUnitValues.Dxa },
            new W.TableCellVerticalAlignment { Val = W.TableVerticalAlignmentValues.Center },
            new W.Shading { Val = W.ShadingPatternValues.Clear, Fill = fillHex },
            new W.TableCellMargin
            {
                TopMargin = new W.TopMargin { Width = "80", Type = W.TableWidthUnitValues.Dxa },
                BottomMargin = new W.BottomMargin { Width = "80", Type = W.TableWidthUnitValues.Dxa },
                LeftMargin = new W.LeftMargin { Width = "90", Type = W.TableWidthUnitValues.Dxa },
                RightMargin = new W.RightMargin { Width = "90", Type = W.TableWidthUnitValues.Dxa },
            }));

        foreach (var line in (text ?? "").Split('\n'))
        {
            var p = new W.Paragraph(new W.ParagraphProperties(
                new W.Justification { Val = jVal },
                new W.SpacingBetweenLines { Before = "0", After = "12" }));
            var rp = new W.RunProperties(
                new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                new W.FontSize { Val = halfPoints.ToString() },
                new W.Color { Val = textHex });
            if (bold) rp.AppendChild(new W.Bold());
            p.AppendChild(new W.Run(rp, new W.Text(line) { Space = SpaceProcessingModeValues.Preserve }));
            cell.AppendChild(p);
        }
        return cell;
    }
}

public static class Ek17GeneratorFactory
{
    public static Ek17GeneratorBase ForFormat(string format) =>
        (format ?? "").Trim().ToLowerInvariant() == "docx"
            ? new Ek17DocxGenerator()
            : new Ek17XlsxGenerator();
}
