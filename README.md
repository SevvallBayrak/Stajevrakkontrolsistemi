# Staj Evrak Doğrulama ve Yönetim Sistemi — Final Sürümü (C#)

Programlama Laboratuvarı III · 2026-2027 Güz · Ek-16 belgesini yükleme, OCR/HTR ile okuma, Bölüm 6 kurallarına göre doğrulama, **Hocaya Gönder** akışı, otomatik **Google Form** kaydı ve otomatik **Ek-17** üretimi.

**Teknoloji:** C# · ASP.NET Core MVC (.NET 10) · Entity Framework Core + SQLite · DocumentFormat.OpenXml (Word/Excel Ek-16 & Ek-17) · PdfPig (PDF) · Apple Vision OCR/HTR (`Tools/ocr_tool`)

## Kurulum ve Çalıştırma (Mac)

1. `.NET 10 SDK` kurulu olmalıdır (`dotnet --version` → `10.x.x`).
2. macOS yerel OCR aracı (`Tools/ocr_tool`) derlenmiş olmalıdır (yeniden derlemek için `swiftc -O Tools/ocr_tool.swift -o Tools/ocr_tool`).
3. Proje klasörüne girip çalıştırın:
   ```bash
   cd ~/Desktop/Stajevrakkontrolsistemi
   dotnet run
   ```
4. Tarayıcıda **http://localhost:5080** adresini açın.

İlk çalıştırmada veritabanı (`App_Data/staj.db`) migration'lar (`IlkKurulum`, `FinalOzellikleri`) ile otomatik oluşturulur ve varsayılan admin hesabı eklenir:

| Rol   | Kullanıcı adı | Şifre       |
|-------|---------------|-------------|
| Admin | `admin`       | `Admin123!` |

## Windows'ta Çalıştırma

1. `.NET 10 SDK` kurulu olmalıdır (`dotnet --version` → `10.x.x`).
2. Proje klasöründe `dotnet run`, ardından **http://localhost:5080**.
3. OCR için ek kurulum gerekmez: Windows'ta `Tools/ocr_windows.ps1` betiği, Windows'un yerleşik OCR motorunu (`Windows.Media.Ocr`) Windows PowerShell 5.1 üzerinden kullanır ve macOS aracıyla aynı JSON çıktısını (satırlar + imza/kaşe analizi) üretir. Görüntüler (EXIF yönü dahil) ve taranmış PDF'ler okunur.
4. Türkçe karakterlerin doğru okunması için Türkçe OCR dil paketi önerilir (yönetici PowerShell):
   ```powershell
   Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*tr-TR*'
   Add-WindowsCapability -Online -Name 'Language.OCR~~~tr-TR~0.0.1.0'
   ```
   Paket yoksa sistem dilinin OCR'ı kullanılır; karşılaştırmalar Türkçe karakterleri sadeleştirerek yapıldığı için çoğu alan yine eşleşir.
5. Betiği tek başına denemek için:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File Tools\ocr_windows.ps1 --version
   powershell -NoProfile -ExecutionPolicy Bypass -File Tools\ocr_windows.ps1 C:\yol\Ek16.png .png
   ```

OCR sağlayıcı sırası (`Core/Ocr.cs → OcrService`): Harici OCR API → Apple Vision (macOS) → Windows OCR → Tesseract. Çalışan ilk sağlayıcı kullanılır.

## Tamamlanan Final Özellikleri

- **OCR / El Yazısı Tanıma (Bölüm 4.5):**
  - `Tools/ocr_tool.swift` (Apple Vision `VNRecognizeTextRequest`, `tr-TR` + pixel tabanlı renkli kaşe / koyu imza analizi) ile `.png`, `.jpg`, `.jpeg` ve taranmış `.pdf` dosyaları otomatik okunur.
  - `OcrProviderBase` → `AppleVisionOcrProvider`, `WindowsOcrProvider`, `ExternalOcrApiProvider`, `TesseractOcrProvider` soyutlama/çok biçimlilik yapısı ve `GET /api/ocr/status`, `POST /api/ocr/analyze` JSON API'si (`Controllers/OcrApiController.cs`).
- **Bölüm 6 Doğrulama Kuralları (`Core/ValidationRules.cs`):**
  - **6.1:** Adres sırası (`Mahalle → Cadde/Sokak → Bina No → Daire No → İlçe/İl`), telefon (`+90 xxx xxx xx xx`), e-posta + telefon zorunluluğu, faks opsiyonel.
  - **6.2:** Uyruğa göre T.C. Kimlik algoritma kontrolü veya `99...` ile başlayan 11 haneli Yabancı Kimlik kontrolü.
  - **6.3:** Ardışık öğretim yılı ve yarıyıl tutarlılığı, staj başlangıcından en az 30 gün önce teslim (uygun değilse önerilen tarih), resmi tatiller çıkarılmış staj gün sayısı kontrolü.
  - **6.4:** Öğrenci onay ve staj danışmanı onay kısımlarının boş olması; işveren kısmının kaşe + imza dahil dolu olması kontrolü.
  - **6.5:** Mühendis sayısı en az 1; 5'in altındaysa arayüzde canlı uyarı kutusu ve mezun olduğu bölüm zorunluluğu.
- **"Hocaya Gönder" Kapsam Kapısı:**
  - Ek-16 belgesi, manuel girilen form, veri seti ve Bölüm 6 kuralları tamamen uyumlu olmadan (`Ready == true` ve `ONAYLANDI`) **Hocaya Gönder** butonu pasif kalır; uyuşmazlık varsa başvuru admin paneline düşmez.
  - Öğrenci **"Hocaya Gönder"** dediğinde başvuru admin paneline (`Başvurular`) düşer.
- **Google Form Otomatik Kayıt (Bölüm 4.6 · `Core/GoogleFormService.cs`):**
  - Admin başvuruyu `Tamamlandı` yaptığında `FB_PUBLIC_LOAD_DATA_` ayrıştırılarak form alanları otomatik doldurulup gönderilir; oturum gerektiren formlarda tek tıkla ön-doldurulmuş URL (`?usp=pp_url&entry...`) hazırlanır.
- **Otomatik Ek-17 Üretimi (Bölüm 4.7 · `Core/Ek17Generator.cs`):**
  - Admin panelindeki `Tamamlandı` sekmesinden toplu/seçili veya detay sayfasından tekil olarak **Ek-17 (.docx)** ve **Ek-17 (.xlsx)** üretilir.
- **Admin Raporlar & Gelişmiş Filtreleme (`AdminController.Reports`):**
  - Öğretim yılı, yarıyıl, belge formatı, rapor/OCR/Google Form durumu filtreleri, istatistik grafikleri ve CSV dışa aktarım.
