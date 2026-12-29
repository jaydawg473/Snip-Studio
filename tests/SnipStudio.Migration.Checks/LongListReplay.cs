using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio;

internal static partial class Program
{
    // Opt-in offline replay. Input pixels and filenames never leave memory.
    private static int CheckLongListReplay(string file)
    {
        try
        {
            using var input = new Bitmap(file);
            if ((long)input.Width * input.Height > 16_000_000 ||
                input.Width < ScrollingCaptureService.MinimumWidth ||
                input.Height < ScrollingCaptureService.MinimumHeight ||
                input.Width > ScrollingStitchSession.MaximumWidth ||
                input.Height > ScrollingStitchSession.MaximumHeight) return 2;

            const PixelFormat rgb = PixelFormat.Format32bppRgb;
            using var source = new Bitmap(input.Width, input.Height, rgb);
            using (var g = Graphics.FromImage(source))
            {
                g.Clear(Color.White);
                g.DrawImageUnscaled(input, 0, 0);
            }
            // Include exact multiples of the repeated 31-pixel row pattern,
            // irregular moves that split rows, and a final bottom-clipped move.
            bool compact = Replay(450, [31, 93, 217, 279, 173, 310, 248, 205]);
            bool tall = Replay(930, [31, 155, 403, 558, 421, 589, 496, 347]);
            return compact && tall ? 0 : 1;

            bool Replay(int target, int[] steps)
            {
                int height = Math.Min(target, Math.Max(ScrollingCaptureService.MinimumHeight, source.Height * 3 / 4));
                int end = source.Height - height;
                // Keep even very tall inputs within the application's frame cap.
                int minimum = Math.Max(1, (end + ScrollingStitchSession.MaximumFrames - 2) /
                    (ScrollingStitchSession.MaximumFrames - 1));
                var positions = new List<int> { 0 };
                var expected = new List<int>();
                int requested = 0;
                while (positions[^1] < end)
                {
                    requested = Math.Clamp(steps[expected.Count % steps.Length], minimum, height * 7 / 10);
                    int next = Math.Min(end, positions[^1] + requested);
                    expected.Add(next - positions[^1]);
                    positions.Add(next);
                }

                int index = 0;
                long clock = 0;
                var actual = new List<int>();
                var driver = new ScrollingCaptureDriver
                {
                    ReadFrame = () => source.Clone(new Rectangle(0, positions[index], source.Width, height), rgb),
                    ScrollWheel = delta =>
                    {
                        index = Math.Clamp(index - Math.Sign(delta), 0, positions.Count - 1);
                        return true;
                    },
                    ShowStripAsync = (strip, _) => { actual.Add(strip.Height); return Task.CompletedTask; },
                    CheckInterruption = () => null!,
                    DelayAsync = (ms, _) => { clock += ms; return Task.CompletedTask; },
                    ElapsedMilliseconds = () => clock
                };
                var timer = Stopwatch.StartNew();
                using var result = new ScrollingCaptureService().CaptureSessionAsync(
                    new Rectangle(0, 0, source.Width, height), driver, null!, CancellationToken.None).GetAwaiter().GetResult();
                timer.Stop();
                bool exact = ScrollingCaptureService.FramesIdentical(source, result.Image);
                bool offsets = expected.SequenceEqual(actual);
                bool pass = exact && offsets && result.FrameCount == positions.Count && positions[index] == end &&
                    result.EndReason == ScrollingCaptureEndReason.ScrollingStalled;
                Console.WriteLine($"long-list pass={pass} height={height} views={result.FrameCount}/{positions.Count} " +
                    $"rows={result.Height}/{source.Height} offsets={offsets} finalStep={actual.LastOrDefault()}/{requested} " +
                    $"exactRGB={exact} elapsedMs={timer.ElapsedMilliseconds}");
                return pass;
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("long-list pass=False");
            return 2;
        }
    }
}
