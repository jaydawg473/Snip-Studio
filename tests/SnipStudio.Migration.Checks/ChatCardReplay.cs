using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Offline replay of the 794 x 712 review screenshot. The source contains
    // only one view. Simulate subsequent views without saving any user pixels.
    private static int CheckChatCardReplay(string file)
    {
        try
        {
            using var source = new Bitmap(file);
            if (source.Size != new Size(794, 712)) return 2;
            const int x = 229, y = 241, width = 335, height = 375, footerTop = 338;
            const PixelFormat format = PixelFormat.Format32bppRgb;
            int[] positions = [0, 53, 139, 227];
            int travel = positions[^1], stride = width * 4;
            var box = new Rectangle(0, 0, width, 174);
            using var chat = source.Clone(new Rectangle(x, y, width, 314), format);
            using var footer = source.Clone(new Rectangle(x, y + footerTop, width, height - footerTop), format);
            var button = new Point(157, 315);
            using var arrow = source.Clone(new Rectangle(x + button.X, y + button.Y, 16, 15), format);
            using var page = new Bitmap(width, height + travel, format);
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 9, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawImageUnscaled(chat, 0, 0);
                // Continue with distinct snippets and a new label at each
                // wheel stop. The down button conceals part of each label.
                string[] labels = ["Inspect changed files", "Compare captured rows",
                    "Review the join", "Save the complete capture"];
                for (int i = 0; i < positions.Length; i++)
                    g.DrawString(labels[i], font, Brushes.Black, 137, button.Y + positions[i] + 1);
                foreach (var (from, rows, to) in new[] { (22, 29, 333), (101, 55, 390), (43, 43, 485) })
                {
                    using var band = chat.Clone(new Rectangle(0, from, width, rows), format);
                    g.DrawImageUnscaled(band, 0, to);
                }
            }

            // Quarter-pixel vertical phase change in moving content only.
            // Preserve a second clean oracle for this rasterization, since
            // the stitcher may choose any verified seam inside the overlap.
            byte[] clean = ReadRgb(page), blended = (byte[])clean.Clone();
            for (int k = 0; k < clean.Length - stride; k++)
                blended[k] = (byte)((3 * clean[k] + clean[k + stride] + 2) / 4);
            using var phased = new Bitmap(width, page.Height, format);
            var data = phased.LockBits(new Rectangle(Point.Empty, phased.Size), ImageLockMode.WriteOnly, format);
            try
            {
                for (int row = 0; row < phased.Height; row++)
                    Marshal.Copy(blended, row * stride, data.Scan0 + row * data.Stride, stride);
            }
            finally { phased.UnlockBits(data); }

            bool plain = Replay(false, false);
            bool fractional = Replay(true, false);
            bool rejected = Replay(false, true);
            return plain && fractional && rejected ? 0 : 1;

            byte[] ReadRgb(Bitmap image)
            {
                if (image.Width != width) throw new ArgumentException();
                byte[] bytes = new byte[stride * image.Height];
                var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, format);
                try
                {
                    for (int row = 0; row < image.Height; row++)
                        Marshal.Copy(bits.Scan0 + row * bits.Stride, bytes, row * stride, stride);
                }
                finally { image.UnlockBits(bits); }
                // Ignore unused alpha on desktop RGB bitmaps.
                for (int k = 3; k < bytes.Length; k += 4) bytes[k] = 255;
                return bytes;
            }

            bool Replay(bool subpixel, bool replaced)
            {
                int index = 0, reversals = 0, fallback = 0;
                long clock = 0;
                var offsets = new List<int>();
                var driver = new ScrollingCaptureDriver
                {
                    ReadFrame = () => { fallback++; return page.Clone(box, format); },
                    ReadFullView = () =>
                    {
                        var body = subpixel && index % 2 == 1 ? phased : page;
                        var frame = body.Clone(new Rectangle(0, positions[index], width, height), format);
                        using var g = Graphics.FromImage(frame);
                        if (replaced && index != 0) g.Clear(Color.White);
                        g.DrawImageUnscaled(footer, 0, footerTop);
                        if (index < positions.Length - 1) g.DrawImageUnscaled(arrow, button);
                        return frame;
                    },
                    ScrollWheel = delta =>
                    {
                        if (delta > 0) reversals++;
                        index = Math.Clamp(index - Math.Sign(delta), 0, positions.Length - 1);
                        return true;
                    },
                    ShowStripAsync = (strip, _) => { offsets.Add(strip.Height); return Task.CompletedTask; },
                    CheckInterruption = () => null!,
                    DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                    ElapsedMilliseconds = () => clock
                };
                var service = new ScrollingCaptureService { FindVisibleBottom = VisibleTextExtent.FindBottom };
                using var result = service.CaptureSessionAsync(box, driver, null!, CancellationToken.None).GetAwaiter().GetResult();
                int selected = box.Height + (replaced ? 0 : travel), lastLine = travel + button.Y + 14;
                int selectedRows = MatchingRows(result.Image, selected);
                int extendedRows = replaced ? 0 : MatchingRows(result.VisibleExtension, lastLine);
                bool pass = fallback == 0 && result.Image.Height == selected && selectedRows == selected &&
                    (replaced
                        ? reversals > 0 && offsets.Count == 0 && result.FrameCount == 1 &&
                            result.EndReason == ScrollingCaptureEndReason.NoReliableOverlap
                        : result.FrameCount == positions.Length && index == positions.Length - 1 &&
                            result.EndReason == ScrollingCaptureEndReason.ScrollingStalled &&
                            offsets.SequenceEqual(positions.Skip(1).Select((p, i) => p - positions[i])) &&
                            extendedRows == lastLine);
                string name = replaced ? "changed" : subpixel ? "fractional" : "integer";
                Console.WriteLine($"chat-card-{name} pass={pass} views={result.FrameCount} reversals={reversals} " +
                    $"selectedRGBRows={selectedRows}/{selected} extendedRGBRows={extendedRows}/{(replaced ? 0 : lastLine)}");
                return pass;

                int MatchingRows(Bitmap? output, int rows)
                {
                    if (output == null || output.Width != width || output.Height < rows) return 0;
                    var rgb = ReadRgb(output);
                    int matched = 0;
                    for (int k = 0; k < rows * stride; k += stride)
                    {
                        var row = rgb.AsSpan(k, stride);
                        if (row.SequenceEqual(clean.AsSpan(k, stride)) ||
                            (subpixel && row.SequenceEqual(blended.AsSpan(k, stride)))) matched++;
                    }
                    return matched;
                }
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("chat-card pass=False");
            return 2;
        }
    }
}
