using System.Drawing;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckCorroboratedFilenameLetters()
    {
        const string original = "Module.Event8ased.dll";
        const string expected = "Module.EventBased.dll";
        var crop = new Rectangle(36, 191, 127, 19);
        var word = new RectangleF(39, 195, 121, 12);
        var first = Reply("gap-anchor", 127, [("Module.EventBased.dll", 5), ("Module.EventBased.dIl", 5)]);
        var second = Reply("gap-row", 310, [("Module.EventBased.dII", 6)]);
        Check(OfflineOcrEngine.CorroborateFilenameLetters(original, word, crop, first, second) == expected,
            "Readers agreeing on a filename B correct that letter while preserving the pixel-verified DLL spelling");

        var number = Reply("gap-row", 310, [(original, 6)]);
        Check(OfflineOcrEngine.CorroborateFilenameLetters(original, word, crop, first, number) is null,
            "An independent read of a literal 8 prevents a filename correction");
        var conflictingVotes = Reply("gap-anchor", 127, [(expected, 8), (original, 2)]);
        Check(OfflineOcrEngine.CorroborateFilenameLetters(original, word, crop, conflictingVotes, second) is null,
            "A conflicting filename alternative keeps a potentially real 8 untouched");
        Check(OfflineOcrEngine.CorroborateFilenameLetters(original, word with { X = 210 }, crop, first, second) is null,
            "Agreement from another word location cannot change a filename");

        const string clipped = "Module.Event8asedAs...";
        var clippedFirst = Reply("gap-anchor", 127, [("Module.EventBasedAs…." , 4), ("Module.EventBasedAs..", 4)]);
        var clippedProof = Reply("gap-row", 310, [("Module.EventBasedAs...", 5)]);
        Check(OfflineOcrEngine.CorroborateFilenameLetters(clipped, word, crop, clippedFirst, clippedProof) == "Module.EventBasedAs...",
            "A confirmed letter in clipped Explorer text preserves the original ellipsis");

        static OfflineOcrEngine.Response Reply(string kind, int width, (string Text, int Votes)[] rows) =>
            new(kind, new(0, 0, width, 19), rows.Select(row => new OfflineOcrEngine.Row(row.Text,
                new(2, 2, width - 4, 15), [new(row.Text, new(3, 4, 121, 12))], .977, row.Votes)).ToArray());
    }
}
