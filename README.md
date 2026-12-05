# MyScan

A Vibe-coded Windows app for the Fujitsu ScanSnap S1300i that replaces ScanSnap's own software. It drives the scanner directly over USB, cleans up each page, adds a searchable OCR text layer, and saves one compact PDF per batch. Receipts also get their merchant, branch/location, date, amounts and category extracted into the PDF's metadata and file name.

## Usage

1. ScanSnap Manager/Home talks to the same device and can make scans fail. If any of its programs or its WIA restart service is running, MyScan offers to close them at startup and before each scan. Stopping the service needs administrator permission.
2. Load paper and press **Scan**, either in the app or on the scanner itself.
3. Choose a document type:
   - **Receipt**: front side only, grayscale, with receipt data extracted. Saved as `Documents\MyScan\receipts\<Merchant>_<yyyy-MM-dd>.pdf`. The merchant is the business name alone; the branch or location goes in the PDF's metadata, not the file name.
   - **Document**: duplex, auto color, with blank backs skipped. Saved as `Documents\MyScan\documents\Scan_<timestamp>.pdf`.
   - **Photo**: front side only, 600 dpi color, with no cropping, OCR or other processing. Each photo is saved as its own lossless PNG, ready for your own editing: `Documents\MyScan\photos\Scan_<timestamp>.png`, or `Scan_<timestamp>_001.png` and so on when a batch has several sheets.
4. Options: **Straighten & crop** and **OCR text layer** (not for photos), and **Reduce bleed-through** (documents only).

Settings and the window size are remembered in `%LOCALAPPDATA%\MyScan\settings.json`.

## How it works

| Stage | Code | What it does |
|---|---|---|
| Scanner | [Scanner/](Scanner/) | Talks to the S1300i through Windows' built-in `usbscan.sys` (no vendor driver). The protocol, calibration and constants are ported from the SANE `epjitsu` backend. A watcher polls the hardware Scan button while the app is idle. |
| Pipeline | [ScanJob.cs](ScanJob.cs) | Feeds sheets until the feeder is empty. Sheet N is processed in the background while sheet N+1 scans. The PDF is written to a `.partial` file and renamed only when the scan finishes, so a cancelled scan leaves nothing behind. |
| Cleanup | [Imaging/PageCleanup.cs](Imaging/PageCleanup.cs), [BleedThrough.cs](Imaging/BleedThrough.cs) | Finds the paper against the gray backing, deskews and crops it in one resample, then applies auto levels. Bleed-through reduction flattens the background and whitens faint grays. |
| Color | [Imaging/AutoColor.cs](Imaging/AutoColor.cs) | Picks color (JPEG), 4-bit gray, or 2-bit gray for each page. Faded receipt print is kept at 4-bit. |
| OCR | [Imaging/PageOcr.cs](Imaging/PageOcr.cs) | PaddleOCR PP-OCRv5 through [RapidOcrNet](https://www.nuget.org/packages/RapidOcrNet) (ONNX Runtime). It runs in overlapping strips at full resolution so long receipts stay readable. |
| PDF | [Imaging/PdfWriter.cs](Imaging/PdfWriter.cs) | A minimal streaming writer: one image per page with an invisible, searchable text layer. |
| Receipts | [Receipts/](Receipts/) | Pattern rules read dates, amounts and card digits from the OCR text. A local vision model reads the page image, which lets it see handwritten tips and checkmarks. The results are cross-checked (subtotal + tax = total, and the model's numbers must appear in the OCR text), and anything inconsistent is flagged "needs review". Pages from one transaction, such as an itemized bill and a signed slip, are merged. Results go into the PDF's Title, Subject, Keywords and custom fields, plus a `ReceiptData` JSON entry. |

### Receipt vision model

The vision model runs on the bundled llama.cpp server ([llama/](llama/), an upstream CUDA build; see [llama/VERSION.txt](llama/VERSION.txt)). The server starts on the first receipt and stays loaded until MyScan exits. It puts as much of the model on the GPU as fits and keeps the rest in system RAM, which is slower. It runs in a Windows job object, so it is killed even if MyScan crashes.

The model files (GGUF weights plus the vision projector) come from `%LOCALAPPDATA%\MyScan\models` or Ollama's model store. If they are missing, they download from Hugging Face in the background, with resume and SHA-256 checks. The default model is `qwen3.6:27b` at 3 bits (a 12.9 GB download, sized for a 16 GB GPU). `bonsai-2.5:27b` (8.3 GB, a little faster but weaker on Korean and Japanese) and `qwen3.5:9b` (6.6 GB) are also available. If no model is available yet, receipts use the OCR rules alone.

Korean, Japanese and Chinese receipts: when the vision model reports KRW, JPY, CNY, TWD or HKD, the page is read again with that script's PP-OCRv5 recognition model (Korean 13 MB, Chinese/Japanese 17 MB). The model downloads on first use into `%LOCALAPPDATA%\MyScan\models\ocr` and is checked against its SHA-256. The rest of the batch starts with that language, so a stack of receipts from one trip is only read twice on its first page.

## Build

Requires the .NET 8 SDK on Windows x64.

The llama.cpp server binaries aren't in the repo. To get them:

1. From the [llama.cpp b12892 release](https://github.com/ggml-org/llama.cpp/releases/tag/b12892), download `llama-b12892-bin-win-cuda-13.5-x64.zip` and `cudart-llama-bin-win-cuda-13.5-x64.zip`.
2. Extract `llama-server.exe`, the DLLs it loads (including `libomp.dll`) and the three CUDA runtime DLLs into [llama/](llama/), next to `VERSION.txt`. [VERSION.txt](llama/VERSION.txt) lists the exact files.

This needs an NVIDIA driver new enough for CUDA 13.5, but not the CUDA Toolkit. For other GPUs, use the `-bin-win-vulkan-x64.zip` build instead. Don't mix the two: llama-server loads every `ggml-*.dll` in the folder. Any llama.cpp from b11556 on works; older builds load the `bonsai-2.5:27b` model but produce garbage. Without the binaries, the app still builds and runs, but receipts use the OCR rules alone.

```
dotnet build
dotnet publish -c Release -r win-x64 -p:PublishSingleFile=true
```

The single-file publish bundles the OCR models into the executable. The `llama\` folder is copied next to it.

## License

Copyright (C) 2026 Mike Yoon

MyScan is free software. You can redistribute and modify it under the terms of the [GNU General Public License](LICENSE), version 3 or (at your option) any later version. The scanner protocol and calibration code in [Scanner/](Scanner/) is ported from the SANE `epjitsu` backend (m. allan noah et al.), which is licensed GPL-2.0-or-later and so can be used under GPL v3.

MyScan is distributed without any warranty. See the license for details.
