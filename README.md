# MyScan

A Vibe-coded Windows app for the Fujitsu ScanSnap S1300i that replaces ScanSnap's own software. It drives the scanner directly over USB, cleans up each page, adds a searchable OCR text layer, and saves one compact PDF per batch. Receipts also get their merchant, branch/location, date, amounts and category extracted into the PDF's metadata and file name.

## Usage

1. ScanSnap Manager/Home talks to the same device and can make scans fail. If any of its programs or its WIA restart service is running, MyScan offers to close them at startup and before each scan. Stopping the service needs administrator permission.
2. Load paper and press **Scan**, either in the app or on the scanner itself.
3. Choose a document type:
   - **Receipt**: front side only, grayscale, with receipt data extracted. Saved as `Documents\MyScan\receipts\<Merchant>_<yyyy-MM-dd>.pdf`. The merchant is the business name alone; the branch or location goes in the PDF's metadata, not the file name.
   - **Document**: duplex, auto color, with blank backs skipped. Saved as `Documents\MyScan\documents\Scan_<timestamp>.pdf`.
   - **Photo**: front side only, 600 dpi color, with no cropping, OCR or other processing beyond the scanner color correction. Each photo is saved as its own lossless PNG, ready for your own editing: `Documents\MyScan\photos\Scan_<timestamp>.png`, or `Scan_<timestamp>_001.png` and so on when a batch has several sheets.
4. Choose the processing: **Straighten & crop** and **OCR text layer** (not for photos), and **Reduce bleed-through** (documents only).
5. To save somewhere other than `Documents\MyScan`, press **Options** and pick an output folder. The `receipts`, `documents` and `photos` folders are created inside it. Scans you already have aren't moved.

After a scan, click the **Saved** link to open the file, or right-click it for **Open**, **Reveal in File Explorer** and **Properties**.

Settings and the window size are remembered in `%LOCALAPPDATA%\MyScan\settings.json`. To retune the scanner color correction, add `"ColorGains": { "Red": 1.123, "Green": 1.035, "Blue": 1.0 }` there with your own values. A color you leave out keeps its default, and 1 for all three turns the correction off. If MyScan can't read the file, it starts with default settings and keeps a copy of yours as `settings.json.bak`. Each page's log line shows its paper color and cast, which should be near 0% for white paper.

## How it works

