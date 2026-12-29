using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckTextPane()
    {
        string[] printed =
        [
            @"Path: E:\Inbox\jobs_012.txt",
            "Code: A-0300 (retry 2)",
            "Value: \"0.005\"",
            "InvalidOperationException: retry failed.",
            "at Grid.Read(StringId id, Int32 index)",
            "at Queue.Run(Int32 taskId)"
        ];
        using var image = new Bitmap(480,198);
        using var font = new Font("Consolas",13,GraphicsUnit.Pixel);
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Gainsboro);
            g.FillRectangle(Brushes.White,14,38,450,112);
            g.DrawRectangle(Pens.Gray,14,38,450,112);
            g.FillRectangle(Brushes.LightGray,447,40,16,109);
            for (int i = 0; i < printed.Length; i++)
                TextRenderer.DrawText(g,printed[i],font,new Point(20,43+i*15),Color.Black,Color.White,flags);
        }
        var heading = new TextLineRegion { Text = "Read failed", Bounds = new Rectangle(15,9,83,16) };
        var button = new TextLineRegion { Text = "Close", Bounds = new Rectangle(365,160,40,18) };
        TextRecognitionResult Native()
        {
            var native = new TextRecognitionResult { Available = true };
            native.Lines.Add(heading);
            for (int i = 0; i < printed.Length; i++)
            {
                native.Lines.Add(new TextLineRegion
                {
                    Text = printed[i].Replace("0","O").Replace("Int32","lnt32").Replace("."," ."),
                    Bounds = new Rectangle(21,46+i*15,80,10)
                });
            }
            native.Lines.Add(button);
            native.Text = native.RawText = string.Join(Environment.NewLine,native.Lines.Select(l=>l.Text));
            return native;
        }
        var read = Native();
        var original = read.RawText;
        OcrFontProof.RecoverTextPane(read,image,default);
        Check(read.RawText == original && read.Lines.Count == printed.Length+2 &&
            read.Lines[0] == heading && read.Lines[^1] == button &&
            read.Text == string.Join(Environment.NewLine,printed.Prepend(heading.Text).Append(button.Text)) &&
            read.Lines.Skip(1).Take(printed.Length).Select((line,i) => line.Words.Count > 0 &&
                line.Bounds.Top >= 43+i*15 && line.Bounds.Bottom <= 58+i*15 &&
                line.Words.All(word=>line.Bounds.Contains(word.Bounds))).All(ok=>ok),
            "Native diagnostics preserve punctuation, numeric values, aligned words and surrounding dialog controls");
        var conflict = Native();
        image.SetPixel(90,140,Color.Red);
        OcrFontProof.RecoverTextPane(conflict,image,default);
        Check(conflict.Text == original && conflict.Lines.All(l=>l.Words.Count == 0),
            "Unknown ink prevents replacing any line of a bordered diagnostic pane");
        CheckPackedTextPane();
    }

    private static void CheckPackedTextPane()
    {
        string[] printed =
        [
            "Checking: Exporting logs",
            "Batch: Crate 0012 pending.",
            "History: 12 packages",
            "Defects: Missing Seal on bag 324.",
            "Policy: No retry",
            "Status: Awaiting review."
        ];
        using var image = new Bitmap(480,212);
        using var font = new Font("Lucida Console",13,GraphicsUnit.Pixel);
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Gainsboro);
            g.FillRectangle(Brushes.White,14,38,450,146);
            g.DrawRectangle(Pens.Gray,14,38,450,146);
            // DrawRectangle includes both endpoints; FillRectangle does
            // not. Keep the same one-pixel inset on all four sides.
            g.FillRectangle(Brushes.LightGray,447,40,16,143);
            g.FillRectangle(Brushes.LightGray,16,167,447,16);
            g.FillRectangle(Brushes.LightGray,446,166,1,1);
            for (int i = 0; i < printed.Length; i++)
                TextRenderer.DrawText(g,printed[i],font,new Point(17,41+i*13),Color.Black,Color.White,flags);
            // A native edit control clips side bearings at its text inset.
            g.FillRectangle(Brushes.White,16,41,1,13*printed.Length);
        }
        TextRecognitionResult Native()
        {
            var native = new TextRecognitionResult { Available = true };
            for (int i = 0; i < printed.Length; i++)
                native.Lines.Add(new TextLineRegion
                {
                    Text = printed[i].ToLowerInvariant(),
                    Bounds = new RectangleF(17,40.5f+i*13,8*printed[i].Length-3,14)
                });
            native.Text = native.RawText = string.Join(Environment.NewLine,native.Lines.Select(l=>l.Text));
            return native;
        }
        var read = Native();
        OcrFontProof.RecoverTextPane(read,image,default);
        Check(read.Lines.Select(l=>l.Text).SequenceEqual(printed) &&
            read.Lines.Select((line,i)=>line.Bounds.Top>=41+13*i && line.Bounds.Bottom<=54+13*i &&
                line.Words.Count>0 && line.Words.All(w=>line.Bounds.Contains(w.Bounds))).All(ok=>ok),
            "Packed native rows use their measured font grid even when ascenders touch preceding descenders");
        var conflict = Native();
        image.SetPixel(215,166,Color.Black);
        OcrFontProof.RecoverTextPane(conflict,image,default);
        Check(conflict.Text == conflict.RawText && conflict.Lines.All(l=>l.Words.Count == 0),
            "Ink next to a scrollbar corner remains inside the text proof and rejects the replacement");
    }
}
