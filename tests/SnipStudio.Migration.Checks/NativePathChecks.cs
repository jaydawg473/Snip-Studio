using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckTreeLabels()
    {
        using var image = new Bitmap(378,141);
        using var font = new Font("Segoe UI",12,GraphicsUnit.Pixel);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        string[] labels = ["Hardware", "Adapters", "Room panel (ID1)", "USB Port 12", "Drives", "e Reader"];
        string[] hints = ["e Hardware", "e Adapters", "Room panel (IDI)", "USB Port 12", "Drives", "e Reader"];
        var read = new TextRecognitionResult { Available=true,RawText=string.Join(Environment.NewLine,hints) };
        read.Text=read.RawText;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            for (int i=0;i<labels.Length;i++)
            {
                int indent = i switch { 0 => 12, 1 or 4 => 32, _ => 52 };
                int y=13+i*22;
                for (int j=0;j<=8;j+=2) g.FillRectangle(Brushes.Gray,indent+j,y,1,1);
                int x=indent+12;
                TextRenderer.DrawText(g,labels[i],font,new Point(x,y-7),Color.Black,Color.White,flags);
                int end=x+TextRenderer.MeasureText(g,labels[i],font,Size.Empty,flags).Width;
                if (i==1) g.FillRectangle(Brushes.Gray,indent+22,y+11,1,1);
                var line=new TextLineRegion {Text=hints[i],Bounds=Rectangle.FromLTRB(i<=1?indent:x,y-5,end,y+(i==1?9:6))};
                line.Words.Add(new TextWordRegion {Text=hints[i],Bounds=line.Bounds});
                read.Lines.Add(line);
            }
        }
        using (var plain = (Bitmap)image.Clone())
        {
            using (var g = Graphics.FromImage(plain))
                for (int i=0;i<labels.Length;i++)
                    g.FillRectangle(Brushes.White,i switch {0=>12,1 or 4=>32,_=>52},13+i*22,10,1);
            OcrFontProof.RecoverTreeLabels(read,plain,default);
            Check(read.Text==read.RawText,"Plain indented text is not evidence of tree controls");
        }
        OcrFontProof.RecoverTreeLabels(read,image,default);
        Check(read.Text==string.Join(Environment.NewLine,labels) && read.RawText==string.Join(Environment.NewLine,hints),
            "Tree connectors are excluded from labels, a real initial e stays and numbers come from pixels: "+read.Text);
        Check(read.Lines[0].RecognitionClipBounds.Left>20 && read.Lines[0].Bounds.Left>=24,
            "Editing the root protects the complete connector");
        Check(read.Lines[1].RecognitionClipBounds.Bottom<=13+22+11 && read.Lines[1].Text==labels[1],
            "A low OCR midpoint must not include the following child guide");
    }

    private static void CheckNativePaths()
    {
        string[] paths = [@"R:\Plans\Old Rail\Map A.txt", @"R:\Plans\South Park\Plot (2).txt",
            @"R:\Plans\March\Hall 003.txt", @"R:\Plans\Section D\Stage 6.txt"];
        string[] wrong = [paths[0], "R: Plans South Park Plot 2 .txt", @"R:\Plans\March\Halt 003.txt", paths[3]];
        using var image = new Bitmap(370,95);
        using var face = new Font("Tahoma",12,GraphicsUnit.Pixel);
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        var read = new TextRecognitionResult { Available=true, RawText=string.Join(Environment.NewLine,wrong) };
        read.Text = read.RawText;
        using (var draw = Graphics.FromImage(image))
        {
            draw.Clear(Color.White);
            for (int i=0;i<paths.Length;i++)
            {
                int y = 9 + i*14;
                bool selected = i == 1;
                var paper = selected ? Color.FromArgb(0,120,215) : Color.White;
                using var brush = new SolidBrush(paper);
                draw.FillRectangle(brush,0,y,350,14);
                TextRenderer.DrawText(draw,paths[i],face,new Point(18,y),selected ? Color.White : Color.Black,paper,flags);
                int width = TextRenderer.MeasureText(draw, paths[i],face,Size.Empty,flags).Width;
                var line = new TextLineRegion { Text=wrong[i], Bounds=new Rectangle(18,y+2,width,12) };
                line.Words.Add(new TextWordRegion { Text=wrong[i], Bounds=line.Bounds });
                read.Lines.Add(line);
            }
            draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        read.ProtectedGraphics.Add(read.Lines[1].Bounds);
        OcrFontProof.RecoverNativePaths(read,image,default);
        Check(read.Lines[1].Text==wrong[1],"List proof must respect a protected region");
        read.ProtectedGraphics.Clear();
        OcrFontProof.RecoverNativePaths(read,image,default);
        Check(read.Text == string.Join(Environment.NewLine,paths) && read.RawText == string.Join(Environment.NewLine,wrong),
            "Selected and ordinary compact item paths preserve separators, punctuation and digits: "+read.Text);
        foreach (int index in new[]{1,2})
        {
            var line=read.Lines[index];
            Check(string.Join(' ',line.Words.Select(w=>w.Text))==paths[index] &&
                line.RecognitionClipBounds.Contains(line.Bounds) &&
                line.RecognitionClipBounds.Bottom <= read.Lines[index+1].Bounds.Top &&
                line.Words.All(w=>line.Bounds.Contains(w.Bounds)) &&
                !line.Bounds.IntersectsWith(read.Lines[index-1].Bounds),
                "Repaired paths preserve word coordinates and do not overlap another row");
        }
    }

    private static void CheckMailHeader()
    {
        using var image = new Bitmap(414,82);
        using (var g = Graphics.FromImage(image)) g.Clear(Color.White);
        var title = new TextLineRegion { Text="Reply-To: Taylor",Bounds=new Rectangle(12,8,108,12) };
        title.Words.Add(new TextWordRegion { Text="Reply-To:",Bounds=new Rectangle(12,8,57,12) });
        title.Words.Add(new TextWordRegion { Text="Taylor",Bounds=new Rectangle(73,8,47,12) });
        var link = new TextLineRegion { Text="<taylor@example.org>",Bounds=new Rectangle(126,8,170,13) };
        var mail = new TextWordRegion { Text=link.Text, Bounds=link.Bounds };
        link.Words.Add(mail);
        var read = new TextRecognitionResult { Available=true, RawText=title.Text };
        read.Lines.AddRange([title,link]);
        image.SetPixel(123,13,Color.Gray);
        OcrFontProof.JoinMailHeader(read,image,default);
        Check(read.Lines.Count==2,"Mailbox must not bridge a separator");
        image.SetPixel(123,13,Color.White);
        mail.Bounds=link.Bounds=new Rectangle(178,8,170,13);
        OcrFontProof.JoinMailHeader(read,image,default);
        Check(read.Lines.Count==2,"Mailbox in another column stays independent");
        mail.Bounds=link.Bounds=new Rectangle(123,8,170,13);
        for (int y=8;y<21;y++) image.SetPixel(121,y,Color.Gray);
        OcrFontProof.JoinMailHeader(read,image,default);
        Check(read.Lines.Count==2,"A single vertical rule in a narrow gap separates the labels");
        for (int y=8;y<21;y++) image.SetPixel(121,y,Color.White);
        mail.Bounds=link.Bounds=new Rectangle(126,8,170,13);
        link.RecognitionClipBounds=RectangleF.Inflate(link.Bounds,2,2);
        OcrFontProof.JoinMailHeader(read,image,default);
        Check(read.Lines.Count==1 && read.Text=="Reply-To: Taylor <taylor@example.org>" &&
            read.RawText=="Reply-To: Taylor" && title.Words.Last()==mail && title.Bounds.Contains(mail.Bounds) &&
            title.RecognitionClipBounds.Right==link.RecognitionClipBounds.Right &&
            title.RecognitionClipBounds.Contains(title.Bounds),
            "A mailbox appends to its own header without losing the original word or raw text");
    }
}
