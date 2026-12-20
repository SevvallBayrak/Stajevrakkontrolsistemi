<#
  Staj Evrak Doğrulama Sistemi - Windows OCR / el yazısı aracı (Bölüm 4.5 & 6.4)

  macOS'taki Tools/ocr_tool (Apple Vision) aracının Windows karşılığıdır ve aynı JSON
  çıktısını üretir. Windows'un yerleşik OCR motorunu (Windows.Media.Ocr) kullanır;
  ek kurulum gerekmez. Türkçe OCR dil paketi yüklüyse Türkçe, değilse kullanıcının
  varsayılan dili ile okur.

  Kullanım (Windows PowerShell 5.1 - powershell.exe):
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ocr_windows.ps1 <dosya> <uzantı>
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ocr_windows.ps1 -Version

  Desteklenen girdiler: .png .jpg .jpeg (EXIF yönü dikkate alınır) ve .pdf (taranmış sayfalar).
#>
param(
    [Parameter(Position = 0)][string]$Path = "",
    [Parameter(Position = 1)][string]$Ext = "",
    [switch]$Version
)

$ErrorActionPreference = 'Stop'
$script:EngineName = 'Windows OCR'

# ---------------------------------------------------------------------------
# Yardımcılar (Windows'a bağlı olmayan kısım)
# ---------------------------------------------------------------------------
function Write-Result($obj) {
    # Konsol kod sayfasından (ör. 857) bağımsız olmak için doğrudan UTF-8 bayt yazılır
    $json = ConvertTo-Json -InputObject $obj -Depth 8 -Compress
    $bytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($json)
    $stdout = [Console]::OpenStandardOutput()
    $stdout.Write($bytes, 0, $bytes.Length)
    $stdout.Flush()
}

function Write-Failure([string]$message) {
    Write-Result ([ordered]@{
        ok = $false; engine = $script:EngineName; pageCount = 0; fullText = ''
        pages = @(); error = $message
    })
}

# Türkçe karakter sadeleştirme (Swift aracındaki foldTurkish ile aynı).
# Karakterler kod numarasıyla yazıldı: dosya hangi kodlamayla okunursa okunsun doğru çalışır.
$script:FoldMap = @{
    ([char]0x0131) = 'i'; ([char]0x0130) = 'i'; ([char]0x011F) = 'g'; ([char]0x011E) = 'g'
    ([char]0x00FC) = 'u'; ([char]0x00DC) = 'u'; ([char]0x015F) = 's'; ([char]0x015E) = 's'
    ([char]0x00F6) = 'o'; ([char]0x00D6) = 'o'; ([char]0x00E7) = 'c'; ([char]0x00C7) = 'c'
    ([char]0x00E2) = 'a'; ([char]0x00C2) = 'a'; ([char]0x00EE) = 'i'; ([char]0x00CE) = 'i'
    ([char]0x00FB) = 'u'; ([char]0x00DB) = 'u'
}
function ConvertTo-Folded([string]$text) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $text.ToCharArray()) {
        if ($script:FoldMap.ContainsKey($ch)) { [void]$sb.Append($script:FoldMap[$ch]) }
        elseif ([int]$ch -eq 0x0307) { }  # birleşik nokta
        else { [void]$sb.Append([char]::ToLowerInvariant($ch)) }
    }
    return $sb.ToString()
}

# Bölgedeki koyu (imza/yazı) ve renkli (kaşe/mavi mürekkep) piksel oranı.
# Piksel dizisi BGRA, önceden çarpılmış alfa. Swift aracındaki measureInkRatios ile aynı eşikler.
function Measure-Ink([byte[]]$px, [int]$W, [int]$H, [double]$nx, [double]$ny, [double]$nw, [double]$nh) {
    $x0 = [Math]::Max(0, [Math]::Min($W - 1, [int][Math]::Floor($nx * $W)))
    $x1 = [Math]::Max($x0 + 1, [Math]::Min($W, [int][Math]::Floor(($nx + $nw) * $W)))
    $y0 = [Math]::Max(0, [Math]::Min($H - 1, [int][Math]::Floor($ny * $H)))
    $y1 = [Math]::Max($y0 + 1, [Math]::Min($H, [int][Math]::Floor(($ny + $nh) * $H)))
    $sx = [Math]::Max(1, [int][Math]::Floor(($x1 - $x0) / 260))
    $sy = [Math]::Max(1, [int][Math]::Floor(($y1 - $y0) / 160))
    $total = 0; $dark = 0; $colored = 0
    for ($py = $y0; $py -lt $y1; $py += $sy) {
        $row = $py * $W * 4
        for ($p = $x0; $p -lt $x1; $p += $sx) {
            $i = $row + $p * 4
            $white = 255 - [int]$px[$i + 3]        # saydam alanı beyaz zemin say
            $b = [int]$px[$i] + $white
            $g = [int]$px[$i + 1] + $white
            $r = [int]$px[$i + 2] + $white
            $maxC = [Math]::Max($r, [Math]::Max($g, $b))
            $minC = [Math]::Min($r, [Math]::Min($g, $b))
            $avg = [Math]::Floor(($r + $g + $b) / 3)
            if (($maxC - $minC) -gt 32 -and $avg -lt 238) { $colored++ }
            elseif ($r -lt 145 -and $g -lt 145 -and $b -lt 145) { $dark++ }
            $total++
        }
    }
    if ($total -eq 0) { return @{ Dark = 0.0; Color = 0.0 } }
    return @{ Dark = $dark / $total; Color = $colored / $total }
}

