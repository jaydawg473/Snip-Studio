using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckIdentifierGlyphs()
    {
        const string recognized = "QC-0123-O";
        foreach (var hint in new[] { TextRenderingHint.AntiAliasGridFit, TextRenderingHint.ClearTypeGridFit })
        foreach (string printed in new[] { "QC-0123-0", "QC-0123-O", "QC-0124-0" })
        {
            using var font = new Font("Tahoma", 18, GraphicsUnit.Pixel);
            using var image = RenderPunctuationFixture([printed], font, hint, out var bounds);
            TextRecognitionResult read = PunctuationFixtureRead(recognized, [recognized], bounds);
            read.ProtectedGraphics.Add(bounds[0]);
            OcrIdentifierGlyphs.Recover(read, image, CancellationToken.None);
            Check(read.Text == recognized, "Identifier proof excludes protected images");
            read.ProtectedGraphics.Clear();
            OcrIdentifierGlyphs.Recover(read, image, CancellationToken.None);
            string expected = printed == "QC-0123-0" ? printed : recognized;
            Check(read.Text == expected && read.Lines[0].Text == expected &&
                read.Lines[0].Words[0].Text == expected && read.RawText == recognized,
                "Identifier correction needs all captured pixels including an unambiguous suffix");
        }
    }
}
