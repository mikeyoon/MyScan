using MyScan.Scanner;

namespace MyScan.Imaging;

/// <summary>
/// Fixed per-channel gains that turn white paper neutral. Each channel is multiplied by its gain,
/// so black stays black and every tone in between gets the same correction.
/// The default values also fill in channels left out of settings.json.
/// They were measured on white paper with this S1300i: raw paper came in at about RGB 209/227/235, red low.
/// Most of that comes from calibration, which aims red at 0.93 and green at 0.98 of blue
/// (SANE's WhiteFactor). The rest is the unit's lamp and sensor.
/// </summary>
public sealed record ColorGains(double Red = 1.123, double Green = 1.035, double Blue = 1.0)
{
    public static readonly ColorGains Default = new();

    public bool IsNeutral => Red == 1 && Green == 1 && Blue == 1;

    public override string ToString() => $"R x{Red:0.000} G x{Green:0.000} B x{Blue:0.000}";
}

public static class ColorBalance
{
    /// <summary>Applies <paramref name="gains"/> to the page in place.</summary>
    public static void Apply(ScannedPage page, ColorGains gains)
    {
        if (gains.IsNeutral) return;
        byte[] lb = Lut(gains.Blue), lg = Lut(gains.Green), lr = Lut(gains.Red);
        var px = page.Bgr;
        int stride = page.Width * 3;
        Parallel.For(0, page.Height, y =>
        {
            int end = (y + 1) * stride;
            for (int i = y * stride; i < end; i += 3)
            {
                px[i] = lb[px[i]];
                px[i + 1] = lg[px[i + 1]];
                px[i + 2] = lr[px[i + 2]];
            }
        });
    }

    private static byte[] Lut(double gain)
    {
        var lut = new byte[256];
        for (int v = 0; v < 256; v++) lut[v] = (byte)Math.Clamp(Math.Round(v * gain), 0, 255);
        return lut;
    }
}
