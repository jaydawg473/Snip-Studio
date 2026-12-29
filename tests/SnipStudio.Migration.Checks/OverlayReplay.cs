using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Offline, opt-in replay of the 796 x 739 partial-capture review screenshot.
    // All crops stay in memory. The scroll sequence is simulated, not recorded.
    private static int CheckOverlayReplay(string file)
    {
        try
        {
            using var source = new Bitmap(file);
            if (source.Size != new Size(796, 739)) return 2;
            const int x = 188, y = 262, width = 398, height = 373, footerY = 333;
            const int step = 64, steps = 4, end = steps * step;
            const PixelFormat format = PixelFormat.Format32bppRgb;
            using var chat = source.Clone(new Rectangle(x, y, width, 300), format);
            using var footer = source.Clone(new Rectangle(x, y + footerY, width, height - footerY), format);
            var button = new Rectangle(171, 307, 20, 20);
            using var arrow = source.Clone(new Rectangle(x + button.X, y + button.Y, button.Width, button.Height), format);

            // Build a clean oracle first. Put actual text under each button and
            // stagger the borrowed chat fragments so there is no periodic seam.
            var box = new Rectangle(0, 0, width, 170);
            using var page = new Bitmap(width, height + end, format);
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 9, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawImageUnscaled(chat, 0, 0);
                string[] actions = ["Open scrolling capture", "Choose the message area",
                    "Review all the text", "Keep the selected rows", "Save the complete image"];
                int[] bands = [86, 44, 161, 267];
                for (int i = 0; i <= steps; i++)
                {
                    int top = button.Top + step * i;
                    g.DrawString($"{i + 1}. {actions[i]}", font, Brushes.Black, 144, top + 4);
                    if (i == steps) break;
                    using var fragment = chat.Clone(new Rectangle(0, bands[i], width, 30), format);
                    g.DrawImageUnscaled(fragment, 0, top + 26 + i * 2);
                }
            }

            int position = 0, hidden = 0, fullReads = 0, boxReads = 0;
            for (int i = 0; i < steps; i++)
            {
                using var covered = page.Clone(new Rectangle(button.X, button.Y + i * step, button.Width, button.Height), format);
                if (Enumerable.Range(0, covered.Width * covered.Height).Any(n =>
                    covered.GetPixel(n % covered.Width, n / covered.Width).R < 128)) hidden++;
            }
            long clock = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () => { boxReads++; return page.Clone(new Rectangle(0, position, width, box.Height), format); },
                ReadFullView = () =>
                {
                    fullReads++;
                    var frame = page.Clone(new Rectangle(0, position, width, height), format);
                    using var g = Graphics.FromImage(frame);
                    g.DrawImageUnscaled(footer, 0, footerY);
                    if (position < end) g.DrawImageUnscaled(arrow, button.Location);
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
            using var result = service.CaptureSessionAsync(box, driver, null!, CancellationToken.None).GetAwaiter().GetResult();
            using var selected = page.Clone(new Rectangle(0, 0, width, box.Height + end), format);
            bool exact = ScrollingCaptureService.FramesIdentical(selected, result.Image);
            var throughLastLine = new Rectangle(0, 0, width, end + button.Bottom - 3);
            bool extended = false;
            if (result.VisibleExtension is { } extension && extension.Width == width && extension.Height >= throughLastLine.Height)
            {
                using var expected = page.Clone(throughLastLine, format);
                using var actual = extension.Clone(throughLastLine, format);
                extended = ScrollingCaptureService.FramesIdentical(expected, actual);
            }
            bool pass = exact && extended && hidden == steps && fullReads >= steps + 1 && boxReads == 0 &&
                position == end && result.FrameCount == steps + 1 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled;
            Console.WriteLine($"overlay pass={pass} views={result.FrameCount}/{steps + 1} hidden={hidden}/{steps} " +
                $"fullReads={fullReads} boxReads={boxReads} selectedRGBRows={(exact ? selected.Height : 0)} " +
                $"extendedRGBRows={(extended ? throughLastLine.Height : 0)}");
            return pass ? 0 : 1;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("overlay pass=False");
            return 2;
        }
    }
}
