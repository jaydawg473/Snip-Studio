using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckOcrUncertainty()
    {
        foreach (string separator in new[] { "|", "I" })
        {
            using var image = new Bitmap(240, 60);
            using var draw = Graphics.FromImage(image);
            using var font = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            draw.Clear(Color.White);
            System.Windows.Forms.TextRenderer.DrawText(draw, $"AM {separator} Jesse", font, new Point(20, 20),
                Color.FromArgb(30, 81, 113), Color.White, System.Windows.Forms.TextFormatFlags.SingleLine |
                System.Windows.Forms.TextFormatFlags.NoPadding | System.Windows.Forms.TextFormatFlags.NoPrefix);
            var sample = new TextRecognitionResult { Available = true };
            sample.Lines.Add(InterruptedLine("AM I Jesse", new Rectangle(20, 24, 75, 15),
                ("AM", new Rectangle(20,25,24,12)), ("I", new Rectangle(50,24,3,15)),
                ("Jesse", new Rectangle(58,25,37,12))));
            OcrFontProof.RecoverVerticalBars(sample, image, default);
            Check(sample.Lines[0].Text == $"AM {separator} Jesse",
                "Verify a native bar against its neighbors without replacing a genuine capital I");
        }

        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(640, 140));
        var baseline = session.GetCaptureBaseline();
        var result = new TextRecognitionResult { Available = true };
        var row = new TextLineRegion { Text = "open the fike fike 750 KB", Bounds = new(10, 10, 365, 16) };
        result.Lines.Add(row);
        foreach (var word in row.Text.Split(' '))
        {
            var bounds = new RectangleF(10 + 65 * row.Words.Count, 10, 40, 16);
            row.Words.Add(new TextWordRegion { Text = word, Bounds = bounds });
        }
        result.ReviewReads.Add(("file", row.Words[2].Bounds, null));
        result.ReviewReads.Add(("730", row.Words[4].Bounds, null));
        result.ReviewReads.Add(("fite", new RectangleF(205, 44, 40, 16), null));
        result.ReviewReads.Add(("open", row.Words[0].Bounds, null));
        var snap = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        var flags = snap.UncertainCharacters;
        Check(flags.Count == 2 && flags[0].Start == 11 && flags[0].Length == 1 &&
            flags[0].Bounds.X >= 140 && flags[0].Bounds.X + flags[0].Bounds.Width <= 180 &&
            flags[0].SuggestedWord == "file" && flags[1].Start == 20 && flags[1].SuggestedWord == null,
            "OCR flags only the conflicting letter and digit at the correct word locations");
        var review = session.PrepareCopyReview(snap);
        Check(review.Suggestions.Count == 1 && review.Format(false, [], [0]) == "open the file fike 750 KB" &&
            review.Format(false, [], []) == row.Text && session.PrepareRecognizedTextForCopy(snap) == row.Text &&
            session.Revision == baseline.Revision && session.AnnotationCount == 0,
            "Only explicit review changes a copy and it preserves numbers, repeated words and source pixels");
        result.ReviewReads.Add(("fike", row.Words[2].Bounds, [0]));
        var mixed = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        var mixedReview = session.PrepareCopyReview(mixed);
        Check(mixed.UncertainCharacters.Count == 3 && mixed.UncertainCharacters[0].SuggestedWord == null &&
            mixedReview.Suggestions.Count == 1 && mixedReview.Suggestions[0].Start == 11 &&
            mixedReview.Format(false, [], [0]) == "open the file fike 750 KB",
            "A weak neighboring character does not duplicate a suggestion or create a no-op checkbox");
        result.ReviewReads.Add(("fine", row.Words[2].Bounds, null));
        Check(OcrUncertainty.Find(result.Lines, result).All(c => c.SuggestedWord == null),
            "Conflicting letter suggestions cannot pick a winner");
        result.ReviewReads.Clear();
        Check(OcrUncertainty.Find(result.Lines, result).Count == 0 && flags.Count == 2,
            "Original review evidence remains detached and an unchallenged reading stays clear");
        row.Text = row.Words[0].Text = "App.Ul.exe";
        row.Words.RemoveRange(1, row.Words.Count - 1);
        row.AlternativeSpelling = "App.UI.exe";
        Check(OcrUncertainty.Find(result.Lines, result).Single() is { Start: 5, SuggestedWord: null },
            "A tied filename flags the exact stem without offering a prose guess");
        row.AlternativeSpelling = null;
        row.Text = row.Words[0].Text = "00A9";
        result.ReviewReads.Add(("009", row.Bounds = row.Words[0].Bounds, null));
        Check(OcrUncertainty.Find(result.Lines, result).Single().Start == 2 && row.Text == "00A9",
            "A competing shorter read never drops an identifier character");
        result.ReviewReads.Clear();
        result.ReviewReads.Add(("00A9", row.Bounds, [-1, 1, 1, 99]));
        Check(OcrUncertainty.Find(result.Lines, result).Single() is { Start: 1, Reason: "Weak character reading" },
            "A weak interior character survives line averaging without duplicate or invalid ranges");
        result.TextAngle = 45;
        Check(OcrUncertainty.Find(result.Lines, result).Count == 0,
            "Avoid projecting axis-aligned review marks on rotated text");
    }
}
