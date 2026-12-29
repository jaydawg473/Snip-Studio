using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckInterfaceRows()
    {
        using var source=new Bitmap(540,154);
        using var format=OcrFontProof.CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var face=new Font("Segoe UI",12,GraphicsUnit.Pixel);
        using var under=new Font(face,FontStyle.Underline);
        var read=new TextRecognitionResult { Available=true };
        string[] truth=["Open all example records","Open test record","Local name: Bravo"];
        string[] hints=["all example records","Open test record","Local name. Bravo"];
        using (var g=Graphics.FromImage(source))
        {
            g.Clear(Color.White);
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            for(int i=0;i<truth.Length;i++)
            {
                int y=12+i*38;
                var font=i==0 ? under : face;
                g.DrawString(truth[i],font,i==0?Brushes.Blue:Brushes.Black,16,y,format);
                int first=i==0?5:0;
                int Left(int n)=>16+(int)Math.Round(g.MeasureString(truth[i][..n],font,2048,format).Width);
                int pos=first;
                var line=new TextLineRegion { Text=hints[i],
                    Bounds=Rectangle.FromLTRB(Left(pos),y+4,Left(truth[i].Length),y+16) };
                foreach (var word in hints[i].Split(' '))
                {
                    line.Words.Add(new TextWordRegion { Text=word, Bounds=Rectangle.FromLTRB(
                        Left(pos),y+4,Left(pos+word.Length),y+16) });
                    pos+=word.Length+1;
                }
                read.Lines.Add(line);
            }
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        read.RawText=read.Text=string.Join(Environment.NewLine,hints);
        var firstLine=read.Lines[0];
        read.ProtectedGraphics.Add(new Rectangle(16,16,19,10));
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        Check(firstLine.Text==hints[0],"Do not extend a hyperlink across protected content");
        read.ProtectedGraphics.Clear();
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        Check(firstLine.Text==truth[0] && firstLine.Words.Count==4 && firstLine.Words[0].Text=="Open" &&
            firstLine.Bounds.Left<=18,"Use the complete underlined range to recover an omitted leading word");
        Check(read.Text==string.Join(Environment.NewLine,truth) &&
            read.RawText==string.Join(Environment.NewLine,hints),"Verify punctuation, preserve correct nearby words and keep raw OCR");
        // Independent readback of a strided subrectangle and a contiguous
        // full bitmap. Dirty the scratch buffer before each reuse.
        foreach (var rect in new[] { new Rectangle(12,8,155,23), new Rectangle(Point.Empty,source.Size) })
        {
            var pixels=new byte[4*rect.Width*rect.Height];
            Array.Fill(pixels,(byte)77);
            TextRecognition.CopyPixels(source,rect,pixels);
            bool exact=true;
            for(int y=0;y<rect.Height;y++)
            for(int x=0;x<rect.Width;x++)
                exact &= BitConverter.ToInt32(pixels,4*(y*rect.Width+x))==source.GetPixel(x+rect.X,y+rect.Y).ToArgb();
            Check(exact,"Scratch raster matches every ARGB pixel including row boundaries");
        }
        bool rejected=false;
        try { TextRecognition.CopyPixels(source,new Rectangle(0,0,3,2),new byte[20]); }
        catch(ArgumentException) { rejected=true; }
        Check(rejected,"Reject incorrectly sized raster storage before locking the bitmap");
        using var canceled=new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            OcrFontProof.RecoverInterfaceRows(read,source,canceled.Token);
            Check(false,"Cancel interface text verification");
        }
        catch (OperationCanceledException) { Check(true,"Interface verification honors cancellation"); }
    }
}
