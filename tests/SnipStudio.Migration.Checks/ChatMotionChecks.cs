using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using SnipStudio;

internal static partial class Program
{
    private static async Task CheckChatMotionAsync()
    {
        const int width = 833, height = 931, composer = 831, arrow = 789;
        int[] positions = [0, 99, 199, 298, 398, 497, 597];
        const PixelFormat format = PixelFormat.Format32bppRgb;
        using var page = new Bitmap(width, height + positions[^1], format);
        using var body = new Font("Segoe UI", 15, GraphicsUnit.Pixel);
        using var heading = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var code = new Font("Consolas", 14, GraphicsUnit.Pixel);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString("Review the report", heading, Brushes.Black, 42, 20);
            g.FillRectangle(Brushes.WhiteSmoke, 311, 92, 478, 51);
            g.DrawString("Can I export my notes without the sidebar?", body, Brushes.Black, 330, 106);
            g.DrawString("Select the moving area.", heading, Brushes.Black, 42, 185);
            g.DrawString("•   Choose a starting line and keep the desired width.", body, Brushes.Black, 51, 216);
            g.DrawString("•   Review the final section before exporting.", body, Brushes.Black, 51, 241);
            // A large gap leaves the two groups of anchors widely separated.
            g.DrawString("An example with a counter", heading, Brushes.Black, 42, 511);
            g.FillRectangle(Brushes.WhiteSmoke, 42, 549, 746, 210);
            g.DrawString("Example.cs", body, Brushes.Gray, 56, 556);
            string[] lines = ["int count = 0;", "foreach (var item in items)", "{",
                "    if (item.IsVisible) count++;", "}", "Console.WriteLine(count);"];
            for (int i = 0; i < lines.Length; i++)
                g.DrawString(lines[i], code, Brushes.MidnightBlue, 66, 589 + 23 * i);
            string[] phases = ["Open the list", "Select the folder", "Check the report",
                "Export a copy", "Verify the rows", "Review the last line", "Done"];
            for (int i = 0; i < phases.Length; i++)
            {
                int y = positions[i] + arrow;
                g.DrawString($"Step {i + 1:D2}    {phases[i]}", body, Brushes.Black, 386, y - 10);
                g.DrawString($"There are {19 - i} visible rows in this group.", body, Brushes.Black, 42, y + 21);
            }
        }

