using SnipStudio.WinUI;

internal static partial class Program
{
    private static void CheckTextEditorContrast()
    {
        Check(TextEditorContrast.ChooseBackground([0xFFF0F0F0], null) == 0xFF000000,
            "A light editable glyph uses a dark background rather than disappearing into white");
        Check(TextEditorContrast.ChooseBackground([0xFF000000], null) == 0xFFFFFFFF,
            "Black editable glyphs keep the light editor background");
        Check(TextEditorContrast.ChooseBackground([0xFFFFFFFF], 0xFF151922) == 0xFF151922,
            "The source color stays visible under white text when it already has good contrast");
        Check(TextEditorContrast.ChooseBackground([0xFFFFFFFF], 0xFFFFFFFF) == 0xFF000000,
            "White on white uses a temporary contrasting preview background");
        Check(TextEditorContrast.ChooseBackground([0xFF000000, 0xFFFFFFFF], null) == 0xFF767676,
            "A selection spanning black and white runs can read both on the same preview background");
        Check(TextEditorContrast.ChooseBackground([0xFFFFFFFF, 0xFF000000], null) == 0xFF767676,
            "The contrast policy gives the same result when the run order changes");
    }
}
