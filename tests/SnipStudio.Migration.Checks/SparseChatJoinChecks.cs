using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckSparseChatJoinAsync()
    {
        const int width = 973, height = 426, step = 120, end = step * 2;
        var area = new Rectangle(0, 0, width, height);
        using var font = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel);
        using var page = new Bitmap(width, height + end, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString("Ready for another capture?", font, Brushes.Black, 37, 44);
            // Exactly one distinctive short line survives each 120px jump.
            g.DrawString("Which view shows the final line?", font, Brushes.DarkSlateGray, 581, 226);
            g.DrawString("The last tab has the full conversation.", font, Brushes.Black, 37, 454);
            g.DrawString("I can see it now.", font, Brushes.DarkSlateGray, 632, 574);
        }

        foreach (bool fixedBars in new[] { false, true })
        {
            int offset = 0;
            long clock = 0;
            void DrawBars(Bitmap image)
            {
                using var g = Graphics.FromImage(image);
                g.FillRectangle(Brushes.AliceBlue, 0, 0, width, 32);
                g.DrawString("Conversation history", font, Brushes.Black, 36, 5);
                g.FillRectangle(Brushes.WhiteSmoke, 0, image.Height - 32, width, 32);
                g.DrawString("Write a message", font, Brushes.Black, 36, image.Height - 27);
            }
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    var frame = page.Clone(new Rectangle(0, offset, width, height), page.PixelFormat);
                    if (fixedBars)
                    {
                        DrawBars(frame);
                        using var g = Graphics.FromImage(frame);
                        g.FillRectangle(Brushes.Gainsboro, width - 2, 32, 2, height - 64);
                        g.FillRectangle(Brushes.DimGray, width - 2, 39 + offset, 2, 64);
                    }
                    return frame;
                },
                ScrollWheel = delta =>
                {
                    // An application that moves one full row regardless of wheel magnitude.
                    offset = Math.Clamp(offset - Math.Sign(delta) * step, 0, end);
                    return true;
                },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(area, driver, null!, CancellationToken.None);
            string name = fixedBars ? "fixed header, composer and scrollbar" : "white margins";
            Check(result.FrameCount == 3 && result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                result.Image.Size == page.Size && offset == end,
                $"A 973 x 426 chat advances twice across single-line overlaps with {name}. Got {result.FrameCount} views and {result.EndReason}");
            using var source = (Bitmap)page.Clone();
            if (fixedBars) DrawBars(source);
            // Only the two moving scrollbar columns are dynamic. Include both fixed bars.
            var content = new Rectangle(0, 0, fixedBars ? width - 2 : width, page.Height);
            using var expected = source.Clone(content, page.PixelFormat);
            using var actual = result.Image.Clone(content, page.PixelFormat);
            Check(ScrollingCaptureService.FramesIdentical(expected, actual),
                $"Keep every line, margin and fixed control exactly once in a sparse chat with {name}");
        }

        // Redraw the one shared line between positions. In the second pair
        // the only usable line lies in the lower quarter of the first view.
        using (var phased = BlendAdjacentChatRows(page))
        {
            int position = 0;
            long clock = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () => (position == step ? phased : page).Clone(
                    new Rectangle(0, position, width, height), page.PixelFormat),
                ScrollWheel = delta =>
                {
                    position = Math.Clamp(position - Math.Sign(delta) * Math.Abs(delta), 0, end);
                    return true;
                },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(area, driver, null!, CancellationToken.None);
            Check(position == end && result.Height == page.Height &&
                result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                FirstMismatchedChatRow(page, phased, result.Image, page.Height) == -1,
                $"Keep all lines through alternating sparse redraws ({result.FrameCount} views, {result.EndReason})");
        }

        async Task CheckRefusedAsync(int deltaY, bool changeContent)
        {
            long clock = 0;
            int offset = 0;
            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = () =>
                {
                    var frame = page.Clone(new Rectangle(0, offset, width, height), page.PixelFormat);
                    if (changeContent && offset != 0)
                    {
                        using var graphics = Graphics.FromImage(frame);
                        graphics.DrawString("This new line must not disappear.", font, Brushes.Black, 41, 70);
                    }
                    return frame;
                },
                ScrollWheel = delta => { offset = delta < 0 ? deltaY : 0; return true; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var expected = driver.ReadFrame();
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(area, driver, null!, CancellationToken.None);
            Check(result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap && result.FrameCount == 1 &&
                ScrollingCaptureService.FramesIdentical(expected, result.Image),
                changeContent ? "Reject reflow near a matching line" : "Reject ambiguous repetitions through the capture loop");
        }
        await CheckRefusedAsync(step, true);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            for (int y = 16; y < page.Height; y += 90)
                g.DrawString("Show more files", font, Brushes.Black, 37, y);
        }
        await CheckRefusedAsync(135, false);
        using var first = page.Clone(area, page.PixelFormat);
        using var second = page.Clone(new Rectangle(0, 135, width, height), page.PixelFormat);
        using var session = new ScrollingStitchSession(first) { PredictedOffset = 135 };
        var rejected = session.Append(second);
        using var preserved = session.BuildImage();
        Check(rejected.Status == ScrollingAppendStatus.NoReliableOverlap && session.FrameCount == 1 &&
            ScrollingCaptureService.FramesIdentical(first, preserved),
            "Identical sparse lines align equally at 45 and 135 pixels. Preserve the original view");
        completedGroups.Add("973 x 426 sparse chat, single-line joins, fixed frame, scrolling thumb and ambiguous rows");
    }
}