| Stage | Code | What it does |
|---|---|---|
| Scanner | [Scanner/](Scanner/) | Talks to the S1300i through Windows' built-in `usbscan.sys` (no vendor driver). The protocol, calibration and constants are ported from the SANE `epjitsu` backend. A watcher polls the hardware Scan button while the app is idle. |
| Pipeline | [ScanBatch.cs](ScanBatch.cs) | Feeds sheets until the feeder is empty. Sheet N is processed in the background while sheet N+1 scans. Files are `.partial` until the whole batch is done, so a cancelled scan, a paper jam or any other error leaves nothing behind. |
| Cleanup | [Imaging/ColorBalance.cs](Imaging/ColorBalance.cs), [PageCleanup.cs](Imaging/PageCleanup.cs), [BleedThrough.cs](Imaging/BleedThrough.cs) | Fixed per-channel gains remove the scanner's color cast (red reads about 11% low on white paper), so colored paper keeps its color. Then it finds the paper against the gray backing, deskews and crops it in one resample, then applies auto levels. Bleed-through reduction flattens the background and whitens faint grays. |
| Color | [Imaging/AutoColor.cs](Imaging/AutoColor.cs) | Picks color (JPEG), 4-bit gray, or 2-bit gray for each page. Faded receipt print is kept at 4-bit. |
| OCR | [Imaging/PageOcr.cs](Imaging/PageOcr.cs) | PaddleOCR PP-OCRv5 through [RapidOcrNet](https://www.nuget.org/packages/RapidOcrNet) (ONNX Runtime). It runs in overlapping strips at full resolution so long receipts stay readable. |
| PDF | [Imaging/PdfWriter.cs](Imaging/PdfWriter.cs) | A minimal streaming writer: one image per page with an invisible, searchable text layer. |
| Receipts | [Receipts/](Receipts/) | Pattern rules read dates, amounts and card digits from the OCR text. A local vision model reads the page image, which lets it see handwritten tips and checkmarks. The results are cross-checked (subtotal + tax = total, and the model's numbers must appear in the OCR text), and anything inconsistent or unconfirmed is flagged "needs review". Pages from one transaction, such as an itemized bill and a signed slip, are merged. Results go into the PDF's Title, Subject, Keywords and custom fields, plus a `ReceiptData` JSON entry. |

### Receipt vision model

The vision model runs on a llama.cpp server ([LlamaRuntime.cs](Receipts/LlamaRuntime.cs)). The first time MyScan starts, it offers to download llama.cpp v1.1.1 into `%LOCALAPPDATA%\MyScan\llama`, shows the download's progress, and checks it against its SHA-256. If you decline or cancel, receipts are read with the OCR rules alone until the next start, when MyScan asks again and resumes a cancelled download. If the NVIDIA driver supports CUDA 13, it gets the CUDA build, including NVIDIA's runtime DLLs (661 MB; no CUDA Toolkit needed). Otherwise it gets the Vulkan build (39 MB), which runs on AMD, Intel and older NVIDIA drivers. To choose a build yourself, set `"LlamaBackend"` to `"Cuda"` or `"Vulkan"` in `settings.json`. To use your own llama.cpp build instead, put `llama-server.exe` and its DLLs in a `llama\` folder next to `MyScan.exe`.

The server starts loading as soon as the first receipt is fed and stays loaded until MyScan exits. It puts as much of the model on the GPU as fits and keeps the rest in system RAM, which is slower. It runs in a Windows job object, so it is killed even if MyScan crashes. It only listens on this PC, and requests need a random key that MyScan makes each time it starts.

The model files (GGUF weights plus the vision projector) come from `%LOCALAPPDATA%\MyScan\models` or Ollama's model store. If they are missing, they download from Hugging Face in the background, with resume and SHA-256 checks. The default model is `qwen3.6:27b` at 3 bits (a 12.9 GB download, sized for a 16 GB GPU). `bonsai-2.5:27b` (8.3 GB, a little faster but weaker on Korean and Japanese) and `qwen3.5:9b` (6.6 GB) are also available: set `"VisionModel"` to one of those names in `settings.json`. If no model is available yet, receipts use the OCR rules alone.

Korean, Japanese and Chinese receipts: when the vision model reports KRW, JPY, CNY, TWD or HKD, the page is read again with that script's PP-OCRv5 recognition model (Korean 13 MB, Chinese/Japanese 17 MB). The model downloads on first use into `%LOCALAPPDATA%\MyScan\models\ocr` and is checked against its SHA-256. The rest of the batch starts with that language, so a stack of receipts from one trip is only read twice on its first page.

## Build

Requires the .NET 10 SDK on Windows x64.

```
dotnet build
dotnet publish -c Release -r win-x64 -p:PublishSingleFile=true
```

The single-file publish is a self-contained `MyScan.exe` (about 74 MB) with the .NET runtime and the OCR models inside. It unpacks to `%TEMP%\.net\MyScan` (about 150 MB) the first time it runs, and deletes the folders that older versions left there. llama.cpp and the vision models aren't bundled; MyScan downloads them when it first needs them.

To move to a newer llama.cpp, update `Build` and the zip SHA-256s in [LlamaRuntime.cs](Receipts/LlamaRuntime.cs) from the GitHub release's asset digests. For upstream releases such as v1.1.1, the binaries are attached to the build tag that the release's `nightly-tag.txt` names (b12977). Any build from b11556 on runs `bonsai-2.5:27b`; older builds load it but produce garbage.

## License

Copyright (C) 2026 Mike Yoon

MyScan is free software. You can redistribute and modify it under the terms of the [GNU General Public License](LICENSE), version 3 or (at your option) any later version. The scanner protocol and calibration code in [Scanner/](Scanner/) is ported from the SANE `epjitsu` backend (m. allan noah et al.), which is licensed GPL-2.0-or-later and so can be used under GPL v3.

MyScan is distributed without any warranty. See the license for details.
