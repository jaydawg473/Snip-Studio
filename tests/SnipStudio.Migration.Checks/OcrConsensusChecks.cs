using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;
using OcrRow = SnipStudio.WinUI.Backend.OfflineOcrEngine.Row;
using OcrBox = SnipStudio.WinUI.Backend.OfflineOcrEngine.Box;

internal static partial class Program
{
    private static void CheckOcrConsensus()
    {
        static OcrRow Read(string text, int x = 10, int y = 8)
        {
            var box = new OcrBox(x, y, 46, 12);
            return new(text, box, [new(text, box)], 1, 1);
        }

        static TextRecognitionResult Source(params string[] words)
        {
            string value = string.Join("   ", words);
            var result = new TextRecognitionResult { Available = true, Text = value, RawText = value };
            var line = new TextLineRegion { Text = value, Bounds = new(10, 8, words.Length * 60 - 14, 12) };
            for (int i = 0; i < words.Length; i++)
                line.Words.Add(new TextWordRegion { Text = words[i], Bounds = new(10 + 60 * i, 8, 46, 12) });
            result.Lines.Add(line);
            return result;
        }

        var text = Source("plaant", "plaant", "brnch", "limbs");
        var line = text.Lines.Single();
        var geometry = line.Words.Select(w => w.Bounds).ToArray();
        OcrRow[] model = [Read("plaant"), Read("plant", 70), Read("branch", 130), Read("limbs", 190)];
        Check(OfflineOcrEngine.FindDisagreements(text, model, default).SequenceEqual(geometry[1..3]),
            "Only mismatched ink with a plausible single-letter change needs a reread");
        OcrRow[] retries = [Read("plant", 69), Read("branch", 130, 9), Read("branch", 131), Read("plant", 70)];
        Check(OfflineOcrEngine.ReconcileWords(text, model, retries, default) == 2 &&
            text.Text == "plaant   plant   branch   limbs" && line.Text == text.Text &&
            line.Words.Select(w => w.Text).SequenceEqual(["plaant", "plant", "branch", "limbs"]) &&
            text.RawText == "plaant   plaant   brnch   limbs" && geometry.SequenceEqual(line.Words.Select(w => w.Bounds)),
            "Reconcile insertion and deletion at the exact occurrences, retaining spacing, raw result and word geometry");
        Check(OfflineOcrEngine.ReconcileWords(text, model, retries, default) == 0,
            "Applying the same model and crop evidence twice is idempotent");

        var record = Source("plunt");
        var independent = Read("plant") with { Confidence = .95, Agreement = 3 };
        var first = Read("plant");
        var second = Read("plant");
        int Merge(OcrRow[] reads, params OcrRow[] views) =>
            OfflineOcrEngine.ReconcileWords(record, reads, views, default);
        Check(Merge([], first, second) == 0 && Merge([independent], first) == 0 &&
            Merge([independent], first, first) == 0 && Merge([independent], first, Read("plant", 10, 24)) == 0,
            "The same retry, a different row or a missing model vote cannot establish consensus");
        Check(Merge([independent], first, second, Read("plunt")) == 0 &&
            Merge([independent, Read("plunt")], first, second) == 0,
            "A competing aligned reading blocks a change");
        Check(Merge([independent with { Confidence = .949 }], first, second) == 0 &&
            Merge([independent with { Confidence = double.NaN }], first, second) == 0 &&
            Merge([independent with { Words = [new("plant", new(10, 8, 90, 12))] }], first, second) == 0 &&
            Merge([independent with { Text = "different" }], first, second) == 0,
            "Discard weak, invalid, out-of-row or inconsistent model output");
        record.ProtectedGraphics.Add(new RectangleF(18, 11, 3, 4));
        Check(Merge([independent], first, second) == 0, "Protected graphics veto word replacement");
        record.ProtectedGraphics.Clear();
        record.Lines[0].RecognitionClipBounds = new RectangleF(0, 0, 64, 24);
        Check(Merge([independent], first, second) == 0, "Previously verified clipped words remain intact");
        record.Lines[0].RecognitionClipBounds = RectangleF.Empty;
        Expect<OperationCanceledException>(() => OfflineOcrEngine.ReconcileWords(record, [independent],
            [first, second], new CancellationToken(true)), "Canceled consensus leaves all native fields untouched");
        Check(record.Text == "plunt" && Merge([independent], first, second) == 1 && record.Text == "plant",
            "A single differing letter needs independent recognition and two agreeing aligned Windows views");

        foreach (var (original, suggested) in new[] { ("0007", "O007"), ("3.00", "8.00"), ("APPB", "APPE"),
            ("aBcd", "abcd"), ("user.txt", "user.tst"), ("blue", "glow"), ("café", "cafe") })
        {
            record = Source(original);
            Check(Merge([Read(suggested)], Read(suggested), Read(suggested)) == 0 && record.Text == original,
                "Consensus cannot rewrite a quantity, identifier, non-ASCII text or unsupported edit: " + original);
        }
    }
}
