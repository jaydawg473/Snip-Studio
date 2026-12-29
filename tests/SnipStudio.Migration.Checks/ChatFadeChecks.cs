using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckChatFadeAsync()
    {
        const int width = 833, height = 931, end = 833, fade = 20, composer = 831;
        var area = new Rectangle(0, 0, width, height);
        using var page = new Bitmap(width, height + end, PixelFormat.Format32bppRgb);
        using var body = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using (var g = Graphics.FromImage(page))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.White);
            var random = new Random(9042);
            string[] labels = ["Review the draft", "Select a window", "Check the status", "Open the preview"];
            for (int i = 0, y = -1; y < page.Height; i++, y += random.Next(21, 33))
            {
                // Both margins keep scrolling past the rounded composer. Even
                // the bottom rows therefore contain changing document pixels.
                g.DrawString($"{i:D3}", body, Brushes.SlateGray, 9, y);
                g.DrawString($"{random.Next(1000):D3}", body, Brushes.SteelBlue, 786, y);
                if (i % 5 == 3)
                {
                    g.FillRectangle(Brushes.WhiteSmoke, 408, y - 2, 331, 23);
                    g.DrawString($"Does preview {i + 1} contain all the text?", body, Brushes.Black, 422, y);
                }
                else
                {
                    g.DrawString($"{labels[i % labels.Length]} for section {i + 1} before continuing.",
                        i % 5 == 0 ? heading : body, Brushes.Black, 77 + random.Next(28), y);
                }
            }
        }

        foreach (string scenario in new[] { "scroll", "reflow", "removed line" })
        {
            bool reflow = scenario == "reflow", removedLine = scenario == "removed line";
            int position = 0, moves = 0;
            long clock = 0;
            var commands = new List<int>();
            var travelled = new List<int>();
            var added = new List<int>();
            Bitmap Read()
            {
                var frame = page.Clone(new Rectangle(0, position, width, height), page.PixelFormat);
                using var g = Graphics.FromImage(frame);
                if (removedLine)
                {
                    // A real line below the y=699 join, well above the composer.
                    // After a 100px scroll its place at y=620 is empty. Keep
                    // the surrounding document and both margins unchanged.
                    g.FillRectangle(Brushes.White, 60, 714 - position, 700, 30);
                    if (position == 0)
                        g.DrawString("Keep this visible reply in the capture.", heading, Brushes.Black, 78, 720);
                }
                if (reflow && position != 0)
                {
                    // The lines above and below the inserted reply have
                    // different displacements. A single seam would lose data.
                    g.DrawImage(page, new Rectangle(0, 376, width, height - 376),
                        new Rectangle(0, position + 325, width, height - 376), GraphicsUnit.Pixel);
                    g.FillRectangle(Brushes.White, 0, 325, width, 51);
                    g.DrawString("New reply inserted after the page moved.", heading, Brushes.Black, 70, 341);
                }
                for (int y = 0; y < fade; y++)
                {
                    using var veil = new SolidBrush(Color.FromArgb(240 - y * 12, Color.White));
                    g.FillRectangle(veil, 0, y, width, 1);
                }
                g.FillRectangle(Brushes.White, 60, composer + 15, 713, height - composer - 15);
                g.FillEllipse(Brushes.White, 60, composer, 30, 30);
                g.FillEllipse(Brushes.White, 743, composer, 30, 30);
                g.FillRectangle(Brushes.White, 75, composer, 683, 30);
                g.DrawArc(Pens.Silver, 60, composer, 30, 30, 180, 90);
                g.DrawArc(Pens.Silver, 743, composer, 30, 30, 270, 90);
                g.DrawLine(Pens.Silver, 75, composer, 758, composer);
                g.DrawString("Write a reply", body, Brushes.Gray, 78, composer + 12);
                g.DrawString("+     Options      Preview", body, Brushes.DimGray, 78, composer + 59);
                g.FillEllipse(Brushes.Black, 714, composer + 51, 32, 32);
                return frame;
            }

            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = Read,
                ScrollWheel = delta =>
                {
                    commands.Add(delta);
                    // Acceleration carries the first notch beyond the available
                    // overlap. Reverse by exactly that amount on rollback.
                    int distance = !removedLine && commands.Count <= 2 ? 800 : Math.Abs(delta) * 5 / 6;
                    if (!removedLine && delta < 0 && commands.Count > 3 && position < end)
                        distance += ++moves % 2 == 1 ? -1 : 1;
                    int old = position;
                    position = Math.Clamp(old - Math.Sign(delta) * distance, 0, end);
                    if (commands.Count > 2 && position > old) travelled.Add(position - old);
                    return true;
                },
                ShowStripAsync = (strip, _) => { added.Add(strip.Height); return Task.CompletedTask; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var first = Read();
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(
                area, driver, null!, CancellationToken.None);
            if (removedLine)
            {
                Check(commands.SequenceEqual(new[] { -120, 120, -60, 60, -30 }) &&
                    result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap && result.FrameCount == 1 &&
                    added.Count == 0 && ScrollingCaptureService.FramesIdentical(first, result.Image),
                    $"Reject a disappearing reply below the join on 100, 50 and 25px moves ({result.FrameCount}, {result.EndReason})");
                continue;
            }
            Check(commands.Take(3).SequenceEqual(new[] { -120, 120, -60 }),
                "The 800px overshoot is reversed before a smaller wheel request");
            if (reflow)
            {
                Check(result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap && result.FrameCount == 1 &&
                    added.Count == 0 && ScrollingCaptureService.FramesIdentical(first, result.Image),
                    $"A 51px inserted reply prevents stitching through reflow ({result.FrameCount}, {result.EndReason})");
                continue;
            }
            Check(position == end && result.Height == page.Height && result.FrameCount == travelled.Count + 1 &&
                result.EndReason == ScrollingCaptureEndReason.ScrollingStalled && added.SequenceEqual(travelled) &&
                travelled.FirstOrDefault() == 50 && travelled.Distinct().Count() >= 3,
                $"Recover every measured step after overshoot ({string.Join(",", added)}, {result.EndReason})");
            // Expected pixels are the original document plus exactly the
            // initial fade and the final composer, never an intermediate copy.
            using var last = Read();
            using var expected = (Bitmap)page.Clone();
            using var top = first.Clone(new Rectangle(0, 0, width, fade), page.PixelFormat);
            using var bottom = last.Clone(new Rectangle(0, composer, width, height - composer), page.PixelFormat);
            using (var g = Graphics.FromImage(expected))
            {
                g.DrawImageUnscaled(top, 0, 0);
                g.DrawImageUnscaled(bottom, 0, end + composer);
            }
            Check(ScrollingCaptureService.FramesIdentical(expected, result.Image),
                "Retain the first fade once, restore every covered line and preserve both exposed side margins");
        }
        completedGroups.Add("Faded chat with rounded composer, unequal steps, rollback and reflow rejection");
    }
}
