using System.Text;

namespace MyScan.Scanner;

public sealed class ScannerException(string message) : Exception(message);

/// <summary>A scanned page as packed 24-bit BGR rows (buffer may be larger than Width*Height*3).</summary>
public sealed record ScannedPage(int Width, int Height, int Dpi, byte[] Bgr, bool HitMaxLength);

/// <param name="ScanButton">The Scan button is being pressed.</param>
/// <param name="Sleeping">The scanner is in power-saving sleep (a button press wakes it).</param>
public sealed record HardwareStatus(bool ScanButton, bool Sleeping);

/// <summary>
/// Contrast curve applied in the scanner. Points are on the 0-255 scale of the calibrated signal:
/// values at or below <see cref="BlackPoint"/> become black, at or above <see cref="WhitePoint"/> white.
/// Gamma above 1 darkens mid-tones (bolder text); 1 is linear.
/// Calibrated white lands at ~172-185 depending on channel, so WhitePoint must stay below 172
/// for paper to come out pure white.
/// </summary>
public sealed record ToneCurve(double BlackPoint, double WhitePoint, double Gamma)
{
    public static readonly ToneCurve Linear = new(0, 255, 1.0);
    public static readonly ToneCurve Document = new(BlackPoint: 35, WhitePoint: 160, Gamma: 1.2);
}

/// <summary>
/// Driver for the Fujitsu ScanSnap S1300i over usbscan.sys, front side only, color.
///
/// The protocol, calibration algorithm and constants are ported from the SANE epjitsu
/// backend (sane-backends/backend/epjitsu.c, GPL-2.0+, m. allan noah et al.).
/// Function names in comments refer to that file.
/// </summary>
public sealed class S1300iScanner : IDisposable
{
    private const int RawPages = 2; // raw data interleaves front and back heads

    /// <summary>Longest page we will ask for. The firmware's line counter (1b 43) is 16 bits.</summary>
    public const double MaxPageInches = 200;

    // ---- calibration constants (attach_one, MODEL_S1300i) ----
    private static readonly float[] WhiteFactor = { 1.0f, 0.93f, 0.98f }; // Blue, Red, Green
    private static readonly int[] FineGainTarget = { 185, 150 };          // front, back
    private const int CoarseOffsetTarget = 15;
    private const int CoarseGainMin = 88;
    private const int CoarseGainMax = 92;

    /// <summary>Calibration results, reused for later batches until the scanner is power cycled.</summary>
    private sealed record Calibration(byte[] CoarsePayload, byte[] SendCal);
    private static readonly Dictionary<(int Dpi, bool Usb), Calibration> CalibrationCache = new();

    private readonly UsbScanDevice _dev;
    private readonly byte[] _readTmp = new byte[0x10000];
    private ScanProfile _p = null!;

    // calibration buffers (setup_buffers)
    private byte[] _calRaw = null!, _coarse = null!, _dark = null!, _light = null!, _sendCal = null!, _calDataRaw = null!;
    // scan block buffers
    private byte[] _blockRaw = null!, _blockImg = null!;

    public string Model { get; private set; } = "";
    public bool UsbPower { get; private set; }
    public bool IsCalibrated { get; private set; }
    public int Dpi => _p.Dpi;

    /// <summary>
    /// Tone curve sent to the scanner by <see cref="Calibrate"/>. Linear by default so the gray
    /// backing stays distinguishable from paper for cropping; contrast is applied afterwards.
    /// </summary>
    public ToneCurve ToneCurve { get; set; } = ToneCurve.Linear;

    /// <summary>Output width: the full 8.64in sensor, so some backing shows beside even letter-size paper.</summary>
    public int PageWidth => _p.PlaneWidth;
    private int PixelBytes => _p.PlaneWidth * 3;            // one descrambled line, one head
    private int XStartOffset => (_p.PlaneWidth - PageWidth) / 2;
    private int TopSkipLines => _p.Dpi / 2;                 // 0.5in ADF lead-in (adf_height_padding)
    private int MaxOutputLines => (int)(MaxPageInches * _p.Dpi);
    private int WindowLines => Math.Min(MaxOutputLines + TopSkipLines, 0xffff);

