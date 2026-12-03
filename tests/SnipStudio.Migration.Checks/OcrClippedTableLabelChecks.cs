using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckClippedTableLabelRecovery()
    {
        var size = new Size(260, 180);
        var pixels = new byte[size.Width * size.Height];
        Array.Fill(pixels, (byte)255);
        var primary = new TextRecognitionResult { Available = true, RawText = "Unmodified OCR evidence" };
        var header = Line("Type", Word("Type", 100, 8, 25, 12));
        primary.Lines.Add(header);
        var correctedRows = new[] { AddRow(35), AddRow(62), AddRow(89) };
        TextLineRegion protectedRow = AddRow(116);
        TextLineRegion different = AddRow(143, different: true);
        primary.ProtectedGraphics.Add(protectedRow.Words[1].Bounds);
        primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        TextLineRegion[] original = primary.Lines.ToArray();
        RectangleF[] bounds = original.SelectMany(line => line.Words.Select(word => word.Bounds)).ToArray();

        primary.Lines.RemoveAt(0);
        Check(OfflineOcrEngine.FindClippedTableLabel(primary, size, pixels, CancellationToken.None) is null,
            "Matching truncated text without a Type header is never treated as a table-label candidate");
        primary.Lines.Insert(0, header);

        var plan = OfflineOcrEngine.FindClippedTableLabel(primary, size, pixels, CancellationToken.None);
        Check(plan is { Crop: { X: 96, Y: 32, Width: 116, Height: 17 } } && plan.Copies.SequenceEqual(correctedRows),
            "The Type candidate requires identical source pixels and excludes protected and different crops");

        var first = Reply("gap-anchor", 116, Variant("extens.…", .972, 3), Variant("extens..", .963, 2),
            Variant("extens….", .958, 2), Variant("extens...", .957, 2));
        string? stem = OfflineOcrEngine.ReadClippedTableLabelStem(plan!.Representative, plan.Crop, first);
        Check(stem == "extens", "Weighted first model votes corroborate the letters despite alternate clipping-dot tokenization");
        var disagreeingFirst = Reply("gap-anchor", 116, Variant("extens...", .99, 5), Variant("exters...", .96, 3));
        Check(OfflineOcrEngine.ReadClippedTableLabelStem(plan.Representative, plan.Crop, disagreeingFirst) is null,
            "First model alternatives that disagree on a letter cannot vote for a table correction");

        var otherStem = Reply("gap-row", 310, Variant("exters...", .999, 6));
        var otherMarker = Reply("gap-row", 310, Variant("extens…", .999, 6));
        var proof = Reply("gap-row", 310, Variant("extens...", .999, 6));
        Check(OfflineOcrEngine.MergeClippedTableLabel(primary, size, pixels, plan, stem!, otherStem,
                  CancellationToken.None) == 0 &&
              OfflineOcrEngine.MergeClippedTableLabel(primary, size, pixels, plan, stem!, otherMarker,
                  CancellationToken.None) == 0,
            "Second model must independently confirm letters and the original terminal marker");
        Expect<OperationCanceledException>(() => OfflineOcrEngine.MergeClippedTableLabel(primary, size, pixels, plan,
            stem!, proof, new CancellationToken(canceled: true)), "Cancellation stops before rewriting repeated labels");
        Check(correctedRows.All(line => line.Text == "Application eRens..."),
            "Disagreement and cancellation leave every cropped label unchanged");
        Check(OfflineOcrEngine.MergeClippedTableLabel(primary, size, pixels, plan, stem!, proof,
                  CancellationToken.None) == 3 &&
              correctedRows.All(line => line.Text == "Application extens..." && line.Words[1].Text == "extens...") &&
              protectedRow.Text == "Application eRens..." && different.Text == "Application eRens..." &&
              primary.Lines.SequenceEqual(original) && primary.RawText == "Unmodified OCR evidence" &&
              primary.Lines.SelectMany(line => line.Words).Select(word => word.Bounds).SequenceEqual(bounds),
            "Verified visible Type letters update identical repeats while preserving dots, word positions, rows and raw OCR");

        TextLineRegion AddRow(int y, bool different = false)
        {
            primary.Lines.Add(Line("Example.dll", Word("Example.dll", 22, y, 60, 12)));
            var row = Line("Application eRens...", Word("Application", 100, y, 60, 12), Word("eRens...", 165, y + 1, 40, 8));
            primary.Lines.Add(row);
            for (int x = 100; x < 205; x++)
                if (x != 162 && x % 3 != 0)
                    for (int line = 1; line < 8; line++) pixels[(y + line) * size.Width + x] = 80;
            if (different) pixels[(y + 2) * size.Width + 178] = 180;
            return row;
        }

        static OfflineOcrEngine.Response Reply(string kind, int width, params OfflineOcrEngine.Row[] rows) =>
            new(kind, new OfflineOcrEngine.Box(0, 0, width, 17), rows);

        static OfflineOcrEngine.Row Variant(string suffix, double confidence, int votes) =>
            new("Application " + suffix, new OfflineOcrEngine.Box(2, 2, 112, 13),
                [new OfflineOcrEngine.Word("Application", new OfflineOcrEngine.Box(4, 3, 61, 12)),
                 new OfflineOcrEngine.Word(suffix, new OfflineOcrEngine.Box(69, 4, 41, 8))], confidence, votes);

        static TextWordRegion Word(string text, int x, int y, int width, int height) =>
            new() { Text = text, Bounds = new RectangleF(x, y, width, height) };

        static TextLineRegion Line(string text, params TextWordRegion[] words)
        {
            var line = new TextLineRegion { Text = text, Bounds = words.Select(word => word.Bounds).Aggregate(RectangleF.Union) };
            line.Words.AddRange(words);
            return line;
        }
    }
}
