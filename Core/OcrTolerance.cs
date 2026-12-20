namespace StajEvrak.Core;

/*
 * OCR / el yazısı okuma hatalarına karşı hoşgörülü karşılaştırma (Bölüm 4.5).
 *
 * OCR motorları benzer görünen karakterleri sık karıştırır: 5 ↔ S, 1 ↔ I/l, 0 ↔ O, ':' ↔ 'i', "rn" ↔ "m".
 * Belgedeki değer sisteme girilen değerle birebir aynı değilse ama fark yalnızca bu tür
 * karıştırmalardan oluşuyorsa alan "Uyumlu (OCR farkı)" olarak işaretlenir ve onayı engellemez.
 *
 *  - Sayısal alanlar (TC, öğrenci no, telefon, gün sayısı, tarih): yalnızca harf→rakam düzeltmesi
 *    yapılır; düzeltmeden sonra rakamlar BİREBİR aynı olmalıdır (farklı numara asla kabul edilmez).
 *  - Metin alanları: benzer karakterler eşitlenir ve uzunluğa göre çok küçük bir harf farkına
 *    (≈ her 12 karakterde 1) izin verilir. RAKAMLAR asla değişemez (No:5 ↔ No:7 kabul edilmez);
 *    kısa değerlerde ("T.C.", "Güz") harf farkı da kabul edilmez.
 */
public static class OcrTolerance
{
    // Rakam beklenen yerde OCR'ın okuyabildiği harfler
    private static readonly Dictionary<char, char> LetterToDigit = new()
    {
        ['O'] = '0', ['o'] = '0', ['Q'] = '0',
        ['I'] = '1', ['l'] = '1', ['|'] = '1', ['i'] = '1', ['ı'] = '1', ['İ'] = '1', ['!'] = '1',
        ['S'] = '5', ['s'] = '5', ['$'] = '5',
        ['B'] = '8',
        ['Z'] = '2', ['z'] = '2',
        ['G'] = '6',
    };

    /// <summary>Sayısal bir alandaki harf karıştırmalarını rakama çevirir ("+90 262 I1I" → "+90 262 111").</summary>
    public static string FixDigits(string value)
    {
        if (string.IsNullOrEmpty(value)) return value ?? "";
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (LetterToDigit.TryGetValue(chars[i], out var d)) chars[i] = d;
        return new string(chars);
    }

    // OCR'ın birbirine karıştırdığı karakter çiftleri (Fold sonrası küçük harf)
    private static readonly HashSet<(char, char)> Confusable = BuildConfusable(
        "0o", "1i", "1l", "il", "5s", "8b", "2z", "6g");

    private static HashSet<(char, char)> BuildConfusable(params string[] pairs)
    {
        var set = new HashSet<(char, char)>();
        foreach (var p in pairs) { set.Add((p[0], p[1])); set.Add((p[1], p[0])); }
        return set;
    }

    private const double Forbidden = 1000;

    /// <summary>Karşılaştırma için sadeleştirilmiş metin (Türkçe karakter, boşluk, noktalama; "rn"→"m").</summary>
    public static string Simplify(string value) =>
        TextUtils.Fold(value ?? "").Replace(" ", "").Replace("rn", "m");

    /// <summary>
    /// OCR'a duyarlı düzenleme mesafesi:
    ///  - benzer karakter değişimi (5↔s, 1↔i, 0↔o …) ücretsizdir,
    ///  - bir RAKAMIN başka bir rakama/harfe dönüşmesi, eklenmesi veya silinmesi YASAKTIR
    ///    (No:5 ↔ No:7 asla kabul edilmez),
    ///  - diğer harf ekleme/silme/değiştirme 1 puandır.
    /// </summary>
    public static double OcrDistance(string a, string b)
    {
        var prev = new double[b.Length + 1];
        var cur = new double[b.Length + 1];
        for (var j = 1; j <= b.Length; j++) prev[j] = prev[j - 1] + EditCost(b[j - 1]);
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = prev[0] + EditCost(a[i - 1]);
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(
                    Math.Min(prev[j] + EditCost(a[i - 1]), cur[j - 1] + EditCost(b[j - 1])),
                    prev[j - 1] + SubstituteCost(a[i - 1], b[j - 1]));
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static double EditCost(char c) => char.IsDigit(c) ? Forbidden : 1;

    private static double SubstituteCost(char x, char y)
    {
        if (x == y || Confusable.Contains((x, y))) return 0;
        if (char.IsDigit(x) || char.IsDigit(y)) return Forbidden;
        return 1;
    }

    /// <summary>İki metnin OCR hataları dışında aynı olup olmadığı.</summary>
    public static bool TextClose(string entered, string documentValue)
    {
        var a = Simplify(entered);
        var b = Simplify(documentValue);
        if (a.Length == 0 || b.Length == 0) return false;
        var len = Math.Max(a.Length, b.Length);
        var allowed = len < 6 ? 0 : Math.Max(1, len / 12);   // kısa değerlerde ("T.C.", "Güz") yalnızca benzer karakter
        return OcrDistance(a, b) <= allowed;
    }
}
