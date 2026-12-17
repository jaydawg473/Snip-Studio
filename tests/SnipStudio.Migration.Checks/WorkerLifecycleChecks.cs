using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Reflection;
using System.Text.Json;
using SnipStudio.WinUI.Backend;
using Engine = SnipStudio.WinUI.Backend.OfflineOcrEngine;

internal static partial class Program
{
    // Separate opt-in check for the signed distribution with verified OCR assets.
    private static async Task<int> CheckWorkerLifecycle(string output)
    {
        if (Directory.Exists(output)) throw new IOException("Choose a fresh output directory.");
        Directory.CreateDirectory(output);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var field = typeof(Engine).GetField("activeWorker", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? Current() => field.GetValue(null);
        using var image = new Bitmap(460, 138);
        using (var g = Graphics.FromImage(image))
        // Use proportional type to exercise the worker, even when the fixed-pitch
        // reader could otherwise verify the whole sample without a child process.
        using (var font = new Font("Segoe UI", 18, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString("int sample = 42;\nif (sample >= 10) {\n    stream.Write(sample);\n}", font,
                Brushes.Black, 16, 8, StringFormat.GenericTypographic);
        }
        async Task<double> CheckRead()
        {
            var stopwatch = Stopwatch.StartNew();
            var read = await Engine.RecognizeAsync(image, deadline.Token);
            Check(read.Available && read.IndependentRegions > 0 && read.Text.Contains("sample") &&
                !read.Message.Contains("unavailable") && !read.Message.Contains("time limit"), "Read with both engines");
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        double cold = await CheckRead();
        var original = Current();
        Check(original != null, "Worker remains available for the next capture");
        double warm = await CheckRead();
        Check(ReferenceEquals(original, Current()), "Warm recognition reused the same worker");
        await Task.Delay(5500, deadline.Token);
        Check(Current() == null, "Idle worker released");
        using (var probe = File.Open(Path.Combine(AppContext.BaseDirectory, "ocr", "worker.cjs"),
            FileMode.Open, FileAccess.Read, FileShare.None)) Check(probe.CanRead, "Bundle file lock released");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var pending = Engine.RecognizeAsync(image, cancel.Token);
        while (Current() == null && !pending.IsCompleted)
            await Task.Delay(10, deadline.Token);
        Check(!pending.IsCompleted && Current() != null, "Cancel a newly launched worker while processing");
        cancel.Cancel();
        bool canceled = false;
        try { await pending; }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && Current() == null, "Canceled operation discarded the reply pipe");
        double recovery = await CheckRead();
        Check(!ReferenceEquals(original, Current()), "Restart after cancellation");
        var report = new { Passed = true, Assertions = assertions, ColdMs = cold, WarmMs = warm, RecoveryMs = recovery };
        File.WriteAllText(Path.Combine(output, "lifecycle.json"), JsonSerializer.Serialize(report));
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }
}