# Onay alanları: etiketin hemen altındaki bölgede mürekkep var mı? (Swift aracıyla aynı mantık)
function Get-ApprovalHints($lines, [byte[]]$px, [int]$W, [int]$H) {
    $hints = [ordered]@{
        studentApprovalDetected = $false; studentApprovalFilled = $false
        advisorApprovalDetected = $false; advisorApprovalFilled = $false
        employerSectionDetected = $false; employerHasSignature = $false; employerHasStamp = $false
        bottomColorInkRatio = 0.0
    }
    $bottom = Measure-Ink $px $W $H 0.02 0.55 0.96 0.43
    $hints.bottomColorInkRatio = [double]$bottom.Color

    foreach ($line in $lines) {
        $folded = ConvertTo-Folded $line.text
        $boxTop = [Math]::Min(0.95, $line.y + $line.h + 0.004)
        $boxX = [Math]::Max(0.0, $line.x - 0.03)
        $boxW = [Math]::Min(1.0 - $boxX, [Math]::Max($line.w + 0.06, 0.28))
        $boxH = [Math]::Min(1.0 - $boxTop, 0.085)

        if ($folded.Contains('ogrenci onay') -or $folded.Contains('ogrenci imza')) {
            $hints.studentApprovalDetected = $true
            if ($boxH -gt 0.015) {
                $ink = Measure-Ink $px $W $H $boxX $boxTop $boxW $boxH
                if ($ink.Dark -gt 0.028 -or $ink.Color -gt 0.008) { $hints.studentApprovalFilled = $true }
            }
        }
        elseif ($folded.Contains('staj danismani') -or $folded.Contains('danisman onay') -or $folded.Contains('komisyon onay')) {
            $hints.advisorApprovalDetected = $true
            if ($boxH -gt 0.015) {
                $ink = Measure-Ink $px $W $H $boxX $boxTop $boxW $boxH
                if ($ink.Dark -gt 0.028 -or $ink.Color -gt 0.008) { $hints.advisorApprovalFilled = $true }
            }
        }
        elseif ($folded.Contains('isveren') -or $folded.Contains('onaylayan yetkili') -or $folded.Contains('kase') -or $folded.Contains('firma onay')) {
            $hints.employerSectionDetected = $true
            if ($boxH -gt 0.015) {
                $ink = Measure-Ink $px $W $H $boxX $boxTop $boxW $boxH
                if ($ink.Color -gt 0.006) { $hints.employerHasStamp = $true }
                if ($ink.Dark -gt 0.018 -or $ink.Color -gt 0.006) { $hints.employerHasSignature = $true }
            }
        }
    }
    if ($hints.bottomColorInkRatio -gt 0.004 -and -not $hints.employerHasStamp) { $hints.employerHasStamp = $true }
    return $hints
}

