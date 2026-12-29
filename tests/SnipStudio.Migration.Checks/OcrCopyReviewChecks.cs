using System.Drawing;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckCopyReview()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(560, 274));
        var baseline = session.GetCaptureBaseline();
        var left = Caption("Save", 84, 166, 34);
        var middle = Caption("Skip", 214, 165, 41);
        var right = Caption("Back", 381, 167, 41);
        var title = Caption("Existing file", 15, 13, 91);
        var file = Caption("App.Ul.exe", 16, 58, 81);
        file.AlternativeSpelling = "App.UI.exe";
        var original = Source([title, file, left, middle, right]);
        var review = session.PrepareCopyReview(original);
        const string literal = "Existing file\r\nApp.Ul.exe\r\nSave\r\nSkip\r\nBack";
        Check(original.HasAmbiguousFilenames && review.Original == literal &&
            review.Format(false, []) == literal && review.Format(false, [2]) == literal &&
            review.Filenames.Single() == new OcrFilenameChoice(1, "App.Ul.exe", "App.UI.exe"),
            "A pixel tie has one visible alternative, unchecked unless that exact row was chosen");
        Check(review.CanJoinRows && review.Format(true, [1]) == "Existing file\r\nApp.UI.exe\r\nSave Skip Back" &&
            review.Format(true, []) == "Existing file\r\nApp.Ul.exe\r\nSave Skip Back" &&
            review.Format(false, [1]) == "Existing file\r\nApp.UI.exe\r\nSave\r\nSkip\r\nBack",
            "Combining three action captions and choosing spelling are independent, reversible copy choices");
        Check(session.PrepareRecognizedTextForCopy(original) == literal && original.Lines.Count == 5 &&
            original.NativeResult.Lines[1].Text == "App.Ul.exe" && original.RawText == "original read" &&
            session.Revision == baseline.Revision && session.AnnotationCount == 0,
            "Copy choices leave clipboard defaults, native recognition, separate edit geometry and document intact");

        var pair = session.PrepareCopyReview(Source([title, left, right]));
        Check(pair.Format(true, []) == "Existing file\r\nSave Back" && pair.Original == "Existing file\r\nSave\r\nBack",
            "Two distinct actions can be copied on one line without changing the original");
        Check(!session.PrepareCopyReview(Source([title, left, Caption("Other", 98, 166, 54)])).CanJoinRows &&
            !session.PrepareCopyReview(Source([title, left, Caption("Other", 250, 175, 54)])).CanJoinRows &&
            !session.PrepareCopyReview(Source([title, left, right], code: true)).CanJoinRows,
            "Overlapping, vertically displaced and code text do not offer accidental joins");

        var flat = new OcrCopyReview(original, "Name    PID\r\nApp.Ul.exe 0081\r\nLast");
        Check(!flat.CanJoinRows && flat.Format(true, [1]) == "Name    PID\r\nApp.UI.exe 0081\r\nLast",
            "Reviewed filenames in flattened tables preserve spaces, leading zeros and other cells");
        Check(new OcrCopyReview(original, "App.Ul.exe 01\r\nApp.Ul.exe 02").Filenames.Count == 0 &&
            new OcrCopyReview(original, "extraApp.Ul.exe 03").Filenames.Count == 0,
            "Unmappable duplicates and partial filename matches are never globally replaced");
        var duplicate = Caption("App.Ul.exe", 16, 98, 81);
        duplicate.AlternativeSpelling = file.AlternativeSpelling;
        var repeated = session.PrepareCopyReview(Source([title, file, duplicate]));
        Check(repeated.Format(false, [2]) == "Existing file\r\nApp.Ul.exe\r\nApp.UI.exe",
            "Two equal filenames in the original order remain independently reviewable");

        session.OpenImageBytes(CreateImage(120, 60));
        bool stale = false;
        try { session.PrepareCopyReview(original); }
        catch (InvalidOperationException) { stale = true; }
        Check(stale, "An older recognition cannot be reviewed against a replacement image");

        OcrSnapshot Source(TextLineRegion[] lines, bool code = false)
        {
            var native = new TextRecognitionResult { Available = true, IsCodeLayout = code, RawText = "original read" };
            native.Lines.AddRange(lines);
            return new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, native);
        }

        static TextLineRegion Caption(string name, int x, int y, int width)
        {
            var region = new TextLineRegion { Text = name, Bounds = new Rectangle(x, y, width, 13) };
            region.Words.Add(new TextWordRegion { Text = name, Bounds = region.Bounds });
            return region;
        }
    }
}
