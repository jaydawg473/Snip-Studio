namespace SnipStudio.WinUI;

internal static class TextEditorContrast
{
    // Include a middle neutral with readable contrast against both black and white.
    private static readonly uint[] Backgrounds = [0xFFFFFFFF, 0xFF000000, 0xFF767676, 0xFF404040, 0xFFAAAAAA];

    internal static uint ChooseBackground(ReadOnlySpan<uint> foregrounds, uint? preferredBackground)
    {
        uint best = preferredBackground ?? Backgrounds[0];
        double bestContrast = MinimumContrast(foregrounds, best);
        if (bestContrast >= 4.5) return best;

        foreach (uint background in Backgrounds)
        {
            double contrast = MinimumContrast(foregrounds, background);
            if (contrast <= bestContrast) continue;
            best = background;
            bestContrast = contrast;
        }
        return best;
    }

    private static double MinimumContrast(ReadOnlySpan<uint> foregrounds, uint background)
    {
        double backgroundLuminance = Luminance(background);
        double minimum = double.PositiveInfinity;
        foreach (uint foreground in foregrounds)
        {
            double foregroundLuminance = Luminance(foreground);
            double ratio = (Math.Max(backgroundLuminance, foregroundLuminance) + 0.05) /
                (Math.Min(backgroundLuminance, foregroundLuminance) + 0.05);
            minimum = Math.Min(minimum, ratio);
        }
        return minimum;
    }

    private static double Luminance(uint argb) =>
        0.2126 * LinearChannel((byte)(argb >> 16)) + 0.7152 * LinearChannel((byte)(argb >> 8)) +
        0.0722 * LinearChannel((byte)argb);

    private static double LinearChannel(byte value)
    {
        double channel = value / 255d;
        return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
    }
}
