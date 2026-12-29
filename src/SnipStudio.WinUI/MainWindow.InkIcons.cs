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

    private async void RefreshInkToolIcons()
    {
        if (closed || updatingInkIcons || PenButton is null || HighlighterButton is null || EraserButton is null) return;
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
        string outline = marker ? "M4 2H16V10L14.5 12V15.5L5.5 18V12L4 10Z" : "M3.4 2H16.6L14.4 10.7L10 18L5.6 10.7Z";
        string band = marker ? "M4.9 3H15.1V8.5H4.9Z" : "M4.55 3H15.45L14.05 8.5H5.95Z";
        string tip = marker ? "M6.4 13L13.6 11.1V14.8L6.4 16.85Z" : "M7.6 13.1H12.4L10 17Z";
        string artwork = $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 20 20">
              <path d="{outline}" fill="{body}" stroke="{rim}" stroke-width="1.5" stroke-linejoin="round"/>
              <path d="{band} {tip}" fill="{ink}"/>
            </svg>
            """;
        return LoadToolIconAsync(artwork);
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
