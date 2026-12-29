using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckEditFields()
    {
        using var image = new Bitmap(485,150);
        using var font = new Font("Tahoma",12,GraphicsUnit.Pixel);
        const string path = @"R:\Plans\West Bay\panel_007.txt";
        const string option = "Enclose (\")";
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var read = new TextRecognitionResult { Available=true };
        using (var draw = Graphics.FromImage(image))
        {
            draw.Clear(Color.WhiteSmoke);
            void Line(string text, int x, int y, bool field=false, string? hint=null)
            {
                TextRenderer.DrawText(draw,text,font,new Point(x,y+4),Color.Black,
                    field ? Color.White : Color.WhiteSmoke,flags);
                if (hint=="") return;
                var value = hint ?? text;
                var width = TextRenderer.MeasureText(draw,value,font,Size.Empty,flags).Width;
                var line = new TextLineRegion { Text=value, Bounds=new Rectangle(x,y+6,width,12) };
                line.Words.Add(new TextWordRegion { Text=value, Bounds=line.Bounds });
                read.Lines.Add(line);
            }
            foreach (int top in new[]{12,52,92})
            {
                int width = top==12 ? 272 : 152;
                draw.FillRectangle(Brushes.White,106,top,width,24);
                draw.DrawRectangle(Pens.Gray,106,top,width,24);
                if (top==12) continue;
                for (int i=0;i<5;i++)
                {
                    draw.FillRectangle(Brushes.DimGray,243+i,top+10+i,1,1);
                    draw.FillRectangle(Brushes.DimGray,252-i,top+10+i,1,1);
                }
            }
            Line("Location",15,12);
            Line(path,110,12,true,"");
            Line("Browse",395,12);
            Line("Encoding",15,52);
            Line("Unicode",110,52,true);
            Line("Style",15,92);
            Line(option,110,92,true,option[..^2]);
            draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        string original = read.RawText = read.Text = string.Join(Environment.NewLine,read.Lines.Select(l => l.Text));
        var quote = read.Lines[^1];
        read.ProtectedGraphics.Add(quote.Bounds);
        image.SetPixel(330,21,Color.Cyan);
        OcrFontProof.RecoverEditFields(read,image,default);
        Check(read.Text==original && read.Lines.Count==6,
            "A protected edit and a red-only pixel discrepancy both prevent field reconstruction");
        read.ProtectedGraphics.Clear();
        image.SetPixel(330,21,Color.White);
        OcrFontProof.RecoverEditFields(read,image,default);
        OcrFontProof.RecoverEditFields(read,image,default);
        Check(read.Lines.Count==7 && read.Lines[1].Text==path && quote.Text==option &&
            read.RawText==original && read.Text==string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text)),
            "An omitted drive path and clipped punctuation are recovered exactly once from framed edits: "+read.Text);
        Check(quote.RecognitionClipBounds.Right<243 &&
            new[]{read.Lines[1],quote}.All(l=>l.RecognitionClipBounds.Contains(l.Bounds) &&
                string.Join(' ',l.Words.Select(t=>t.Text))==l.Text && l.Words.All(t=>l.Bounds.Contains(t.Bounds))),
            "Field word positions and editing bounds exclude borders and arrows");
    }
}