        // Two possible rasterizations of the same document. The oracle checks
        // every output scanline against both at its exact document coordinate.
        using var shifted = BlendAdjacentChatRows(page);
        foreach (string motion in new[] { "scroll", "scramble", "reflow", "sideways" })
        {
            int index = 0;
            long clock = 0;
            var increments = new List<int>();
            Bitmap Read()
            {
                var source = index % 2 == 0 ? page : shifted;
                var area = new Rectangle(0, positions[index], width, height);
                var frame = source.Clone(area, format);
                if (index > 0 && motion == "scramble") frame.RotateFlip(RotateFlipType.RotateNoneFlipY);
                using var g = Graphics.FromImage(frame);
                if (index > 0 && motion == "reflow")
                {
                    // The opening paragraph moved normally, but an insertion
                    // above the code card changed every line below it.
                    g.DrawImageUnscaled(source, 0, 39 - positions[index]);
                    g.DrawImage(source, new Rectangle(0, 0, width, 217),
                        new Rectangle(0, positions[index], width, 217), GraphicsUnit.Pixel);
                    g.DrawString("A new reply arrived during capture.", body, Brushes.Black, 54, 278);
                }
                if (index > 0 && motion == "sideways") g.DrawImageUnscaled(source, 11, -positions[index]);
                // The controls are composed after the document scrolls.
                for (int row = 1; row <= 8; row++)
                {
                    using var shadow = new SolidBrush(Color.FromArgb((9 - row) * 3, 0, 0, 0));
                    g.FillRectangle(shadow, 42, composer - row, 746, 1);
                }
                g.FillRectangle(Brushes.White, 0, composer, width, height - composer);
                g.DrawRectangle(Pens.LightGray, 42, composer, 746, 95);
                g.DrawString("Type a message", body, Brushes.Gray, 58, composer + 11);
                g.DrawString("+     Attach    •    Preview", body, Brushes.DimGray, 58, composer + 58);
                g.FillEllipse(Brushes.Black, 736, composer + 55, 28, 28);
                if (index < positions.Length - 1)
                {
                    const int x = width / 2;
                    g.FillEllipse(Brushes.White, x - 16, arrow - 16, 32, 32);
                    g.DrawEllipse(Pens.Silver, x - 16, arrow - 16, 32, 32);
                    g.DrawLine(Pens.Black, x, arrow - 8, x, arrow + 7);
                    g.DrawLine(Pens.Black, x - 6, arrow + 1, x, arrow + 7);
                    g.DrawLine(Pens.Black, x + 6, arrow + 1, x, arrow + 7);
                    g.FillRectangle(Brushes.White, 635, 741, 109, 25);
                    g.DrawRectangle(Pens.Silver, 635, 741, 109, 25);
                    g.DrawString("Copy   Reply", body, Brushes.DimGray, 639, 743);
                }
                return frame;
            }

            var driver = new ScrollingCaptureDriver
            {
                ReadFrame = Read,
                ScrollWheel = delta =>
                {
                    index = Math.Clamp(index - Math.Sign(delta), 0, positions.Length - 1);
                    return true;
                },
                ShowStripAsync = (strip, _) => { increments.Add(strip.Height); return Task.CompletedTask; },
                CheckInterruption = () => null!,
                DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                ElapsedMilliseconds = () => clock
            };
            using var first = Read();
            using var result = await new ScrollingCaptureService().CaptureSessionAsync(
                new Rectangle(0, 0, width, height), driver, null!, CancellationToken.None);
            if (motion != "scroll")
            {
                Check(result.FrameCount == 1 && increments.Count == 0 &&
                    result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap &&
                    ScrollingCaptureService.FramesIdentical(first, result.Image),
                    $"Reject {motion} while preserving the first chat view ({result.FrameCount}, {result.EndReason})");
                continue;
            }
            Check(result.FrameCount == positions.Length && result.Height == page.Height &&
                result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                increments.SequenceEqual(positions.Skip(1).Select((p, i) => p - positions[i])),
                $"Subpixel chat movement preserves each 99/100 px step ({string.Join(",", increments)}, {result.EndReason})");
            // Only the last composer's eight-pixel shadow and controls are
            // excluded. The arrow and hover buttons have faded at the end.
            int badRow = FirstMismatchedChatRow(page, shifted, result.Image, positions[^1] + composer - 8);
            Check(badRow < 0, $"No double, missing or covered chat rows (first mismatch {badRow})");
        }
        completedGroups.Add("833 x 931 chat with fractional redraw, floating controls, code and rejected content changes");
    }

    private static Bitmap BlendAdjacentChatRows(Bitmap source)
    {
        var blended = (Bitmap)source.Clone();
        var area = new Rectangle(Point.Empty, source.Size);
        var bits = blended.LockBits(area, ImageLockMode.ReadWrite, PixelFormat.Format32bppRgb);
        try
        {
            var row = new byte[source.Width * 4];
            var next = new byte[row.Length];
            for (int y = 0; y + 1 < source.Height; y++)
            {
                var start = IntPtr.Add(bits.Scan0, y * bits.Stride);
                Marshal.Copy(start, row, 0, row.Length);
                Marshal.Copy(IntPtr.Add(start, bits.Stride), next, 0, row.Length);
                for (int i = 0; i < row.Length; i++) row[i] = (byte)((4 * row[i] + next[i] + 2) / 5);
                Marshal.Copy(row, 0, start, row.Length);
            }
        }
        finally { blended.UnlockBits(bits); }
        return blended;
    }

    private static int FirstMismatchedChatRow(Bitmap page, Bitmap shifted, Bitmap output, int height)
    {
        var area = new Rectangle(0, 0, page.Width, height);
        var a = page.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var b = shifted.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var c = output.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var first = new int[page.Width];
            var second = new int[page.Width];
            var actual = new int[page.Width];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(a.Scan0, y * a.Stride), first, 0, first.Length);
                Marshal.Copy(IntPtr.Add(b.Scan0, y * b.Stride), second, 0, second.Length);
                Marshal.Copy(IntPtr.Add(c.Scan0, y * c.Stride), actual, 0, actual.Length);
                bool matchesFirst = true, matchesSecond = true;
                for (int x = 0; x < first.Length; x++)
                {
                    matchesFirst &= ((actual[x] ^ first[x]) & 0xFFFFFF) == 0;
                    matchesSecond &= ((actual[x] ^ second[x]) & 0xFFFFFF) == 0;
                    if (!matchesFirst && !matchesSecond) return y;
                }
            }
            return -1;
        }
        finally
        {
            output.UnlockBits(c);
            shifted.UnlockBits(b);
            page.UnlockBits(a);
        }
    }
}
