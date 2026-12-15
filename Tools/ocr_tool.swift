import Foundation
import Vision
import AppKit
import PDFKit
import ImageIO
import CoreGraphics

struct OcrLineOut: Encodable {
    let text: String
    let x: Double
    let y: Double
    let w: Double
    let h: Double
    let confidence: Float
}

struct ApprovalHintsOut: Encodable {
    var studentApprovalDetected: Bool = false
    var studentApprovalFilled: Bool = false
    var advisorApprovalDetected: Bool = false
    var advisorApprovalFilled: Bool = false
    var employerSectionDetected: Bool = false
    var employerHasSignature: Bool = false
    var employerHasStamp: Bool = false
    var bottomColorInkRatio: Double = 0
}

struct PageOut: Encodable {
    let page: Int
    let lines: [OcrLineOut]
    let approvalHints: ApprovalHintsOut
}

struct ToolOutput: Encodable {
    let ok: Bool
    let engine: String
    let pageCount: Int
    let fullText: String
    let pages: [PageOut]
    let error: String?
}

func foldTurkish(_ input: String) -> String {
    let map: [Character: Character] = [
        "ı": "i", "İ": "i", "I": "i",
        "ğ": "g", "Ğ": "g",
        "ü": "u", "Ü": "u",
        "ş": "s", "Ş": "s",
        "ö": "o", "Ö": "o",
        "ç": "c", "Ç": "c",
        "â": "a", "Â": "a",
        "î": "i", "Î": "i",
        "û": "u", "Û": "u"
    ]
    var out = ""
    out.reserveCapacity(input.count)
    for ch in input.lowercased() {
        if let mapped = map[ch] {
            out.append(mapped)
        } else {
            out.append(ch)
        }
    }
    return out
}

func renderBitmap(from cgImage: CGImage) -> (bytes: [UInt8], width: Int, height: Int)? {
    let width = cgImage.width
    let height = cgImage.height
    if width <= 0 || height <= 0 { return nil }
    var buffer = [UInt8](repeating: 255, count: width * height * 4)
    let colorSpace = CGColorSpaceCreateDeviceRGB()
    let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue
    guard let ctx = CGContext(
        data: &buffer,
        width: width,
        height: height,
        bitsPerComponent: 8,
        bytesPerRow: width * 4,
        space: colorSpace,
        bitmapInfo: bitmapInfo
    ) else {
        return nil
    }
    ctx.setFillColor(red: 1, green: 1, blue: 1, alpha: 1)
    ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
    ctx.draw(cgImage, in: CGRect(x: 0, y: 0, width: width, height: height))
    return (buffer, width, height)
}

func measureInkRatios(
    bitmap: (bytes: [UInt8], width: Int, height: Int),
    normX: Double,
    normYTop: Double,
    normW: Double,
    normH: Double
) -> (darkRatio: Double, colorRatio: Double) {
    let x0 = max(0, min(bitmap.width - 1, Int(normX * Double(bitmap.width))))
    let x1 = max(x0 + 1, min(bitmap.width, Int((normX + normW) * Double(bitmap.width))))
    let y0 = max(0, min(bitmap.height - 1, Int(normYTop * Double(bitmap.height))))
    let y1 = max(y0 + 1, min(bitmap.height, Int((normYTop + normH) * Double(bitmap.height))))

    var total = 0
    var dark = 0
    var colored = 0

    let strideX = max(1, (x1 - x0) / 260)
    let strideY = max(1, (y1 - y0) / 160)

    var py = y0
    while py < y1 {
        let rowOffset = py * bitmap.width * 4
        var px = x0
        while px < x1 {
            let idx = rowOffset + px * 4
            let r = Int(bitmap.bytes[idx])
            let g = Int(bitmap.bytes[idx + 1])
            let b = Int(bitmap.bytes[idx + 2])
            let maxC = max(r, max(g, b))
            let minC = min(r, min(g, b))
            let avg = (r + g + b) / 3
            if maxC - minC > 32 && avg < 238 {
                colored += 1
            } else if r < 145 && g < 145 && b < 145 {
                dark += 1
            }
            total += 1
            px += strideX
        }
        py += strideY
    }

    if total == 0 { return (0, 0) }
    return (Double(dark) / Double(total), Double(colored) / Double(total))
}

