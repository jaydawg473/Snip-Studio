using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckColoredCaptions()
    {
        // Keep the counters, link and heading unrelated to the reported
        // screenshots. Check both directions, including real rn and m.
        string[] printed=["Open attachments (14)","Return timing summary","Summer reading list","Month end (21"];
        string[] detected=["Open attachments (141","Retum timing summary","Surnmer reading list","Month end (21"];
        using var source=new Bitmap(430,188);
        using var span=new Font("Segoe UI",16,FontStyle.Underline,GraphicsUnit.Pixel);
        using var heading=new Font("Segoe UI",16,FontStyle.Bold,GraphicsUnit.Pixel);
        using var ink=new SolidBrush(Color.FromArgb(167,221,208));
        using var blue=new SolidBrush(Color.FromArgb(0,98,174));
        var read=new TextRecognitionResult { Available=true };
        using (var g=Graphics.FromImage(source))
        {
            g.Clear(Color.FromArgb(24,33,42));
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            for (int i=0;i<printed.Length;i++)
            {
                int y=10+i*43;
                bool link=i is 0 or 3;
                var face=link ? span : heading;
                if (link) g.FillRectangle(Brushes.White,0,y-5,source.Width,37);
                g.DrawString(printed[i],face,link ? blue : ink,14,y);
                var line=new TextLineRegion { Text=detected[i],
                    Bounds=new RectangleF(16,y+3,g.MeasureString(printed[i],face).Width-4,18) };
                foreach(string word in detected[i].Split(' '))
                    line.Words.Add(new TextWordRegion { Text=word,Bounds=line.Bounds });
                read.Lines.Add(line);
            }
        }
        read.RawText=read.Text=string.Join(Environment.NewLine,detected);
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        for(int i=0;i<printed.Length;i++)
        {
            var line=read.Lines[i];
            Check(line.Text==printed[i] && string.Join(" ",line.Words.Select(w=>w.Text))==printed[i],
                $"Confirm colored control including letter pairs and digits {i} got '{line.Text}'");
        }
        Check(read.RawText==string.Join(Environment.NewLine,detected) &&
            read.Text==string.Join(Environment.NewLine,printed),"Retain source alternatives separately from corrected copy order");
    }

    private static void CheckCompactCaptions()
    {
        using var source=new Bitmap(390,166);
        using var main=new Font("Segoe UI",12,GraphicsUnit.Pixel);
        using var small=new Font("Tahoma",11,GraphicsUnit.Pixel);
        using var text=new SolidBrush(Color.FromArgb(32,32,32));
        var read=new TextRecognitionResult { Available=true };
        string[] truth=["Overwrite each copy","Photo 190 - Stairwell.jpg","Use advanced mode","OK"];
        string[] hints=["Ovenærite each copy","Photo 190 - Stainæell.jpg","use advanced mode","0K"];
        var mark=new Rectangle(12,15,13,13);
        using(var g=Graphics.FromImage(source))
        {
            g.Clear(Color.WhiteSmoke);
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            g.FillRectangle(Brushes.Navy,mark);
            for(int i=0;i<truth.Length;i++)
            {
                int y=12+i*38;
                var font=i<2 ? main : small;
                g.DrawString(truth[i],font,text,27,y);
                var measured=g.MeasureString(truth[i],font);
                var line=new TextLineRegion { Text=hints[i],
                    Bounds=new Rectangle(29,y+3,(int)measured.Width-4,12) };
                foreach(string word in hints[i].Split(' '))
                    line.Words.Add(new TextWordRegion { Text=word, Bounds=line.Bounds });
                read.Lines.Add(line);
            }
        }
        read.Lines[0].ExcludedGraphicBounds=mark;
        read.ProtectedGraphics.Add(mark);
        read.RawText=read.Text=string.Join(Environment.NewLine,hints);
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        for(int i=0;i<truth.Length;i++)
        {
            var line=read.Lines[i];
            Check(line.Text==truth[i] && string.Join(" ",line.Words.Select(w=>w.Text))==truth[i],
                $"Recover compact caption {i} from the unmodified raster, got '{line.Text}'");
        }
        Check(read.Lines[0].ExcludedGraphicBounds==mark && !read.Lines[0].Bounds.IntersectsWith(mark) &&
            read.ProtectedGraphics.Single()==mark && read.RawText==string.Join(Environment.NewLine,hints),
            "Keep neighboring checkbox and original OCR intact");
        var last=read.Lines[^1];
        last.Words[0].Text=last.Text=hints[^1];
        var originalBox=last.Bounds;
        var wordBox=last.Words.Single().Bounds;
        // Change a colored edge only on the unchanged second glyph.
        int edge=(int)last.Bounds.Right-1;
        int top=(int)last.Bounds.Top;
        var previous=source.GetPixel(edge,top);
        source.SetPixel(edge,top,Color.FromArgb(previous.R^1,previous.G,previous.B));
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        Check(last.Text==truth[^1] && last.Words.Single().Text==truth[^1] &&
            last.Bounds==originalBox && last.Words.Single().Bounds==wordBox,
            "An exact initial can be verified despite a different trailing diagonal");
        source.SetPixel(edge,top,previous);
        last.Words[0].Text=last.Text=hints[^1];
        source.SetPixel((int)last.Bounds.Left+1,(int)last.Bounds.Top+2,Color.Magenta);
        OcrFontProof.RecoverInterfaceRows(read,source,default);
        Check(last.Text==hints[^1],"Do not change a short caption on conflicting pixels");

        // A real zero and an already correct all-uppercase label must not
        // be changed by short-caption repair. Use fractional OCR bounds.
        using var controls=new Bitmap(240,58);
        var original=new TextRecognitionResult { Available=true, Text="0K\r\nVO" };
        using(var g=Graphics.FromImage(controls))
        {
            g.Clear(Color.FromArgb(253,253,253));
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            foreach (var (value,x) in new[]{("0K",22),("VO",114)})
            {
                g.DrawString(value,small,text,x,13);
                var box=new RectangleF(x+2.5f,15.5f,16.5f,10);
                var label=new TextLineRegion { Text=value,Bounds=box };
                label.Words.Add(new TextWordRegion { Text=value,Bounds=box });
                original.Lines.Add(label);
            }
        }
        OcrFontProof.RecoverInterfaceRows(original,controls,default);
        Check(original.Lines.Select(l=>l.Text).SequenceEqual(new[]{"0K","VO"}) &&
            original.Lines.All(l=>l.Words.Single().Text==l.Text),
            "A genuine digit and an already correct caption survive short-label repair");

        // An adjacent label must not decide the capitalization of a
        // clearly separated first word. Use separate OCR word boxes.
        foreach (string lead in new[]{"Run","run"})
        {
            using var caption=new Bitmap(230,44);
            using (var g=Graphics.FromImage(caption))
            {
                g.Clear(Color.WhiteSmoke);
                g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
                g.DrawString(lead,small,text,12,12);
                g.DrawString("tasks now",small,text,48,12);
            }
            var state=new TextRecognitionResult { Available=true, Text="run tasks now" };
            var field=new TextLineRegion { Text=state.Text,Bounds=new RectangleF(14,14,85,11) };
            field.Words.Add(new TextWordRegion { Text="run",Bounds=new RectangleF(14,14,19,11) });
            field.Words.Add(new TextWordRegion { Text="tasks",Bounds=new RectangleF(50,14,23,11) });
            field.Words.Add(new TextWordRegion { Text="now",Bounds=new RectangleF(77,14,20,11) });
            state.Lines.Add(field);
            OcrFontProof.RecoverInterfaceRows(state,caption,default);
            Check(field.Text==lead+" tasks now" && field.Words[0].Text==lead &&
                field.Words[1].Text=="tasks" && field.Words[1].Bounds.X==50,
                "Only change the initial when the complete first word confirms its case");
        }
    }

    private static void CheckIsolatedLabelWords()
    {
        using var image=new Bitmap(370,224);
        using var face=new Font("Tahoma",15,GraphicsUnit.Pixel);
        var read=new TextRecognitionResult { Available=true };
        string[] printed=["Burn","Timers","K-1,","K-I,","K-1,","Burn"];
        string[] reported=["Bum","Tirners","K-I,","K-I,","K-I,","Bum"];
        var marks=new List<RectangleF>();
        using (var g=Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            for (int i=0;i<printed.Length;i++)
            {
                int y=8+34*i;
                var mark=new Rectangle(6,y+4,13,13);
                marks.Add(mark);
                g.DrawRectangle(Pens.Navy,mark);
                read.ProtectedGraphics.Add(mark);
                var line=new TextLineRegion { Text="Select  "+reported[i]+" now.",ExcludedGraphicBounds=mark };
                void Word(int x,string value,string hint)
                {
                    g.DrawString(value,face,Brushes.Black,x,y);
                    var area=new RectangleF(x,y+2,(int)Math.Ceiling(g.MeasureString(value,face).Width),17);
                    line.Words.Add(new TextWordRegion { Text=hint,Bounds=area });
                    line.Bounds=line.Bounds.IsEmpty ? area : RectangleF.Union(line.Bounds,area);
                }
                Word(25,"Select","Select");
                Word(106,printed[i],reported[i]);
                Word(200,"now.","now.");
                read.Lines.Add(line);
            }
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        // A change to the red channel alone must invalidate the candidate.
        image.SetPixel(105,8+34*4+6,Color.FromArgb(254,255,255));
        read.Lines[5].RecognitionClipBounds=read.Lines[5].Bounds;
        string raw=read.RawText=read.Text=string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text));
        const string secondary="Burn Timers K-1,";
        read.RecoveryRawText=secondary;
        var geometry=read.Lines.Select(l=>(l.Bounds,l.Words[1].Bounds,l.ExcludedGraphicBounds)).ToArray();
        OcrFontProof.RecoverInterfaceRows(read,image,default);
        for (int i=0;i<printed.Length;i++)
        {
            var line=read.Lines[i];
            string expected=i>=4 ? reported[i] : printed[i];
            Check(line.Text=="Select  "+expected+" now." && line.Words[1].Text==expected &&
                line.Words[0].Text=="Select" && line.Words[2].Text=="now." &&
                (line.Bounds,line.Words[1].Bounds,line.ExcludedGraphicBounds)==geometry[i],
                $"Preserve exact label spacing, punctuation and bounds on row {i}, got '{line.Text}'");
        }
        Check(read.RawText==raw && read.RecoveryRawText==secondary && read.ProtectedGraphics.SequenceEqual(marks) &&
            read.Text==string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text)),
            "Retain initial OCR, alternate reads, order and neighboring control exclusions");
    }

    private static void CheckPairedLabelWords()
    {
        using var image=new Bitmap(360,182);
        using var face=new Font("Tahoma",15,GraphicsUnit.Pixel);
        var read=new TextRecognitionResult { Available=true };
        // Both corrections, neither, and either one independently. A real
        // numeric range and a real undashed code must remain selectable.
        (string First,string Last)[] printed=
            [("D-03","D-09"),("D03","0-09"),("D-03","0-09"),("D03","D-09"),
             ("I-1","I-09"),("I-I","1-09"),("I-1","1-09"),("I-I","I-09")];
        const string input="D03  /   0-09";
        using (var g=Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            for (int i=0;i<printed.Length;i++)
            {
                int y=9+20*i;
                var line=new TextLineRegion { Text=i<4 ? input : "I-I  /   1-09" };
                void Word(int x,string value,string hint)
                {
                    g.DrawString(value,face,Brushes.Black,x,y);
                    var bounds=new RectangleF(x,y+2,(int)Math.Ceiling(g.MeasureString(value,face).Width),17);
                    line.Words.Add(new TextWordRegion { Text=hint,Bounds=bounds });
                    line.Bounds=line.Bounds.IsEmpty ? bounds : RectangleF.Union(line.Bounds,bounds);
                }
                Word(24,printed[i].First,i<4 ? "D03" : "I-I");
                Word(93,"/","/");
                Word(145,printed[i].Last,i<4 ? "0-09" : "1-09");
                read.Lines.Add(line);
            }
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        string raw=read.RawText=read.Text=string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text));
        var boxes=read.Lines.SelectMany(l=>l.Words.Select(w=>w.Bounds)).ToArray();
        OcrFontProof.RecoverInterfaceRows(read,image,default);
        for (int i=0;i<printed.Length;i++)
        {
            var line=read.Lines[i];
            var (first,last)=printed[i];
            Check(line.Text==first+"  /   "+last &&
                line.Words.Select(w=>w.Text).SequenceEqual(new[] {first,"/",last}),
                $"Verify each neighboring code independently, row {i} got '{line.Text}'");
        }
        Check(read.Lines.SelectMany(l=>l.Words.Select(w=>w.Bounds)).SequenceEqual(boxes) &&
            read.RawText==raw && read.Text==string.Join(Environment.NewLine,read.Lines.Select(l=>l.Text)),
            "Keep ordinal text, raw transcript and original selection bounds after multiple substitutions");
    }

    private static void CheckLabelPrefixRounding()
    {
        // Two observed ClearType rasters for the diagonal of a 15px
        // Tahoma capital. Each variant spans three rows of one glyph.
        int[] light=[0xe09c48,0xffe09c,0x480048,0xffffe0,0x9c4800];
        int[] dark=[0xbf7400,0xffbf74,0x000048,0xffffbf,0x740000];
        Point[] offsets=[new(6,4),new(6,5),new(7,5),new(6,6),new(7,6)];
        using var face=new Font("Tahoma",15,GraphicsUnit.Pixel);
        foreach (var variant in new[] {light,dark})
        {
            Test("A-1",variant,true,false);
            Test("A-I",variant,false,false);
            Test("A-1",variant,false,true);
        }
        void Test(string printed,int[] variant,bool restore,bool corrupt)
        {
            using var image=new Bitmap(350,60);
            var read=new TextRecognitionResult { Available=true };
            var line=new TextLineRegion { Text="Inspect A-I or A-9" };
            using (var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
                void Word(int x,string actual,string hint)
                {
                    g.DrawString(actual,face,Brushes.Black,x,12);
                    var bounds=new RectangleF(x,14,(int)Math.Ceiling(g.MeasureString(actual,face).Width),17);
                    line.Words.Add(new TextWordRegion { Text=hint,Bounds=bounds });
                    line.Bounds=line.Bounds.IsEmpty ? bounds : RectangleF.Union(line.Bounds,bounds);
                }
                Word(12,"Inspect","Inspect");
                Word(110,printed,"A-I");
                Word(185,"or","or");
                Word(260,"A-9","A-9");
                g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            }
            foreach (int left in new[]{110,260})
            {
                int x0=left+40,y0=40;
                for (int y=10;y<35;y++)
                for (int x=left;x<left+32;x++)
                    if (image.GetPixel(x,y).ToArgb()!=-1)
                    { x0=Math.Min(x0,x); y0=Math.Min(y0,y); }
                for (int i=0;i<offsets.Length;i++)
                {
                    int x=x0+offsets[i].X,y=y0+offsets[i].Y;
                    int actual=image.GetPixel(x,y).ToArgb()&0xffffff;
                    Check(actual==light[i] || actual==dark[i],"Shared initial has one of the measured raster phases");
                    image.SetPixel(x,y,Color.FromArgb(unchecked((int)0xff000000)|variant[i]));
                }
                if (left==110 && corrupt)
                {
                    var c=image.GetPixel(x0+18,y0+5);
                    image.SetPixel(x0+18,y0+5,Color.FromArgb(c.R^1,c.G,c.B));
                }
            }
            read.Lines.Add(line);
            string raw=read.RawText=read.Text=line.Text;
            var bounds=line.Words.Select(w=>w.Bounds).ToArray();
            OcrFontProof.RecoverInterfaceRows(read,image,default);
            Check(read.RawText==raw && read.Text==line.Text &&
                line.Text==(restore ? "Inspect A-1 or A-9" : raw) &&
                line.Words[1].Text==(restore ? "A-1" : "A-I") &&
                line.Words.Select(w=>w.Bounds).SequenceEqual(bounds),
                "Repeated prefix preserves an exact identifier tail and vetoes a changed digit or a genuine letter");
        }
    }

    private static void CheckLabelWordMargin()
    {
        // A neighboring character can extend one blue sample to the left
        // of its native box. The disputed identifier still needs a complete
        // two-pixel margin. A shift inside the margin must stop the repair.
        foreach (bool inside in new[] { false,true })
        {
            using var image=new Bitmap(340,48);
            using var font=new Font("Tahoma",13,GraphicsUnit.Pixel);
            var line=new TextLineRegion { Text="I-5 and 1-2 to" };
            using (var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
                void Word(int x,int width,string printed,string hint)
                {
                    g.DrawString(printed,font,Brushes.Black,x,10);
                    var bounds=new RectangleF(x,11,width,16);
                    line.Words.Add(new TextWordRegion { Text=hint,Bounds=bounds });
                    line.Bounds=line.Bounds.IsEmpty ? bounds : RectangleF.Union(line.Bounds,bounds);
                }
                Word(12,28,"I-5","I-5");
                Word(70,29,"and","and");
                Word(132,24,"I-2","1-2");
                Word(159,22,"to","to");
            }
            image.SetPixel(inside ? 157 : 158,16,Color.FromArgb(255,255,224));
            var read=new TextRecognitionResult { Available=true,Text=line.Text,RawText=line.Text };
            read.Lines.Add(line);
            var original=line.Words[2].Bounds;
            OcrFontProof.RecoverInterfaceRows(read,image,default);
            Check(read.RawText=="I-5 and 1-2 to" && line.Words[2].Bounds==original &&
                line.Words[2].Text==(inside ? "1-2" : "I-2") &&
                line.Text==(inside ? read.RawText : "I-5 and I-2 to") && read.Text==line.Text,
                "Only the shared edge of a confirmed neighboring word can sit outside the identifier proof");
        }
    }

    private static void CheckInterfaceRows()
    {
        CheckLabelWordMargin();
        CheckChecklistMark();
        CheckLabelPrefixRounding();
        CheckPairedLabelWords();
        CheckIsolatedLabelWords();
        CheckCompactCaptions();
        CheckColoredCaptions();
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
