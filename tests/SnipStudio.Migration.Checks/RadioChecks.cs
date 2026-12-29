using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckRadioControls()
    {
        foreach (var (paper, selected, pitch) in new[] { (Color.White, 2, 52), (Color.Gainsboro, 0, 26) })
        {
            using var image = Draw(paper, selected, pitch);
            var read = Sample(pitch);
            var labels = read.Lines.Select(l => l.Words.Skip(1).ToArray()).ToArray();
            Recover(read, image);
            Recover(read, image);
            Check(read.Lines.Select(l => l.Text).SequenceEqual(["O 007", "Release  03", "Queue"]) &&
                read.Text == string.Join(Environment.NewLine, read.Lines.Select(l => l.Text)) &&
                read.RawText == "original" && read.ProtectedGraphics.Count == 3 &&
                read.Lines.Select((line, i) => line.Words.SequenceEqual(labels[i]) &&
                    line.Bounds == labels[i].Select(w => w.Bounds).Aggregate(RectangleF.Union) &&
                    line.ExcludedGraphicBounds == Mark(i, pitch) &&
                    read.ProtectedGraphics.Contains(line.ExcludedGraphicBounds)).All(ok => ok),
                "A verified vertical radio group preserves a literal leading letter, spacing, words and all three control bounds");
        }

        using var normal = Draw(Color.White, 1, 32);
        var clipped = Sample(32);
        clipped.Lines[0].RecognitionClipBounds = new RectangleF(18, 10, 150, 24);
        Unchanged(clipped, normal, "A clipped peer cannot validate the radio group");
        var mismatch = Sample(32);
        mismatch.Lines[2].Text = "C)Q Queue";
        Unchanged(mismatch, normal, "An ambiguous word boundary cannot delete a prefix");
        var code = Sample(32);
        code.IsCodeLayout = true;
        Unchanged(code, normal, "Code is never treated as a radio group");
        using var letters = Draw(Color.White, -1, 32, true);
        Unchanged(Sample(32), letters, "Three repeated hollow letter forms do not establish radio controls");
        using var damaged = Draw(Color.White, 1, 32);
        damaged.SetPixel(27, 21, Color.DarkRed);
        Unchanged(Sample(32), damaged, "A differing empty control invalidates the group");
        using var incomplete = Draw(Color.White, 1, 32);
        incomplete.SetPixel(32, 53, Color.White);
        Unchanged(Sample(32), incomplete, "An interrupted accent ring cannot validate the group");

        static void Recover(TextRecognitionResult read, Bitmap image) =>
            OcrFontProof.RecoverRadioControls(read, image, CancellationToken.None);

        static void Unchanged(TextRecognitionResult read, Bitmap image, string reason)
        {
            var before = read.Lines.Select(l => (l.Text, l.Bounds, l.Words.Count)).ToArray();
            Recover(read, image);
            Check(read.ProtectedGraphics.Count == 0 && read.Lines.All(l => l.ExcludedGraphicBounds.IsEmpty) &&
                read.Lines.Select(l => (l.Text, l.Bounds, l.Words.Count)).SequenceEqual(before), reason);
        }

        static Rectangle Mark(int index, int pitch) => new(20, 14 + pitch * index, 15, 15);

        static TextRecognitionResult Sample(int pitch)
        {
            var read = new TextRecognitionResult { Available = true, RawText = "original" };
            string[] prefixes = ["O", "C)", "o"];
            string[] labels = ["O 007", "Release  03", "Queue"];
            for (int i = 0; i < labels.Length; i++)
            {
                var mark = Mark(i, pitch);
                var line = new TextLineRegion { Text = prefixes[i] + " " + labels[i], Bounds = mark };
                line.Words.Add(new TextWordRegion { Text = prefixes[i], Bounds = mark });
                int x = mark.Right + 5;
                foreach (var word in labels[i].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var box = new Rectangle(x, mark.Top + 2, word.Length * 8, 11);
                    line.Words.Add(new TextWordRegion { Text = word, Bounds = box });
                    line.Bounds = RectangleF.Union(line.Bounds, box);
                    x = box.Right + 5;
                }
                read.Lines.Add(line);
            }
            read.Text = string.Join(Environment.NewLine, read.Lines.Select(l => l.Text));
            return read;
        }

        static Bitmap Draw(Color paper, int selected, int pitch, bool hollow = false)
        {
            var image = new Bitmap(200, 160);
            using (var g = Graphics.FromImage(image)) g.Clear(paper);
            for (int i = 0; i < 3; i++)
            for (int y = -7; y <= 7; y++)
            for (int x = -7; x <= 7; x++)
            {
                int distance = x * x + y * y;
                if (distance > 56) continue;
                var mark = Mark(i, pitch);
                var colour = i == selected ? (distance < 9 ? Color.White : Color.RoyalBlue) :
                    (distance < 36 ? (hollow ? paper : Color.WhiteSmoke) : Color.DimGray);
                image.SetPixel(mark.Left + x + 7, mark.Top + y + 7, colour);
            }
            return image;
        }
    }
}