func recognizePage(cgImage: CGImage, pageNumber: Int) -> PageOut {
    var recognizedLines: [OcrLineOut] = []

    let request = VNRecognizeTextRequest { req, _ in
        guard let observations = req.results as? [VNRecognizedTextObservation] else { return }
        for obs in observations {
            guard let topCandidate = obs.topCandidates(1).first else { continue }
            let box = obs.boundingBox
            let topY = max(0.0, min(1.0, 1.0 - (box.origin.y + box.size.height)))
            recognizedLines.append(OcrLineOut(
                text: topCandidate.string,
                x: Double(box.origin.x),
                y: Double(topY),
                w: Double(box.size.width),
                h: Double(box.size.height),
                confidence: topCandidate.confidence
            ))
        }
    }
    request.usesCPUOnly = true
    request.recognitionLevel = .accurate
    request.usesLanguageCorrection = true
    request.recognitionLanguages = ["tr-TR", "en-US"]
    request.minimumTextHeight = 0.008

    let handler = VNImageRequestHandler(cgImage: cgImage, options: [:])
    try? handler.perform([request])

    recognizedLines.sort {
        if abs($0.y - $1.y) > 0.010 { return $0.y < $1.y }
        return $0.x < $1.x
    }

    var hints = ApprovalHintsOut()
    if let bitmap = renderBitmap(from: cgImage) {
        let bottomInk = measureInkRatios(bitmap: bitmap, normX: 0.02, normYTop: 0.55, normW: 0.96, normH: 0.43)
        hints.bottomColorInkRatio = bottomInk.colorRatio

        for line in recognizedLines {
            let folded = foldTurkish(line.text)
            let boxTop = min(0.95, line.y + line.h + 0.004)
            let boxX = max(0.0, line.x - 0.03)
            let boxW = min(1.0 - boxX, max(line.w + 0.06, 0.28))
            let boxH = min(1.0 - boxTop, 0.085)

            if folded.contains("ogrenci onay") || folded.contains("ogrenci imza") {
                hints.studentApprovalDetected = true
                if boxH > 0.015 {
                    let ink = measureInkRatios(bitmap: bitmap, normX: boxX, normYTop: boxTop, normW: boxW, normH: boxH)
                    if ink.darkRatio > 0.028 || ink.colorRatio > 0.008 {
                        hints.studentApprovalFilled = true
                    }
                }
            } else if folded.contains("staj danismani") || folded.contains("danisman onay") || folded.contains("komisyon onay") {
                hints.advisorApprovalDetected = true
                if boxH > 0.015 {
                    let ink = measureInkRatios(bitmap: bitmap, normX: boxX, normYTop: boxTop, normW: boxW, normH: boxH)
                    if ink.darkRatio > 0.028 || ink.colorRatio > 0.008 {
                        hints.advisorApprovalFilled = true
                    }
                }
            } else if folded.contains("isveren") || folded.contains("onaylayan yetkili") || folded.contains("kase") || folded.contains("firma onay") {
                hints.employerSectionDetected = true
                if boxH > 0.015 {
                    let ink = measureInkRatios(bitmap: bitmap, normX: boxX, normYTop: boxTop, normW: boxW, normH: boxH)
                    if ink.colorRatio > 0.006 {
                        hints.employerHasStamp = true
                    }
                    if ink.darkRatio > 0.018 || ink.colorRatio > 0.006 {
                        hints.employerHasSignature = true
                    }
                }
            }
        }

        if hints.bottomColorInkRatio > 0.004 && !hints.employerHasStamp {
            hints.employerHasStamp = true
        }
    }

    return PageOut(page: pageNumber, lines: recognizedLines, approvalHints: hints)
}

func emit(_ output: ToolOutput) {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.withoutEscapingSlashes]
    if let data = try? encoder.encode(output), let json = String(data: data, encoding: .utf8) {
        print(json)
    } else {
        print("{\"ok\":false,\"engine\":\"Apple Vision (macOS)\",\"pageCount\":0,\"fullText\":\"\",\"pages\":[],\"error\":\"JSON encode error\"}")
    }
}

let args = CommandLine.arguments
if args.contains("--version") {
    emit(ToolOutput(ok: true, engine: "Apple Vision (macOS)", pageCount: 0, fullText: "", pages: [], error: nil))
    exit(0)
}

if args.count < 2 {
    emit(ToolOutput(ok: false, engine: "Apple Vision (macOS)", pageCount: 0, fullText: "", pages: [], error: "Dosya yolu verilmedi"))
    exit(1)
}

let filePath = args[1]
let ext = (args.count >= 3 ? args[2] : URL(fileURLWithPath: filePath).pathExtension).lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
let fileURL = URL(fileURLWithPath: filePath)

var pagesOut: [PageOut] = []

if ext == "pdf" {
    guard let pdf = PDFDocument(url: fileURL) else {
        emit(ToolOutput(ok: false, engine: "Apple Vision (macOS)", pageCount: 0, fullText: "", pages: [], error: "PDF acilamadi"))
        exit(1)
    }
    let count = pdf.pageCount
    for i in 0..<count {
        guard let page = pdf.page(at: i) else { continue }
        let media = page.bounds(for: .mediaBox)
        let scale: CGFloat = 2.0
        let width = max(1, Int(media.width * scale))
        let height = max(1, Int(media.height * scale))
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue
        if let ctx = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4, space: colorSpace, bitmapInfo: bitmapInfo) {
            ctx.setFillColor(red: 1, green: 1, blue: 1, alpha: 1)
            ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
            ctx.saveGState()
            ctx.scaleBy(x: scale, y: scale)
            page.draw(with: .mediaBox, to: ctx)
            ctx.restoreGState()
            if let cgImg = ctx.makeImage() {
                pagesOut.append(recognizePage(cgImage: cgImg, pageNumber: i + 1))
            }
        }
    }
} else {
    guard let src = CGImageSourceCreateWithURL(fileURL as CFURL, nil),
          let cgImg = CGImageSourceCreateImageAtIndex(src, 0, nil) else {
        emit(ToolOutput(ok: false, engine: "Apple Vision (macOS)", pageCount: 0, fullText: "", pages: [], error: "Goruntu acilamadi"))
        exit(1)
    }
    pagesOut.append(recognizePage(cgImage: cgImg, pageNumber: 1))
}

let fullText = pagesOut.map { p in p.lines.map { $0.text }.joined(separator: "\n") }.joined(separator: "\n\n")
emit(ToolOutput(ok: true, engine: "Apple Vision (macOS)", pageCount: pagesOut.count, fullText: fullText, pages: pagesOut, error: nil))
