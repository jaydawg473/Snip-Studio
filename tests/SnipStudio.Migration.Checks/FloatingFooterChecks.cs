using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckFloatingFooterAsync()
    {
        const int width = 908, height = 850, composer = 760, arrow = composer - 35;
        const int step = 120, steps = 5, end = steps * step;
        var selection = new Rectangle(0, 0, width, 405);
        using var page = new Bitmap(width, height + end, PixelFormat.Format32bppRgb);
        using var font = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        using var title = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString("Capture settings updated", title, Brushes.Black, 46, 43);
            g.DrawString("Select a region and start a scrolling capture.", font, Brushes.Black, 46, 73);
            g.FillRectangle(Brushes.WhiteSmoke, 400, 176, 421, 52);
            g.DrawString("Can I keep the original box too?", font, Brushes.Black, 424, 192);
            g.DrawString("Yes. Clear the extra text option in review.", font, Brushes.Black, 46, 303);
            g.DrawString("The original width stays the same.", font, Brushes.Black, 46, 330);
            g.FillRectangle(Brushes.WhiteSmoke, 536, 449, 285, 48);
            g.DrawString("Show the other controls.", font, Brushes.Black, 557, 462);
            g.DrawString("Review the following actions before saving.", title, Brushes.Black, 46, 597);
            // Render the document independently of the controls. At each
            // position the button covers real ink, not a blank margin.
            string[] actions = ["Start", "Review", "Reopen", "Discard", "Cancel", "Finish"];
            for (int i = 0; i <= steps; i++)
            {
                int y = arrow + i * step;
                g.DrawString($"{actions[i]} the capture", title, Brushes.Black, 46, y - 55 - i * 2);
                g.DrawString($"Item {i + 1:D2}    {actions[i]} the current view", font, Brushes.Black, 408, y - 10);
            }
        }

        int position = 0;
        long clock = 0;
        var driver = new ScrollingCaptureDriver
        {
            ReadFrame = () => page.Clone(new Rectangle(0, position, width, selection.Height), page.PixelFormat),
            ReadFullView = () =>
            {
                var frame = page.Clone(new Rectangle(0, position, width, height), page.PixelFormat);
                using var g = Graphics.FromImage(frame);
                g.FillRectangle(Brushes.White, 0, composer, width, height - composer);
                g.DrawLine(Pens.Gainsboro, 40, composer, width - 40, composer);
                g.DrawString("Write a message", font, Brushes.Gray, 61, composer + 16);
                g.DrawString("+     Attach", font, Brushes.DimGray, 61, composer + 54);
                g.FillEllipse(Brushes.Black, 784, composer + 50, 27, 27);
                if (position < end)
                {
                    const int x = width / 2;
                    using var shade = new SolidBrush(Color.FromArgb(30, 0, 0, 0));
                    g.FillEllipse(shade, x - 17, arrow - 15, 34, 34);
                    g.FillEllipse(Brushes.White, x - 16, arrow - 16, 32, 32);
                    g.DrawEllipse(Pens.Gainsboro, x - 16, arrow - 16, 32, 32);
                    using var pen = new Pen(Color.Black, 2);
                    g.DrawLine(pen, x, arrow - 8, x, arrow + 7);
                    g.DrawLine(pen, x - 6, arrow + 1, x, arrow + 7);
                    g.DrawLine(pen, x + 6, arrow + 1, x, arrow + 7);
                }
                return frame;
            },
            ScrollWheel = delta =>
            {
                position = Math.Clamp(position - Math.Sign(delta) * step, 0, end);
                return true;
            },
            CheckInterruption = () => null!,
            DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
            ElapsedMilliseconds = () => clock
        };
        var service = new ScrollingCaptureService { FindVisibleBottom = VisibleTextExtent.FindBottom };
        using var result = await service.CaptureSessionAsync(selection, driver, null!, CancellationToken.None);
        Check(result.FrameCount == steps + 1 && position == end &&
            result.EndReason == ScrollingCaptureEndReason.ScrollingStalled,
            $"A floating button and composer allow all six chat views ({result.FrameCount} views, {result.EndReason})");
        using var box = page.Clone(new Rectangle(0, 0, width, selection.Height + end), page.PixelFormat);
        Check(ScrollingCaptureService.FramesIdentical(box, result.Image),
            "The selected result restores text behind the down arrow and never repeats the composer");
        // Compare every pixel through the last visible line. Only final fixed
        // controls and blank trailing padding lie beyond the comparison.
        var content = new Rectangle(0, 0, width, end + arrow + 9);
        Check(result.VisibleExtension != null && result.VisibleExtension.Height >= content.Height,
            "The final chat message remains visible below the original box");
        using var expected = page.Clone(content, page.PixelFormat);
        using var actual = result.VisibleExtension!.Clone(content, page.PixelFormat);
        Check(ScrollingCaptureService.FramesIdentical(expected, actual),
            "All five covered messages reappear intact without duplicated buttons or input text");

        // A box down to the bottom of the window has no extra pane to read.
        // Use the identical frames and require the same proof of movement.
        position = 0;
        driver.ReadFrame = driver.ReadFullView;
        driver.ReadFullView = null!;
        var entire = new Rectangle(0, 0, width, height);
        using var full = await service.CaptureSessionAsync(entire, driver, null!, CancellationToken.None);
        Check(full.FrameCount == steps + 1 && full.Height == height + end && full.VisibleExtension == null,
            $"A full-height chat selection preserves all six views ({full.FrameCount}, {full.EndReason})");
        using var throughMessage = full.Image.Clone(content, page.PixelFormat);
        Check(ScrollingCaptureService.FramesIdentical(expected, throughMessage),
            "Full-height capture recovers the same covered text without an extension");

        // Only one unobstructed line remains, just above the floating arrow.
        // A fixed-size exclusion would remove the last usable alignment clue.
        position = end - step;
        using (var g = Graphics.FromImage(page))
        {
            g.FillRectangle(Brushes.White, 0, 0, width, position + 660);
        }
        using var sparse = await service.CaptureSessionAsync(entire, driver, null!, CancellationToken.None);
        Check(sparse.FrameCount == 2 && sparse.Height == height + step,
            $"Use the lone shared line above the button ({sparse.FrameCount}, {sparse.EndReason})");
        var sparseArea = new Rectangle(0, 0, width, step + arrow + 9);
        using var sparseActual = sparse.Image.Clone(sparseArea, page.PixelFormat);
        sparseArea.Y = end - step;
        using var sparseExpected = page.Clone(sparseArea, page.PixelFormat);
        Check(ScrollingCaptureService.FramesIdentical(sparseExpected, sparseActual),
            "The sparse join includes every row under the button once");
        completedGroups.Add("908 x 850 scrolling chat with overlapping floating arrow and fixed message composer");
    }
}