# Windows OCR bir satırı sayfa boyunca birleştirebilir ("Adı Soyadı   Ayşe Nur Yılmaz").
# Apple Vision gibi davranması için kelimeler arasındaki büyük boşluklarda satırı böleriz;
# böylece etiket ve değer ayrı hücreler olarak ayrıştırılır.
# $words: @{ Text; X; Y; W; H } (piksel) listesi.
function Split-LineByGaps($words, [int]$W, [int]$H) {
    $out = New-Object System.Collections.ArrayList
    $current = New-Object System.Collections.ArrayList
    $prevRight = $null
    foreach ($wd in $words) {
        # Uygulamanın satır birleştirme eşiğiyle aynı: sayfa genişliğinin %3.5'i (Core/Ocr.cs CellGap)
        $gapLimit = [Math]::Max(0.035 * $W, 1.3 * [double]$wd.H)
        if ($null -ne $prevRight -and ($wd.X - $prevRight) -gt $gapLimit -and $current.Count -gt 0) {
            [void]$out.Add((New-LineObject $current $W $H))
            $current = New-Object System.Collections.ArrayList
        }
        [void]$current.Add($wd)
        $prevRight = $wd.X + $wd.W
    }
    if ($current.Count -gt 0) { [void]$out.Add((New-LineObject $current $W $H)) }
    return , $out
}

function New-LineObject($words, [int]$W, [int]$H) {
    $minX = [double]::MaxValue; $minY = [double]::MaxValue; $maxX = 0.0; $maxY = 0.0
    $texts = New-Object System.Collections.ArrayList
    foreach ($wd in $words) {
        $minX = [Math]::Min($minX, $wd.X); $minY = [Math]::Min($minY, $wd.Y)
        $maxX = [Math]::Max($maxX, $wd.X + $wd.W); $maxY = [Math]::Max($maxY, $wd.Y + $wd.H)
        [void]$texts.Add($wd.Text)
    }
    return [ordered]@{
        text = ($texts -join ' ')
        x = $minX / $W; y = $minY / $H; w = ($maxX - $minX) / $W; h = ($maxY - $minY) / $H
        confidence = 0.9
    }
}

function Sort-Lines($lines) {
    # Swift aracındaki sıralama: önce satır (y, 0.010 tolerans), sonra x
    $list = New-Object 'System.Collections.Generic.List[object]'
    foreach ($l in $lines) { $list.Add($l) }
    $list.Sort([Comparison[object]] {
        param($a, $b)
        if ([Math]::Abs($a.y - $b.y) -gt 0.010) { return $a.y.CompareTo($b.y) }
        return $a.x.CompareTo($b.x)
    })
    return , $list.ToArray()
}

# Testlerde fonksiyonları yüklemek için: . ./ocr_windows.ps1 -Path __lib__
if ($Path -eq '__lib__') { return }

# ---------------------------------------------------------------------------
# Windows OCR (WinRT) - yalnızca Windows PowerShell 5.1'de çalışır
# ---------------------------------------------------------------------------
if ($PSVersionTable.PSEdition -eq 'Core') {
    Write-Failure 'Windows OCR aracı Windows PowerShell 5.1 (powershell.exe) ile çalıştırılmalıdır.'
    exit 1
}

try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
    $null = [Windows.Storage.FileAccessMode, Windows.Storage, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapTransform, Windows.Graphics, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.PixelDataProvider, Windows.Graphics, ContentType = WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Globalization.Language, Windows.Foundation, ContentType = WindowsRuntime]
}
catch {
    Write-Failure ("Windows OCR bileşenleri yüklenemedi (Windows 10/11 gerekir): " + $_.Exception.Message)
    exit 1
}

$script:AsTaskOp = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
$script:AsTaskAction = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' } | Select-Object -First 1

function Wait-Op($operation, [Type]$resultType) {
    $task = $script:AsTaskOp.MakeGenericMethod($resultType).Invoke($null, @($operation))
    $null = $task.Wait(-1)
    return $task.Result
}
function Wait-Action($action) {
    $task = $script:AsTaskAction.Invoke($null, @($action))
    $null = $task.Wait(-1)
}

function Get-OcrEngine {
    foreach ($tag in @('tr-TR', 'tr')) {
        $lang = New-Object Windows.Globalization.Language($tag)
        if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($lang)) {
            $script:EngineName = 'Windows OCR (Türkçe)'
            return [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
        }
    }
    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if ($null -ne $engine) { $script:EngineName = 'Windows OCR (' + $engine.RecognizerLanguage.LanguageTag + ')' }
    return $engine
}

