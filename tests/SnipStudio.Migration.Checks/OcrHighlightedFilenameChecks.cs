using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckHighlightedFilenameRecovery()
    {
        const string damaged = "DraftPack-O.7.2- Setu p —e";
        const string exact = "DraftPack-0.7.2-Setup.exe";
        var size = new Size(600, 180);
        var original = new TextLineRegion { Text = damaged, Bounds = new RectangleF(36, 21, 136, 13) };
        original.Words.AddRange([
            Word("DraftPack-O.7.2-", 36, 21, 87, 13),
            Word("Setu", 124, 21, 21, 10),
            Word("p", 146, 24, 6, 10),
            Word("—e", 153, 24, 19, 7)
        ]);
        var primary = new TextRecognitionResult { Available = true, RawText = damaged, Text = damaged };
        primary.Lines.Add(original);
        for (int index = 0; index < 5; index++)
        {
            var neighbor = new TextLineRegion { Text = "Application", Bounds = new RectangleF(403, 21 + 20 * index, 59, 13) };
            neighbor.Words.Add(Word(neighbor.Text, neighbor.Bounds.X, neighbor.Bounds.Y, neighbor.Bounds.Width, neighbor.Bounds.Height));
            primary.Lines.Add(neighbor);
        }
        TextLineRegion[] neighbors = primary.Lines.Skip(1).ToArray();

        var gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)255);
        for (int y = 18; y <= 36; y++)
            Array.Fill(gray, (byte)217, y * size.Width + 20, 540);
        for (int y = 21; y < 34; y++)
            for (int x = 37; x < 172; x++)
                if ((x - 37) % 5 < 2 || x == 171) gray[y * size.Width + x] = 65;

        var token = CancellationToken.None;
        var plan = OfflineOcrEngine.FindHighlightedFilename(primary, size, gray, token);
        Check(plan is not null && plan.Source == new Rectangle(33, 19, 150, 15),
            "A proven selection band isolates the existing filename without the neighboring cell");
        var first = Reply("gap-anchor", 150, 10, exact);
        var second = Reply("gap-row", 310, 6, exact);
        var disagreeing = Reply("gap-row", 310, 6, "DraftPack-8.7.2-Setup.exe");
        Check(!OfflineOcrEngine.MergeHighlightedFilename(primary, plan!, first, disagreeing, size, gray, token) &&
              ReferenceEquals(primary.Lines[0], original) && primary.Text == damaged,
            "Strong reads with different digits cannot replace the original filename");
        primary.ProtectedGraphics.Add(new RectangleF(38, 21, 5, 5));
        Check(!OfflineOcrEngine.MergeHighlightedFilename(primary, plan!, first, second, size, gray, token) &&
              ReferenceEquals(primary.Lines[0], original),
            "A graphic in the planned crop invalidates the reread before it can modify text");
        primary.ProtectedGraphics.Clear();
        Check(OfflineOcrEngine.MergeHighlightedFilename(primary, plan!, first, second, size, gray, token) &&
              primary.Lines[0].Text == exact && primary.Lines[0].Words[0].Text == exact &&
              primary.RawText == damaged && primary.Lines.Skip(1).SequenceEqual(neighbors),
            "Exact independent reads replace only their own line and keep the literal filename, raw provider result, and neighboring cells");

        static TextWordRegion Word(string text, float x, float y, float width, float height) =>
            new() { Text = text, Bounds = new RectangleF(x, y, width, height) };

        static OfflineOcrEngine.Response Reply(string kind, int width, int agreement, string text) =>
            new(kind, new(0, 0, width, 15),
                [new(text, new(2, 2, width - 4, 11), [new(text, new(4, 2, 135, 11))], .999, agreement)]);
    }
}
