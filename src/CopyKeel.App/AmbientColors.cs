using System.Windows.Media;

namespace CopyKeel.App;

internal static class AmbientColors
{
    // Adjacent palettes share a hue or two so the slow crossfades stay colorful.
    private static readonly uint[][] palettes =
    [
        [0x00AA9E, 0x1B78EE, 0x7B47E8, 0xFA586F],
        [0x0CA5C2, 0x5751DD, 0xD1409E, 0xF88040],
        [0x4E69D2, 0xAA46C4, 0xE64570, 0xF0A126],
        [0x0789B2, 0x6958D7, 0xBF46B3, 0xEB6E87],
        [0x32AB75, 0x069EBC, 0x4D68DF, 0xB644C1]
    ];

    internal static int Count => palettes.Length;

    internal static Color At(int start, double seconds, double position, bool dark)
    {
        var time = seconds / 53 % Count;
        var index = (start + (int)time) % Count;
        var fraction = time - (int)time;
        var mix = fraction * fraction * (3 - 2 * fraction);
        var here = palettes[index];
        var next = palettes[(index + 1) % Count];
        var p = position * 3;
        var stop = Math.Min(2, (int)p);
        var between = p - stop;
        return Color.FromArgb(dark ? (byte)191 : (byte)177, Channel(16), Channel(8), Channel(0));

        byte Channel(int shift)
        {
            var value = double.Lerp(Interpolate(here, shift), Interpolate(next, shift), mix);
            return (byte)Math.Round(dark ? double.Lerp(value, 255, 0.22) : value * 0.93);
        }

        double Interpolate(uint[] colors, int shift) =>
            double.Lerp((colors[stop] >> shift) & 255, (colors[stop + 1] >> shift) & 255, between);
    }
}
