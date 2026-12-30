using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrMissingWord()
    {
        var repaired = Read("B1");
        Check(repaired.Text == "Measure the gap between tabs B1 and B2" &&
            repaired.Lines[0].Words.Count == 8 && repaired.Lines[0].Words[3].Bounds.Left >= 118 &&
            repaired.Lines[0].Words[3].Bounds.Right < 174 && repaired.RawText == "Measure the gap tabs Bl and B2",
            "An omitted word and nearby digit are recovered only when all original line pixels agree");
        Check(Read("Bl").Text == "Measure the gap between tabs Bl and B2",
            "Retain a real lowercase stem when recovering a nearby word");
        Check(Read("B1", protect: true).Text == "Measure the gap tabs Bl and B2" &&
            Read("B1", changed: true).Text == "Measure the gap tabs Bl and B2",
            "Do not fill a protected interval or ignore a pixel mismatch outside the gap");

        static TextRecognitionResult Read(string identifier, bool protect = false, bool changed = false)
        {
            using var source = new Bitmap(320, 140);
            using (var g = Graphics.FromImage(source))
            using (var font = new Font("Tahoma", 10, GraphicsUnit.Point))
            using (var format = StringFormat.GenericDefault)
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.DrawString("Measure the gap between tabs " + identifier + " and B2", font, Brushes.Black, 18, 97, format);
            }
            if (changed) source.SetPixel(42, 99, Color.Red);
            const string initial = "Measure the gap tabs Bl and B2";
            var result = new TextRecognitionResult { Available = true, Text = initial, RawText = initial };
            var row = new TextLineRegion { Text = initial, Bounds = new Rectangle(20, 99, 241, 15) };
            int[] left = [20, 73, 95, 174, 202, 221, 246];
            int[] right = [69, 91, 116, 198, 216, 242, 261];
            foreach (var word in initial.Split(' '))
            {
                int i = row.Words.Count;
                row.Words.Add(new TextWordRegion { Text = word, Bounds = Rectangle.FromLTRB(left[i], 100, right[i], 114) });
            }
            result.Lines.Add(row);
            if (protect) result.ProtectedGraphics.Add(new Rectangle(119, 100, 51, 12));
            OcrFontProof.RecoverMissingWord(result, source, CancellationToken.None);
            return result;
        }
    }
}
