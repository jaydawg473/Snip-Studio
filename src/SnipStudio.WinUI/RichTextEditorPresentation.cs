using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SnipStudio.WinUI.Backend;
using Windows.UI;

namespace SnipStudio.WinUI;

internal sealed class RichTextEditorPresentation
{
    private const int MaximumSampledRuns = 32;
    private readonly RichEditBox editor;
    private readonly SolidColorBrush foreground = new(Color.FromArgb(255, 0, 0, 0));

    internal RichTextEditorPresentation(RichEditBox editor)
    {
        this.editor = editor;
        // WinUI's focus and hover states each use their own background resource.
        // Keep one brush for the lifetime of the template and update its color.
        editor.Background = Background;
        editor.Resources["TextControlBackgroundFocused"] = Background;
        editor.Resources["TextControlBackgroundPointerOver"] = Background;
        editor.Foreground = foreground;
        editor.Resources["TextControlForeground"] = foreground;
        editor.Resources["TextControlForegroundFocused"] = foreground;
        editor.Resources["TextControlForegroundPointerOver"] = foreground;
        editor.Resources["TextControlForegroundDisabled"] = foreground;
    }

    internal SolidColorBrush Background { get; } = new(Color.FromArgb(255, 255, 255, 255));

    internal void LoadDraft(TextEditDraft draft, bool sourceLine = false)
    {
        var document = editor.Document;
        var color = ToColor(draft.Argb);
        document.SetText(TextSetOptions.None, "");
        foreground.Color = color;
        // Changing the document default after RTF import can overwrite
        // explicit runs. Set it on the empty editor, then load the document.
        var defaultFormat = document.GetDefaultCharacterFormat();
        ApplyDraftFormat(defaultFormat, color, draft.Style);
        if (sourceLine)
        {
            // New typing after selecting/deleting the whole name must inherit
            // its source size. CharacterFormat uses points, the draft uses px.
            defaultFormat.Name = draft.FontFamily;
            defaultFormat.Size = draft.FontSize * .75f;
        }
        document.SetDefaultCharacterFormat(defaultFormat);
        if (string.IsNullOrEmpty(draft.Rtf)) document.SetText(TextSetOptions.None, draft.Text);
        else document.SetText(TextSetOptions.FormatRtf | TextSetOptions.ApplyRtfDocumentDefaults, draft.Rtf);

        if (draft.Text.Length == 0)
        {
            var selection = document.Selection;
            var format = selection.CharacterFormat;
            ApplyDraftFormat(format, color, draft.Style);
            selection.CharacterFormat = format;
            return;
        }

        // Exported RTF with automatic ink would resolve to black again in
        // the image renderer. Make only those runs explicit, keeping all
        // authored colors and the rest of each run's formatting.
        var range = document.GetRange(0, 0);
        int length = Math.Min(draft.Text.Length, range.StoryLength - 1);
        if (length <= 0) return;
        range.SetRange(0, length);
        var fullColor = range.CharacterFormat.ForegroundColor;
        if (!fullColor.Equals(TextConstants.UndefinedColor) && !fullColor.Equals(TextConstants.AutoColor)) return;

        for (int start = 0; start < length;)
        {
            range.SetRange(start, start + 1);
            var format = range.CharacterFormat;
            range.Expand(TextRangeUnit.CharacterFormat);
            int end = Math.Min(length, Math.Max(start + 1, range.EndPosition));
            if (format.ForegroundColor.Equals(TextConstants.AutoColor))
            {
                range.SetRange(start, end);
                format.ForegroundColor = color;
                range.CharacterFormat = format;
            }
            start = end;
        }
    }

    private static void ApplyDraftFormat(ITextCharacterFormat format, Color color, TextFontStyle style)
    {
        format.ForegroundColor = color;
        format.Bold = style.HasFlag(TextFontStyle.Bold) ? FormatEffect.On : FormatEffect.Off;
        format.Italic = style.HasFlag(TextFontStyle.Italic) ? FormatEffect.On : FormatEffect.Off;
        format.Underline = style.HasFlag(TextFontStyle.Underline) ? UnderlineType.Single : UnderlineType.None;
        format.Strikethrough = style.HasFlag(TextFontStyle.Strikeout) ? FormatEffect.On : FormatEffect.Off;
    }

    internal uint? ReadSelectionArgb() => ResolveArgb(editor.Document.Selection.CharacterFormat.ForegroundColor);

    internal void UpdateBackground(int textLength, uint fallbackArgb, uint? preferredBackground)
    {
        Span<uint> colors = stackalloc uint[MaximumSampledRuns + 1];
        int count = 0;
        if (ReadSelectionArgb() is uint selection) colors[count++] = selection;

        var document = editor.Document;
        if (textLength > 0)
        {
            uint? uniform = ResolveArgb(document.GetRange(0, textLength).CharacterFormat.ForegroundColor);
            if (uniform is uint color) colors[count++] = color;
            else
            {
                // Read a bounded number of style runs without moving the active selection or reserializing RTF.
                var run = document.GetRange(0, 0);
                for (int start = 0, sampled = 0; start < textLength && sampled < MaximumSampledRuns; sampled++)
                {
                    run.SetRange(start, start + 1);
                    if (ResolveArgb(run.CharacterFormat.ForegroundColor) is uint runColor)
                        colors[count++] = runColor;
                    run.Expand(TextRangeUnit.CharacterFormat);
                    start = Math.Max(start + 1, run.EndPosition);
                }
            }
        }

        if (count == 0) colors[count++] = fallbackArgb;
        Color background = ToColor(TextEditorContrast.ChooseBackground(colors[..count], preferredBackground));
        if (!Background.Color.Equals(background)) Background.Color = background;
    }

    private uint? ResolveArgb(Color color)
    {
        if (color.Equals(TextConstants.UndefinedColor)) return null;
        if (color.Equals(TextConstants.AutoColor))
        {
            Color documentDefault = editor.Document.GetDefaultCharacterFormat().ForegroundColor;
            if (!documentDefault.Equals(TextConstants.UndefinedColor) && !documentDefault.Equals(TextConstants.AutoColor))
                return Argb(documentDefault);
            return Argb(foreground.Color);
        }
        return Argb(color);
    }

    private static Color ToColor(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
    private static uint Argb(Color color) => ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
}
