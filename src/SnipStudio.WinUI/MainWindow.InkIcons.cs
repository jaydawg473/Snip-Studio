using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private (uint Pen, uint Marker, bool Dark)? renderedInkIcons;
    private bool updatingInkIcons;
    private bool? eraserDarkTheme;
    private bool? wandDarkTheme;

    private async void RefreshInkToolIcons()
    {
        if (closed || updatingInkIcons || PenButton is null || HighlighterButton is null || EraserButton is null || OcrButton is null) return;
        updatingInkIcons = true;
        try
        {
            while (!closed)
            {
                var current = (Pen: penColor & 0xFFFFFFu, Marker: highlighterColor & 0xFFFFFFu,
                    Dark: Root.ActualTheme == ElementTheme.Dark);
                if (renderedInkIcons == current) break;
                renderedInkIcons = current;
                var pen = await MakeInkIconAsync(current.Pen, marker: false, current.Dark);
                var marker = await MakeInkIconAsync(current.Marker, marker: true, current.Dark);
                if (eraserDarkTheme != current.Dark)
                {
                    var eraser = await MakeEraserIconAsync(current.Dark);
                    if (closed) break;
                    if (eraser is not null)
                    {
                        EraserButton.Icon = new ImageIcon { Source = eraser };
                        eraserDarkTheme = current.Dark;
                    }
                }
                if (closed) break;
                if (wandDarkTheme != current.Dark)
                {
                    var wand = await MakeWandIconAsync(current.Dark);
                    if (closed) break;
                    if (wand is not null)
                    {
                        OcrButton.Icon = new ImageIcon { Source = wand };
                        wandDarkTheme = current.Dark;
                    }
                }
                if (pen is not null) PenButton.Icon = new ImageIcon { Source = pen };
                if (marker is not null) HighlighterButton.Icon = new ImageIcon { Source = marker };
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine("Stroke icon could not be rendered: " + error.Message);
        }
        finally { updatingInkIcons = false; }
    }

    private static Task<SvgImageSource?> MakeInkIconAsync(uint rgb, bool marker, bool dark)
    {
        string ink = $"#{rgb:X6}";
        string rim = dark ? "#F1F5FC" : "#17253A";
        string body = dark ? "#273344" : "#F8FAFC";
        string detail = marker ? $"""
            <path fill="{ink}" d="M2 20L3 16L7 12L12 17L8 21H2Z"/>
            <path fill="{body}" d="M3 15L5 11L9 7L17 15L13 19L9 21Z"/>
            <path fill="{ink}" d="M5 11L14 2Q15 1 16 2L22 8Q23 9 22 10L13 19Z"/>
            <path fill="none" stroke="#FFFFFF" stroke-opacity=".7" d="M9 10L15 4"/>
            <path fill="none" d="M2 22H15"/>
            """ : $"""
            <path fill="{body}" d="M2 22L4 14L11 7L17 13L10 20Z"/>
            <path fill="{ink}" d="M4 14L16 2Q17 1 18 2L22 6Q23 7 22 8L10 20Z"/>
            <path fill="none" stroke="#FFFFFF" stroke-opacity=".72" d="M8 13L15 6"/>
            <path fill="none" d="M14 4L20 10M6 12L12 18"/>
            <path fill="{rim}" d="M2 22L3 18L6 21Z"/>
            """;
        string artwork = $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 24 24">
              <g stroke="{rim}" stroke-width="1.55" stroke-linejoin="round" stroke-linecap="round">
                {detail}
              </g>
            </svg>
            """;
        return LoadToolIconAsync(artwork);
    }

    private static Task<SvgImageSource?> MakeWandIconAsync(bool dark)
    {
        string handle = dark ? "#F6F7F9" : "#1D2532";
        string gold = dark ? "#FFD052" : "#C88900";
        return LoadToolIconAsync($"""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 20 20">
              <path fill="{handle}" d="M1 16.6L11.1 6.5L14.5 9.9L4.4 20Z"/>
              <path fill="{gold}" d="M15 0L16.1 2.9L19 4L16.1 5.1L15 8L13.9 5.1L11 4L13.9 2.9Z
                M4 1L4.9 3.1L7 4L4.9 4.9L4 7L3.1 4.9L1 4L3.1 3.1Z
                M17 11L17.7 12.3L19 13L17.7 13.7L17 15L16.3 13.7L15 13L16.3 12.3Z"/>
            </svg>
            """);
    }

    private static Task<SvgImageSource?> MakeEraserIconAsync(bool dark)
    {
        string rim = dark ? "#F6F7F9" : "#1D2532";
        return LoadToolIconAsync($"""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 24 24">
              <g stroke="{rim}" stroke-width="1.5" stroke-linejoin="round" stroke-linecap="round">
                <path fill="#FF91AC" d="M2.6 13.1L13 2.7Q14.4 1.3 15.8 2.7L21 7.9Q22.3 9.2 21 10.5L10.5 21H8L2.6 15.6Q1.4 14.4 2.6 13.1Z"/>
                <path fill="#528FF6" d="M8 7.7L15.9 15.6L21 10.5Q22.3 9.2 21 7.9L15.8 2.7Q14.4 1.3 13 2.7Z"/>
                <path fill="none" d="M10.5 21H21.5"/>
              </g>
            </svg>
            """);
    }

    private static async Task<SvgImageSource?> LoadToolIconAsync(string artwork)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteString(artwork);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var source = new SvgImageSource { RasterizePixelWidth = 48, RasterizePixelHeight = 48 };
        return await source.SetSourceAsync(stream) == SvgImageSourceLoadStatus.Success ? source : null;
    }
}