# Bir BitmapDecoder'dan sayfayı okur: OCR satırları + onay ipuçları
function Read-Page($decoder, $engine, [int]$pageNumber) {
    $transform = New-Object Windows.Graphics.Imaging.BitmapTransform
    $maxDim = [double][Windows.Media.Ocr.OcrEngine]::MaxImageDimension
    $srcW = [double]$decoder.OrientedPixelWidth; $srcH = [double]$decoder.OrientedPixelHeight
    $scale = [Math]::Min(1.0, $maxDim / [Math]::Max($srcW, $srcH))
    if ($scale -lt 1.0) {
        # Ölçek yönlendirmeden önceki boyutlara uygulanır
        $transform.ScaledWidth = [uint32][Math]::Floor($decoder.PixelWidth * $scale)
        $transform.ScaledHeight = [uint32][Math]::Floor($decoder.PixelHeight * $scale)
    }
    $fmt = [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8
    $alpha = [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied
    $exif = [Windows.Graphics.Imaging.ExifOrientationMode]::RespectExifOrientation
    $cm = [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage

    $bitmap = Wait-Op ($decoder.GetSoftwareBitmapAsync($fmt, $alpha, $transform, $exif, $cm)) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $provider = Wait-Op ($decoder.GetPixelDataAsync($fmt, $alpha, $transform, $exif, $cm)) ([Windows.Graphics.Imaging.PixelDataProvider])
    [byte[]]$pixels = $provider.DetachPixelData()
    $W = [int]$bitmap.PixelWidth; $H = [int]$bitmap.PixelHeight

    $result = Wait-Op ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
    $lines = New-Object System.Collections.ArrayList
    foreach ($ocrLine in $result.Lines) {
        $words = New-Object System.Collections.ArrayList
        foreach ($word in $ocrLine.Words) {
            $r = $word.BoundingRect
            [void]$words.Add(@{ Text = $word.Text; X = [double]$r.X; Y = [double]$r.Y; W = [double]$r.Width; H = [double]$r.Height })
        }
        foreach ($part in (Split-LineByGaps $words $W $H)) { [void]$lines.Add($part) }
    }
    $sorted = Sort-Lines $lines
    $hints = Get-ApprovalHints $sorted $pixels $W $H
    return [ordered]@{ page = $pageNumber; lines = @($sorted); approvalHints = $hints }
}

# ---------------------------------------------------------------------------
# Ana akış
# ---------------------------------------------------------------------------
if ($Version -or $Path -eq '/version') {
    $engine = Get-OcrEngine
    Write-Result ([ordered]@{ ok = ($null -ne $engine); engine = $script:EngineName; pageCount = 0; fullText = ''; pages = @(); error = $null })
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
    Write-Failure 'Dosya yolu verilmedi veya dosya bulunamadı.'
    exit 1
}

try {
    $engine = Get-OcrEngine
    if ($null -eq $engine) {
        Write-Failure 'Windows OCR motoru oluşturulamadı (Ayarlar > Saat ve dil > Dil bölümünden bir OCR dil paketi gerekir).'
        exit 1
    }

    if ([string]::IsNullOrWhiteSpace($Ext)) { $Ext = [IO.Path]::GetExtension($Path) }
    $Ext = $Ext.Trim().TrimStart('.').ToLowerInvariant()
    $fullPath = (Resolve-Path -LiteralPath $Path).ProviderPath
    $file = Wait-Op ([Windows.Storage.StorageFile]::GetFileFromPathAsync($fullPath)) ([Windows.Storage.StorageFile])

    $pages = New-Object System.Collections.ArrayList
    if ($Ext -eq 'pdf') {
        $null = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType = WindowsRuntime]
        $null = [Windows.Data.Pdf.PdfPageRenderOptions, Windows.Data.Pdf, ContentType = WindowsRuntime]
        $pdf = Wait-Op ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
        for ($i = 0; $i -lt $pdf.PageCount; $i++) {
            $page = $pdf.GetPage([uint32]$i)
            $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
            $opts.DestinationWidth = [uint32][Math]::Floor($page.Size.Width * 2.0)   # Mac aracı gibi 2x
            $stream = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
            Wait-Action ($page.RenderToStreamAsync($stream, $opts))
            $stream.Seek(0)
            $decoder = Wait-Op ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            [void]$pages.Add((Read-Page $decoder $engine ($i + 1)))
            $page.Dispose()
        }
    }
    else {
        $stream = Wait-Op ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
        $decoder = Wait-Op ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        [void]$pages.Add((Read-Page $decoder $engine 1))
    }

    $pageTexts = foreach ($p in $pages) { ($p.lines | ForEach-Object { $_.text }) -join "`n" }
    Write-Result ([ordered]@{
        ok = $true; engine = $script:EngineName; pageCount = $pages.Count
        fullText = (@($pageTexts) -join "`n`n"); pages = @($pages); error = $null
    })
    exit 0
}
catch {
    Write-Failure ('Windows OCR hatası: ' + $_.Exception.Message)
    exit 1
}