    private S1300iScanner(UsbScanDevice dev) => _dev = dev;

    /// <summary>Opens the scanner, uploads firmware if needed, and identifies it.</summary>
    public static S1300iScanner Open(int dpi)
    {
        var path = UsbScanDevice.FindDevicePath("S1300i")
            ?? throw new ScannerException("ScanSnap S1300i not found. Is it plugged in and is the feeder cover open?");

        var scanner = new S1300iScanner(UsbScanDevice.Open(path));
        try
        {
            if (scanner.LoadFirmware())
                CalibrationCache.Clear(); // scanner was power cycled
            scanner.Identify();
            if (!scanner.Model.Contains("S1300i"))
                throw new ScannerException($"Unsupported scanner model '{scanner.Model}'.");
            scanner.UsbPower = (scanner.GetStat() & 0x01) != 0;
            scanner.SetupBuffers(ScanProfile.Get(dpi, scanner.UsbPower));
            return scanner;
        }
        catch
        {
            scanner.Dispose();
            throw;
        }
    }

    private void SetupBuffers(ScanProfile p)
    {
        _p = p;
        _calRaw = new byte[p.CalLineStride * 16 + 8];
        _coarse = new byte[RawPages * PixelBytes];
        _dark = new byte[RawPages * 16 * PixelBytes];
        _light = new byte[RawPages * 16 * PixelBytes];
        _sendCal = new byte[RawPages * p.PlaneWidth * 6];
        _calDataRaw = new byte[p.CalLineStride * 2];
        _blockRaw = new byte[p.LineStride * p.BlockHeight + 8];
        _blockImg = new byte[RawPages * p.BlockHeight * PixelBytes]; // front and back heads
    }

    public void Dispose()
    {
        try { Lamp(false); } catch { /* best effort */ }
        _dev.Dispose();
    }

    // ===================================================================
    // Low level command transport (do_cmd)
    // ===================================================================

    private byte[] Cmd(byte[] cmd, byte[]? data, int inLen)
    {
        _dev.Write(cmd);
        if (data != null) _dev.Write(data);
        if (inLen == 0) return Array.Empty<byte>();

        var buf = new byte[inLen];
        int n = _dev.Read(buf, 0, inLen);
        return n == inLen ? buf : buf[..n];
    }

    /// <summary>Sends a command (+ optional data) and requires the 0x06 (ACK) status byte.</summary>
    private void Ack(byte[] cmd, byte[]? data, string what)
    {
        var stat = Cmd(cmd, data, 1);
        if (stat.Length < 1 || stat[0] != 0x06)
            throw new ScannerException($"{what}: scanner returned {(stat.Length > 0 ? $"0x{stat[0]:X2}" : "nothing")}");
    }

    private static byte[] B(params byte[] b) => b;

    // ===================================================================
    // Setup
    // ===================================================================

    private byte GetStat() => Cmd(B(0x1b, 0x03), null, 2) is { Length: > 0 } s ? s[0] : (byte)0;

    private void Identify()
    {
        var ident = Cmd(B(0x1b, 0x13), null, 0x20);
        if (ident.Length < 24) throw new ScannerException("Scanner did not answer identify command.");
        static string Clean(byte[] b, int start, int len) =>
            Encoding.ASCII.GetString(b, start, len).TrimEnd(' ', '\0', '\xff');
        Model = $"{Clean(ident, 0, 8)} {Clean(ident, 8, Math.Min(24, ident.Length - 8))}";
    }

