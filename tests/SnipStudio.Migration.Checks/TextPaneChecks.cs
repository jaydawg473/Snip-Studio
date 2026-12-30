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
        CheckEditorBand();
        CheckPaneGlyphCandidates();
        CheckPanePixels();
    }

    private static void CheckEditorBand()
    {
        string[] printed =
        [
            "switch (state):",
            "case \"active\":",
            "result = head + tail",
            "send(I, a | b, \"x,y\");"
        ];
        int[] origins=[22,41,60,60];
        using var image=new Bitmap(440,192,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var font=new Font("Consolas",17,GraphicsUnit.Pixel);
        using var format=StringFormat.GenericDefault;
        float pitch;
        using (var draw=Graphics.FromImage(image))
        {
            draw.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            draw.Clear(Color.DarkSlateBlue);
            draw.FillRectangle(Brushes.MidnightBlue,0,30,image.Width,128);
            pitch=draw.MeasureString("MM",font,4096,format).Width-draw.MeasureString("M",font,4096,format).Width;
            for (int i=0;i<printed.Length;i++)
                draw.DrawString(printed[i],font,i%2==0 ? Brushes.White : Brushes.LightGreen,origins[i],35+i*29,format);
        }
        var title=new TextLineRegion { Text="Snippet",Bounds=new Rectangle(41,6,54,16) };
        var status=new TextLineRegion { Text="Editing",Bounds=new Rectangle(22,166,51,15) };
        TextRecognitionResult Read(bool protect=false,bool clip=false)
        {
            var native=new TextRecognitionResult { Available=true };
            native.Lines.Add(title);
            void Add(int row,params (int Cell,string Text)[] pieces)
            {
                var line=new TextLineRegion { Text=string.Join(" ",pieces.Select(p=>p.Text)) };
                foreach (var (cell,text) in pieces)
                {
                    float w=text=="I" ? 2 : text.Length*pitch-2;
                    var area=new RectangleF(origins[row]+3+(cell+text.Length*.5f)*pitch-w/2,38+29*row,w,16);
                    line.Words.Add(new TextWordRegion { Text=text,Bounds=area });
                    line.Bounds=line.Words.Count==1 ? area : RectangleF.Union(line.Bounds,area);
                }
                native.Lines.Add(line);
            }
            Add(0,(0,"switch"),(7,"(state)"),(14,":"));
            Add(1,(0,"case"),(5,"\"active\""),(13,":"));
            Add(2,(0,"result"),(7,"="),(9,"head"),(14,"+"));
            Add(2,(16,"tail"));
            Add(3,(0,"send(I,"),(8,"a"),(10,"I"),(12,"b,"),(15,"\"x,"),(18,"y\");"));
            native.Lines.Add(status);
            if (protect) native.ProtectedGraphics.Add(new Rectangle(160,125,3,16));
            if (clip) native.Lines[3].RecognitionClipBounds=native.Lines[3].Bounds;
            native.Text=native.RawText=string.Join(Environment.NewLine,native.Lines.Select(l=>l.Text));
            OcrFontProof.RecoverTextPane(native,image,default);
            return native;
        }
        var read=Read();
        Check(read.Lines[0]==title && read.Lines[^1]==status &&
            read.Lines.Skip(1).SkipLast(1).Select(l=>l.Text).SequenceEqual(printed) &&
            read.RawText!=read.Text && read.Lines.Skip(1).SkipLast(1).All(l=>l.Words.Count>0 &&
                l.Words.All(w=>l.Bounds.Contains(w.Bounds))),
            "Independent row origins preserve literal I, verified bars, adjacent punctuation and split operands");
        bool Unchanged(TextRecognitionResult r) => r.Text==r.RawText && r.Lines.Count==7;
        Check(Unchanged(Read(protect:true)) && Unchanged(Read(clip:true)),
            "Protected marks and independent recognition clips block editor row reconstruction");
        image.SetPixel(379,142,Color.FromArgb(26,25,112));
        Check(Unchanged(Read()),"A one-channel change in a row margin rejects the entire editor band");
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

    private static void CheckPaneGlyphCandidates()
    {
        // Each mask element represents coverage of three color channels.
        string stem=new('\u0007',10);
        string shifted=stem[..^1]+'\u0006';
        var letters=new Dictionary<string,char>(StringComparer.Ordinal) { [stem]='j' };
        Check(OcrFontProof.ProposePaneGlyph(letters,shifted)=='j',
            "A unique single-channel fringe can propose a glyph for full-row verification");
        Check(OcrFontProof.ProposePaneGlyph(letters,stem[..^1]+'\0')=='\0',
            "A missing solid pixel exceeds the subpixel proposal limit");
        var wide=new Dictionary<string,char>(StringComparer.Ordinal) { [stem]='w' };
        string diagonal="\u0006\u0007\u0003\u0007\u0006"+stem[5..];
        Check(OcrFontProof.ProposePaneGlyph(wide,diagonal)=='w',
            "Three separate single-channel shifts can propose the same diagonal letter");
        Check(OcrFontProof.ProposePaneGlyph(wide,diagonal[..^1]+'\u0003')=='\0',
            "A fourth channel shift cannot propose a glyph");
        letters[stem[..^1]+'\u0004']='i';
        Check(OcrFontProof.ProposePaneGlyph(letters,shifted)=='\0',
            "Two competing glyphs cannot resolve a subpixel ambiguity");
        letters[stem[..^1]+'\u0004']='j';
        Check(OcrFontProof.ProposePaneGlyph(letters,shifted)=='j',
            "Multiple matching subpixel phases of a single glyph agree");
        letters[stem[..^1]+'\u0004']=' ';
        Check(OcrFontProof.ProposePaneGlyph(letters,shifted)=='\0',
            "A candidate matching the space mask cannot introduce or remove a word boundary");
        letters[stem[..^1]+'\u0004']='\0';
        Check(OcrFontProof.ProposePaneGlyph(letters,shifted)=='\0',
            "An unresolved atlas collision cannot contribute a glyph");
    }

    private static void CheckPanePixels()
    {
        const string label="WMN-0495";
        const int stride=157;
        var box=new Rectangle(3,2,149,21);
        int paper=Color.White.ToArgb();
        int origin=box.Left+3;
        byte[] Render(string text)
        {
            using var image=new Bitmap(box.Width,box.Height);
            using var g=Graphics.FromImage(image);
            using var font=new Font("Courier New",13,GraphicsUnit.Pixel);
            using var format=StringFormat.GenericDefault;
            g.Clear(Color.White);
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.DrawString(text,font,Brushes.Black,0,0,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            return TextRecognition.ReadPixels(image);
        }
        byte[] Embed(byte[] row)
        {
            var image=new byte[4*stride*(box.Bottom+3)];
            for (int y=0;y<box.Height;y++)
                Array.Copy(row,4*y*box.Width,image,4*((y+box.Top)*stride+box.Left),4*box.Width);
            return image;
        }
        var raster=Render(label);
        bool Matches(byte[] source,string text=label) =>
            OcrFontProof.MatchPanePixels(source,stride,box,raster,text,paper,origin,8.036f);
        Check(Matches(Embed(raster)), "Identical panel pixels pass with a nonzero inset and larger source stride");
        Check(!Matches(Embed(Render("WNN-0495"))), "A different rendered letter invalidates the row");
        Check(!Matches(Embed(Render("WMN-0496"))), "A different rendered digit invalidates the row");

        // Model two neighboring ClearType edge pixels using a known pair
        // of adjacent levels. Keep a separate copy of each level in the
        // same raster to make the palette check independent of the font.
        Array.Fill(raster,(byte)255);
        int x=14,y0=8;
        int pixel=4*(y0*box.Width+x);
        byte[] before=[55,39,34,255,255,196,126,255];
        byte[] after=[99,38,34,255,255,226,162,255];
        before.CopyTo(raster,pixel);
        after.CopyTo(raster,pixel+4*box.Width);
        int at=4*((y0+box.Top)*stride+box.Left+x);
        var pair=Embed(raster);
        after.CopyTo(pair,at);
        Check(Matches(pair), "Paired alphabetic ClearType fringes can move by an adjacent measured level");
        Check(!Matches(pair,"W8N-0495"), "Even paired fringes cannot change a digit");
        Check(!Matches(pair,"W.N-0495"), "Even paired fringes cannot change punctuation");
        pair[at+3]=254;
        Check(!Matches(pair), "A one-level alpha change fails even on a matched fringe pair");
        pair[at+3]=255;
        pair[at+6]--;
        Check(!Matches(pair), "A tint missing from the rendered palette rejects a paired fringe");
        var isolated=Embed(raster);
        isolated[at+2]++;
        Check(!Matches(isolated), "One altered red level fails the full-color check");
        isolated=Embed(raster);
        isolated[at]=after[0];
        Check(!Matches(isolated), "One isolated measured fringe is insufficient");
        isolated=Embed(raster);
        after.CopyTo(isolated,at-4*stride);
        Check(!Matches(isolated), "New background ink cannot be explained by ClearType fringes");

        // A cold and warmed synthetic diagonal differed at five pixels.
        // Rebuild both ramps explicitly so the test also exercises this
        // branch on machines where the two native renders are identical.
        const string diagonal="AW03-TEST-00-051";
        Array.Fill(raster,(byte)255);
        var cold=new byte[raster.Length];
        Array.Fill(cold,(byte)255);
        void Edge(int dx,int dy,uint source,uint render)
        {
            int p=pixel+4*(dy*box.Width+dx);
            BitConverter.GetBytes(source).CopyTo(cold,p);
            BitConverter.GetBytes(render).CopyTo(raster,p);
            // The remainder of the row supplies the observed palette.
            BitConverter.GetBytes(source).CopyTo(cold,p+4*40);
            BitConverter.GetBytes(source).CopyTo(raster,p+4*40);
        }
        Edge(0,0,0xFF222663,0xFF222687);
        Edge(1,0,0xFFA2E2FF,0xFFC3FFFF);
        Edge(0,2,0xFF55A4E4,0xFF7EC4FF);
        Edge(1,4,0xFF552687,0xFF5559A9);
        Edge(2,4,0xFFC3E2A9,0xFFFFE2A9);
        // The red ramp includes an intermediate 226 between 195 and 255.
        raster[pixel+4*50+2]=cold[pixel+4*50+2]=226;
        Check(Matches(Embed(cold),diagonal),
            "A measured two-level endpoint is supported by same-direction shifts on that letter");
        cold[pixel+4+2]=raster[pixel+4+2];
        cold[pixel+8*box.Width+2]=raster[pixel+8*box.Width+2];
        Check(!Matches(Embed(cold),diagonal),
            "An endpoint jump without same-channel corroboration fails even on a connected stroke");
    }
}
