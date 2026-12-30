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
        var interleaved = Native();
        interleaved.Lines.Remove(button);
        interleaved.Lines.Insert(3,button);
        var ordered = interleaved.Lines.ToArray();
        OcrFontProof.RecoverTextPane(interleaved,image,default);
        Check(interleaved.Lines.SequenceEqual(ordered) && interleaved.Text == original,
            "A native editor cannot reorder noncontiguous rows around an unrelated control");
        var conflict = Native();
        image.SetPixel(90,140,Color.Red);
        OcrFontProof.RecoverTextPane(conflict,image,default);
        Check(conflict.Text == original && conflict.Lines.All(l=>l.Words.Count == 0),
            "Unknown ink prevents replacing any line of a bordered diagnostic pane");
        CheckPackedTextPane();
        CheckLabelPane();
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

    private static void CheckLabelPane()
    {
        string[] printed =
        [
            "Sample: Flag 5F1.I.0 | Missed check (0xA8F2).",
            "Operation: Index batch RC-4036 => waiting.",
            "Ticket ID: 5802f190-f126-bc39-9a35-f057ba7e"
        ];
        using var image = new Bitmap(492,172);
        using var font = new Font("Courier New",13,GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Color.FromArgb(34,39,55));
        using var format = StringFormat.GenericDefault;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Gainsboro);
            g.FillRectangle(Brushes.White,16,34,446,84);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            for (int i = 0; i < printed.Length; i++)
                g.DrawString(printed[i],font,ink,23,43+i*23,format);
        }
        var heading = new TextLineRegion { Text="Archive",Bounds=new Rectangle(16,8,55,14) };
        TextRecognitionResult Read(bool interleaved=false)
        {
            var native = new TextRecognitionResult { Available=true };
            native.Lines.Add(heading);
            for (int i=0;i<printed.Length;i++)
            {
                var text=printed[i].Replace("5","S").Replace("0","O").Replace("|","I").Replace("I","l");
                int top=47+23*i;
                if (i==0)
                {
                    native.Lines.Add(new TextLineRegion { Text=text[..20],Bounds=new Rectangle(26,top,157,10) });
                    native.Lines.Add(new TextLineRegion { Text=text[21..],Bounds=new Rectangle(194,top,186,10) });
                }
                else native.Lines.Add(new TextLineRegion { Text=text,Bounds=new Rectangle(26,top,8*text.Length-4,10) });
            }
            if (interleaved)
                native.Lines.Insert(3,new TextLineRegion { Text="Side",Bounds=new Rectangle(466,70,23,12) });
            native.Text=native.RawText=string.Join(Environment.NewLine,native.Lines.Select(l=>l.Text));
            OcrFontProof.RecoverTextPane(native,image,default);
            return native;
        }
        var read=Read();
        Check(read.Lines[0]==heading && read.Lines.Skip(1).Select(l=>l.Text).SequenceEqual(printed) &&
              read.Lines.Skip(1).All(l=>l.Words.Count>0 && l.Words.All(w=>l.Bounds.Contains(w.Bounds))),
            "A flat label panel recovers split rows, case, punctuation and identifiers from fractional cell advances");
        var interleaved=Read(true);
        Check(interleaved.Text==interleaved.RawText && interleaved.Lines.Count==6 && interleaved.Lines[3].Text=="Side",
            "A label panel never groups split text across another column");
        // A one-level change leaves the glyph's coverage mask and green
        // channel intact. Only the complete source-color proof detects it.
        var mark = (from y in Enumerable.Range(47,10)
                    from x in Enumerable.Range(120,120)
                    where image.GetPixel(x,y).ToArgb()==ink.Color.ToArgb()
                    select new Point(x,y)).First();
        image.SetPixel(mark.X,mark.Y,Color.FromArgb(ink.Color.R+1,ink.Color.G,ink.Color.B));
        var altered=Read();
        Check(altered.Text==altered.RawText && altered.Lines.Count==5,
            "An inferred glyph never overrides a source pixel that differs on one color channel");
        image.SetPixel(mark.X,mark.Y,ink.Color);
        image.SetPixel(440,83,Color.Magenta);
        var conflict=Read();
        Check(conflict.Text==conflict.RawText && conflict.Lines.Count==5,
            "An extra mark in a label panel prevents partially substituting its contents");
    }
}