    /// <summary>load_fw: the S1300i keeps firmware in RAM, so it must be uploaded after every power on.</summary>
    /// <returns>true if firmware had to be uploaded.</returns>
    private bool LoadFirmware()
    {
        if ((GetStat() & 0x10) != 0) return false; // already loaded

        var fwPath = FindFirmwareFile()
            ?? throw new ScannerException(@"Scanner firmware (1300i_*.nal) not found in %WINDIR%\SSDriver\S300. It is installed with ScanSnap Manager/Home.");
        var file = File.ReadAllBytes(fwPath);
        if (file.Length < 0x100 + 0x10000)
            throw new ScannerException($"Firmware file {fwPath} is too short.");
        var fw = file.AsSpan(0x100, 0x10000).ToArray(); // skip the 256-byte NDL1 header

        Ack(B(0x1b, 0x06), null, "firmware start");
        Cmd(B(0x01, 0x00, 0x01, 0x00), fw, 0);
        byte sum = 0;
        foreach (var b in fw) sum += b;
        Ack(B(sum), null, "firmware checksum");
        Ack(B(0x1b, 0x16), null, "firmware reinit");
        Ack(B(0x80), null, "firmware reinit payload");

        if ((GetStat() & 0x10) == 0)
            throw new ScannerException("Firmware upload did not take.");
        return true;
    }

    private static string? FindFirmwareFile()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SSDriver", "S300");
        if (!Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, "1300i_*.nal").OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    // ===================================================================
    // Paper handling
    // ===================================================================

    /// <summary>
    /// get_hardware_status (1b 33): must be called before ingesting paper; also reports the Scan
    /// button (byte 1 bit 0, set only while held, ~0.1-0.2 s per press) and sleep (byte 1 bit 7).
    /// </summary>
    public HardwareStatus GetHardwareStatus()
    {
        var pay = Cmd(B(0x1b, 0x33), null, 4);
        if (pay.Length < 2) return new HardwareStatus(false, false);
        return new HardwareStatus(ScanButton: (pay[1] & 0x01) != 0, Sleeping: (pay[1] & 0x80) != 0);
    }

