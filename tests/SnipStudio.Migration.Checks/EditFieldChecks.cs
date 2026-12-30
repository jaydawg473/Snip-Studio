using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckFormReadingOrder()
    {
        using var image=new Bitmap(420,210);
        using var font=new Font("Segoe UI",12,GraphicsUnit.Pixel);
        using var g=Graphics.FromImage(image);
        g.Clear(Color.Gainsboro);
        var read=new TextRecognitionResult { Available=true };
        void Label(int x,int y,string text)
        {
            var flags=TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix;
            var width=TextRenderer.MeasureText(g,text,font,Size.Empty,flags).Width;
            TextRenderer.DrawText(g,text,font,new Point(x,y),Color.Black,
                x==120 ? Color.White : Color.Gainsboro,flags);
            var row=new TextLineRegion { Text=text, Bounds=new Rectangle(x,y+2,width,12) };
            row.Words.Add(new TextWordRegion { Text=text,Bounds=row.Bounds });
            read.Lines.Add(row);
        }
        Label(15,7,"Preferences");
        string[] labels=["Folder","Format","Prefix"];
        string[] values=["Documents","PNG","Untitled"];
        for(int i=0;i<3;i++)
        {
            g.FillRectangle(Brushes.White,116,34+i*42,224,24);
            g.DrawRectangle(Pens.Gray,116,34+i*42,224,24);
            Label(15,39+i*42,labels[i]);
        }
        for(int i=0;i<3;i++) Label(120,39+i*42,values[i]);
        Label(260,178,"Save");
        Label(353,178,"Dismiss");
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        var original=read.Lines.ToArray();
        read.Text=read.RawText=string.Join(Environment.NewLine,original.Select(l=>l.Text));
        read.ProtectedGraphics.Add(new Rectangle(129,36,8,5));
        OcrFontProof.RecoverEditFields(read,image,default);
        Check(read.Lines.SequenceEqual(original),"Do not infer a form from a column with a protected field");
        read.ProtectedGraphics.Clear();
        OcrFontProof.RecoverEditFields(read,image,default);
        int[] order=[0,1,4,2,5,3,6,7,8];
        Check(read.Lines.SequenceEqual(order.Select(i=>original[i])) &&
            read.Text==string.Join(Environment.NewLine,order.Select(i=>original[i].Text)) &&
            read.RawText==string.Join(Environment.NewLine,original.Select(l=>l.Text)),
            "Recover row order from field frames without changing correct values, geometry, or raw OCR");
    }

    private static void CheckEditFields()
    {
        CheckFormReadingOrder();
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
        CheckInsetEditFields();
    }

    private static void CheckInsetEditFields()
    {
        const string choice = "Intake - Batch", address = @"Pump-12\Line";
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        using var image = new Bitmap(410,132);
        using var font = new Font("Tahoma",11,GraphicsUnit.Pixel);
        var read = new TextRecognitionResult { Available=true };
        using (var draw = Graphics.FromImage(image))
        {
            draw.Clear(Color.WhiteSmoke);
            void Line(int x,int y,string text,string? hint=null)
            {
                bool edit = x==105;
                if (edit)
                {
                    draw.FillRectangle(Brushes.White,x-3,y,194,22);
                    draw.DrawRectangle(Pens.Gray,x-3,y,194,22);
                }
                // The edit control clips the left edge of the first character.
                TextRenderer.DrawText(draw,text,font,new Rectangle(x,y+4,172,16),
                    Color.Black,edit ? Color.White : Color.WhiteSmoke,flags);
                if (hint=="") return;
                int width = TextRenderer.MeasureText(draw,text,font,Size.Empty,flags).Width;
                var line = new TextLineRegion { Text=hint ?? text, Bounds=new Rectangle(x,y+5,width,11) };
                line.Words.Add(new TextWordRegion { Text=line.Text, Bounds=line.Bounds });
                read.Lines.Add(line);
            }
            Line(12,12,"Profile");
            Line(105,12,choice,"");
            Line(315,12,"Open");
            Line(12,47,"Station");
            Line(105,47,address,"Pump-12Bine");
            Line(12,82,"Team");
            Line(105,82,"Operators");
            draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        string raw = read.RawText = read.Text = string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text));
        var station = read.Lines[3];
        image.SetPixel(220,58,Color.Cyan);
        OcrFontProof.RecoverEditFields(read,image,default);
        Check(read.Text==raw && read.Lines.Count==6 && station.Text=="Pump-12Bine",
            "A plain field cannot supply an omitted choice and an unmatched color blocks a slash correction");
        image.SetPixel(220,58,Color.White);
        for (int i=0;i<5;i++)
        {
            image.SetPixel(283+i,21+i,Color.Gray);
            image.SetPixel(292-i,21+i,Color.Gray);
        }
        foreach (int x in new[]{283,287})
        {
            Color previous=image.GetPixel(x,21);
            image.SetPixel(x,21,x==283 ? Color.FromArgb(254,previous) : Color.DarkGray);
            OcrFontProof.RecoverEditFields(read,image,default);
            Check(read.Lines.Count==6 && !read.Lines.Any(l=>l.Text==choice),
                "Do not insert an omitted option next to a transparent or interrupted chevron");
            image.SetPixel(x,21,previous);
        }
        OcrFontProof.RecoverEditFields(read,image,default);
        Check(read.RawText==raw && read.Lines.Count==7 && read.Lines[1].Text==choice &&
            read.Lines[1].RecognitionClipBounds.Right<283 && read.Lines[1].Words.Count==3 &&
            read.Lines[4]==station && station.Text==address && station.Words.Single().Text==address,
            "A clipped combo selection and a fused separator require complete rectangular GDI evidence: "+read.Text);
    }
}