    /// <summary>object_position(INGEST): pulls the next sheet in. Returns false when the feeder is empty.</summary>
    public bool FeedPage()
    {
        GetHardwareStatus();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var s = Cmd(B(0x1b, 0xd4), null, 1);
            if (s.Length < 1 || s[0] != 0x06) continue;

            var r = Cmd(B(0x01), null, 1);
            if (r.Length > 0 && r[0] == 0x06) return true;
            if (r.Length == 0 || r[0] == 0x15 || r[0] == 0x00) continue; // no paper
            throw new ScannerException($"Paper feed: unexpected status 0x{r[0]:X2}");
        }
        return false;
    }

    /// <summary>object_position(EJECT): best effort, used when a batch is abandoned with a sheet held.</summary>
    public void TryEject()
    {
        try
        {
            Ack(B(0x1b, 0xd4), null, "eject");
            Cmd(B(0x00), null, 1);
        }
        catch (Exception e) when (e is ScannerException or IOException)
        {
        }
    }

    // ===================================================================
    // Calibration (coarsecal, finecal, send_lut) - after the first sheet is ingested
    // ===================================================================

    /// <summary>
    /// Calibrates, or re-sends the previous calibration when <paramref name="reuse"/> is set and one exists
    /// for this resolution since the scanner was powered on.
    /// </summary>
    /// <returns>true if a cached calibration was used.</returns>
    public bool Calibrate(Action<string> status, CancellationToken ct, bool reuse = true)
    {
        var key = (_p.Dpi, UsbPower);
        Calibration? cal = null;
        bool cached = reuse && CalibrationCache.TryGetValue(key, out cal);
        if (cached)
        {
            status("Applying saved calibration...");
            SetWindow(_p.SetWindowCoarseCal);
            SendCoarseCal(cal!.CoarsePayload);
            Buffer.BlockCopy(cal.SendCal, 0, _sendCal, 0, _sendCal.Length);
            FineSendCal();
        }
        else
        {
            status("Calibrating (coarse)...");
            var pay = CoarseCal();
            ct.ThrowIfCancellationRequested();

            status("Calibrating (fine)...");
            FineCal();
            ct.ThrowIfCancellationRequested();

            CalibrationCache[key] = new Calibration(pay, (byte[])_sendCal.Clone());
        }

        SendLut();
        Lamp(true);

        var window = (byte[])_p.SetWindowScan.Clone();
        PutBigEndian(window, 0x1a, WindowLines, 4); // set_SW_ypix: lines to scan unless paper ends first
        SetWindow(window);

        IsCalibrated = true;
        return cached;
    }

    private void Lamp(bool on)
    {
        Ack(B(0x1b, 0xd0), null, "lamp");
        Ack(B(on ? (byte)1 : (byte)0), null, "lamp payload");
    }

    private void SetWindow(byte[] payload)
    {
        Ack(B(0x1b, 0xd1), null, "set window");
        Ack(payload, null, "set window payload");
    }

    private static void PutBigEndian(byte[] buf, int offset, int value, int bytes)
    {
        for (int i = bytes - 1; i >= 0; i--)
        {
            buf[offset + i] = (byte)(value & 0xff);
            value >>= 8;
        }
    }

    /// <summary>Reads <paramref name="total"/> bytes of image data followed by an 8-byte trailer (read_from_scanner).</summary>
    private void ReadData(byte[] dest, int total)
    {
        int rx = 0, emptyReads = 0;
        while (true)
        {
            int remain = total - rx + 8;
            int n = _dev.Read(_readTmp, 0, _readTmp.Length); // S1300i wants big requests
            if (n == 0)
            {
                if (++emptyReads > 3) throw new ScannerException("Scanner stopped sending data.");
                continue;
            }

            if (n > remain) n = remain;
            bool done = n == remain;
            if (done) n -= 8; // drop trailer

            Buffer.BlockCopy(_readTmp, 0, dest, rx, n);
            rx += n;
            if (done) return;
        }
    }

    /// <summary>
    /// descramble_raw: raw lines hold 3 planes; within a plane, bytes alternate front/back head.
    /// Output per head: packed triplets in plane order (B, R, G).
    /// </summary>
    private void Descramble(byte[] raw, int rows, byte[] dst, int heads, int headStride,
        int lineStride, int planeStride, bool shiftPlanes)
    {
        int gOff = planeStride + (shiftPlanes ? 3 : 0);
        int bOff = 2 * planeStride + (shiftPlanes ? 6 : 0);
        int width = _p.PlaneWidth;

        for (int head = 0; head < heads; head++)
        {
            for (int row = 0; row < rows; row++)
            {
                int src = row * lineStride + head;
                int o = head * headStride + row * PixelBytes;
                for (int k = 0; k < width; k++)
                {
                    int s = src + k * 3;
                    dst[o++] = raw[s];
                    dst[o++] = raw[s + gOff];
                    dst[o++] = raw[s + bOff];
                }
            }
        }
    }

    /// <summary>Starts a calibration read (1b d2) and descrambles both heads into <paramref name="img"/>.</summary>
    private void GetCalLines(byte[] img, int rows)
    {
        Ack(B(0x1b, 0xd2), null, "calibration read");
        ReadData(_calRaw, _p.CalLineStride * rows);
        Descramble(_calRaw, rows, img, RawPages, rows * PixelBytes, _p.CalLineStride, _p.CalPlaneStride, false);
    }

    private void SendCoarseCal(byte[] pay)
    {
        Ack(B(0x1b, 0xc6), null, "coarse cal");
        Ack(pay, null, "coarse cal payload");
    }

    private byte[] CoarseCal()
    {
        var pay = (byte[])S1300iCommands.CoarseCalData.Clone();
        SetWindow(_p.SetWindowCoarseCal);
        CoarseCalDark(pay);
        CoarseCalLight(pay);
        return pay;
    }

    /// <summary>coarsecal_dark: binary search the analog offset so a lamp-off line averages ~15.</summary>
    private void CoarseCalDark(byte[] pay)
    {
        Lamp(false);

        int[] param = { 63, 63 }, low = { -64, -64 }, high = { 63, 63 };
        bool[] good = new bool[RawPages];

        for (int attempt = 0; attempt < 8; attempt++)
        {
            pay[5] = (byte)param[0];
            pay[7] = (byte)param[1];
            SendCoarseCal(pay);
            GetCalLines(_coarse, 1);

            for (int j = 0; j < RawPages; j++)
            {
                if (good[j]) continue;
                long sum = 0;
                for (int x = 0; x < PixelBytes; x++) sum += _coarse[j * PixelBytes + x];
                int avg = (int)(sum / PixelBytes);

                if (avg > CoarseOffsetTarget) { high[j] = param[j]; param[j] = (low[j] + high[j]) / 2; }
                else if (avg < CoarseOffsetTarget) { low[j] = param[j]; param[j] = (low[j] + high[j]) / 2; }
                else good[j] = true;
            }
            if (good.All(g => g)) break;
        }
    }

    /// <summary>coarsecal_light: binary search the analog gain so the brightest channel averages 88-92 without clipping.</summary>
    private void CoarseCalLight(byte[] pay)
    {
        Lamp(true);

        int width = _p.PlaneWidth;
        int[] param = { pay[11], pay[13] }, low = { 0, 0 }, high = { 63, 63 };
        bool[] good = new bool[RawPages];

        for (int attempt = 0; attempt < 8; attempt++)
        {
            SendCoarseCal(pay);
            GetCalLines(_coarse, 1);

            for (int i = 0; i < RawPages; i++)
            {
                if (good[i]) continue;
                var sum = new long[3];
                var hi = new int[3];
                for (int x = 0; x < width; x++)
                {
                    int p = i * PixelBytes + x * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        sum[c] += _coarse[p + c];
                        if (_coarse[p + c] == 255) hi[c]++;
                    }
                }
                int avg = 0, clipped = 0;
                for (int c = 0; c < 3; c++)
                {
                    avg = Math.Max(avg, (int)(sum[c] * WhiteFactor[c]) / width);
                    clipped = Math.Max(clipped, hi[c] * 1000 / width); // tenths of a percent
                }

                if (clipped > 9 || avg > CoarseGainMax) { high[i] = param[i]; param[i] = (low[i] + high[i]) / 2; }
                else if (avg < CoarseGainMin) { low[i] = param[i]; param[i] = (low[i] + high[i]) / 2; }
                else good[i] = true;
            }
            if (good.All(g => g)) break;

            pay[11] = (byte)param[0];
            pay[13] = (byte)param[1];
        }
    }

    /// <summary>finecal_send_cal: packs per-pixel (offset, gain) pairs into the scanner's layout and sends them.</summary>
    private void FineSendCal()
    {
        Array.Clear(_calDataRaw);
        int p = 0;
        for (int head = 0; head < RawPages; head++)
            for (int j = 0; j < _p.PlaneWidth; j++)
                for (int k = 0; k < 3; k++)
                {
                    int o = k * _p.CalPlaneStride * 2 + j * 6 + head * 2;
                    _calDataRaw[o] = _sendCal[p++];     // dark offset
                    _calDataRaw[o + 1] = _sendCal[p++]; // gain
                }

        SetWindow(_p.SetWindowSendCal);
        Ack(B(0x1b, 0xc3), null, "fine cal c3");
        Ack(_p.SendCal1Header, _calDataRaw, "fine cal c3 payload");
        Ack(B(0x1b, 0xc4), null, "fine cal c4");
        Ack(_p.SendCal2Header, _calDataRaw, "fine cal c4 payload");
    }

    /// <summary>finecal_get_line: reads 16 lines and leaves the per-column average of head N in row N.</summary>
    private void FineGetLines(byte[] img)
    {
        SetWindow(_p.SetWindowFineCal);
        GetCalLines(img, 16);

        for (int head = 0; head < RawPages; head++)
        {
            int baseOff = head * PixelBytes * 16;
            for (int j = 0; j < PixelBytes; j++)
            {
                int total = 0;
                for (int k = 0; k < 16; k++) total += img[baseOff + j + k * PixelBytes];
                img[head * PixelBytes + j] = (byte)((total + 8) / 16);
            }
        }
    }

    private void FillSendCal(byte offset, byte gain)
    {
        for (int i = 0; i < _sendCal.Length / 2; i++)
        {
            _sendCal[i * 2] = offset;
            _sendCal[i * 2 + 1] = gain;
        }
    }

    private static int Round2(float x) => x >= 0 ? (int)(x + 0.5f) : (int)(x - 0.5f);

    /// <summary>finecal: per-pixel gain feedback loop toward fine_gain_target * white_factor.</summary>
    private void FineCal()
    {
        const int gainDelta = 0xff - 0xbf;
        int width = _p.PlaneWidth;
        int n = RawPages * PixelBytes;

        FillSendCal(0, 0xff);
        FineSendCal();
        Lamp(true);
        FineGetLines(_dark);

        FillSendCal(0, 0xbf);
        FineSendCal();
        FineGetLines(_light);

        var slope = new float[n];
        for (int idx = 0; idx < n; idx++)
        {
            int valueDelta = _light[idx] - _dark[idx];
            slope[idx] = valueDelta < gainDelta ? -1.0f : (float)-gainDelta / valueDelta;
        }
        var lastError = new float[n];

        for (int attempt = 0; attempt < 8; attempt++)
        {
            var sum = new float[RawPages, 3];
            var sum2 = new float[RawPages, 3];

            int idx = 0;
            for (int head = 0; head < RawPages; head++)
                for (int j = 0; j < width; j++)
                    for (int k = 0; k < 3; k++, idx++)
                    {
                        int pix = _light[idx];
                        float err = FineGainTarget[head] * WhiteFactor[k] - pix;
                        int oldGain = _sendCal[idx * 2 + 1];
                        if (err * lastError[idx] < 0) slope[idx] *= 0.75f; // overshoot: damp
                        lastError[idx] = err;
                        int newGain = oldGain + Round2(err * slope[idx]);
                        _sendCal[idx * 2 + 1] = (byte)Math.Clamp(newGain, 0, 0xff);
                        sum[head, k] += err;
                        sum2[head, k] += err * err;
                    }

            bool good = true;
            for (int head = 0; head < RawPages; head++)
                for (int k = 0; k < 3; k++)
                {
                    float avg = sum[head, k] / width;
                    float variance = (sum2[head, k] - sum[head, k] * sum[head, k] / width) / width;
                    if (Math.Abs(avg) > 1.0f || variance > 3.0f) good = false;
                }
            if (good) break;

            FineSendCal();
            FineGetLines(_light);
        }
    }

    /// <summary>
    /// send_lut: 12-bit -> 12-bit tone curve the scanner applies to every pixel, one table per channel.
    /// Calibration targets paper white at ~185/255 (SANE leaves headroom), so this stretches
    /// [<see cref="ToneCurve.BlackPoint"/>, <see cref="ToneCurve.WhitePoint"/>] to the full range.
    /// </summary>
    private void SendLut()
    {
        const int width = 0x6000 / 6; // 4096 entries
        const int max = width - 1;
        var curve = ToneCurve;
        double range = Math.Max(1, curve.WhitePoint - curve.BlackPoint);

        var lut = new byte[0x6000];
        for (int i = 0; i < width; i++)
        {
            double in8 = i * 255.0 / max;
            double t = Math.Clamp((in8 - curve.BlackPoint) / range, 0, 1);
            int j = (int)Math.Round(Math.Pow(t, curve.Gamma) * max);

            for (int c = 0; c < 3; c++)
            {
                lut[c * width * 2 + i * 2] = (byte)(j & 0xff);
                lut[c * width * 2 + i * 2 + 1] = (byte)((j >> 8) & 0x0f);
            }
        }
        Ack(B(0x1b, 0xc5), null, "send lut");
        Ack(lut, null, "send lut payload");
    }

    // ===================================================================
    // Scanning (scan, sane_read, copy_block_to_page)
    // ===================================================================

    /// <summary>
    /// Scans the sheet that <see cref="FeedPage"/> pulled in, until the scanner reports the paper has
    /// ended (or <see cref="MaxPageInches"/>). Always reads the whole sheet, since stopping mid-sheet
    /// would leave the scanner holding paper, so cancellation is up to the caller.
    /// </summary>
    /// <param name="frontBuffer">Receives front-side BGR rows; replaced with a larger array if the page needs it.</param>
    /// <param name="backBuffer">Receives back-side rows for duplex; null scans the front only.</param>
    /// <param name="progress">Called with the number of inches scanned so far.</param>
    /// <returns>The front page, and the back page when <paramref name="backBuffer"/> was given.</returns>
    public (ScannedPage Front, ScannedPage? Back) ReadSheet(ref byte[] frontBuffer, ref byte[]? backBuffer, Action<double> progress)
    {
        if (!IsCalibrated) throw new InvalidOperationException("Calibrate first.");

        Ack(B(0x1b, 0xd6), null, "start scan");

        int lineStride = _p.LineStride;
        bool duplex = backBuffer != null;
        byte[] back = backBuffer ?? Array.Empty<byte>();
        long fullTotal = (long)lineStride * WindowLines;
        long fullRx = 0;
        int lastFront = -1, lastBack = -1;
        bool paperEnded = false;

        while (fullRx < fullTotal)
        {
            int blockBytes = (int)Math.Min(lineStride * _p.BlockHeight, fullTotal - fullRx);
            int rows = blockBytes / lineStride;

            Ack(B(0x1b, 0xd3), null, "read block");
            ReadData(_blockRaw, blockBytes);
            // Head 0 = front, head 1 = back; each head's rows are stored one after the other.
            Descramble(_blockRaw, rows, _blockImg, duplex ? 2 : 1, _p.BlockHeight * PixelBytes,
                lineStride, _p.PlaneStride, _p.ShiftColorPlanes);

            // 1b 43 returns block info; bytes 6-7 = total lines once the paper end is seen
            var info = Cmd(B(0x1b, 0x43), null, 10);

            int firstInRow = (int)(fullRx / lineStride);
            // copy_block_to_page: the front skips the ADF lead-in; the back has no lead-in and is mirrored.
            CopyRows(head: 0, rows, firstInRow - TopSkipLines, ref frontBuffer, ref lastFront, mirror: false);
            if (duplex) CopyRows(head: 1, rows, firstInRow, ref back, ref lastBack, mirror: true);

            fullRx += blockBytes;

            if (!paperEnded && info.Length >= 8)
            {
                int lines = (info[6] << 8) | info[7];
                if (lines % _p.BlockHeight != 0) lines += _p.BlockHeight - lines % _p.BlockHeight;
                if (lines > 0 && (long)lines * lineStride < fullTotal)
                {
                    fullTotal = Math.Max((long)lines * lineStride, fullRx); // paper ended
                    paperEnded = true;
                }
            }

            progress((lastFront + 1) / (double)_p.Dpi);
        }

        var front = new ScannedPage(PageWidth, lastFront + 1, _p.Dpi, frontBuffer, HitMaxLength: !paperEnded);
        if (!duplex) return (front, null);

        backBuffer = back;
        return (front, new ScannedPage(PageWidth, lastBack + 1, _p.Dpi, back, HitMaxLength: !paperEnded));
    }

    /// <summary>Copies descrambled rows of one head into a page buffer as BGR, growing the buffer as needed.</summary>
    /// <param name="firstOutRow">Output row of the block's first line (negative rows are skipped).</param>
    private void CopyRows(int head, int rows, int firstOutRow, ref byte[] buffer, ref int lastRow, bool mirror)
    {
        int rowBytes = PageWidth * 3;
        int maxOut = MaxOutputLines;
        int headBase = head * _p.BlockHeight * PixelBytes;

        for (int i = 0; i < rows; i++)
        {
            int outRow = firstOutRow + i;
            if (outRow < 0 || outRow <= lastRow) continue;
            if (outRow >= maxOut) break;

            int dst = outRow * rowBytes;
            if (dst + rowBytes > buffer.Length)
                Array.Resize(ref buffer, (int)Math.Min((long)maxOut * rowBytes, Math.Max(buffer.Length * 2L, dst + rowBytes)));

            int src = headBase + i * PixelBytes + XStartOffset * 3;
            int step = 3;
            if (mirror)
            {
                src += (PageWidth - 1) * 3;
                step = -3;
            }
            for (int x = 0; x < PageWidth; x++, src += step)
            {
                // descrambled order is B, R, G
                buffer[dst++] = _blockImg[src];     // B
                buffer[dst++] = _blockImg[src + 2]; // G
                buffer[dst++] = _blockImg[src + 1]; // R
            }
            lastRow = outRow;
        }
    }
}
