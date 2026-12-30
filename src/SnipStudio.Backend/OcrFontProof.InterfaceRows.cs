#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Candidate search only. A descending stem may cross the underline.
    // Interpolate the single covered row where both neighbors agree,
    // then require an independent render against the unmodified bitmap.
    private static Strip? UnderlineBody(Strip run,int rule)
    {
        if (rule<4 || rule>=run.H || run.Ink.AsSpan(rule*run.W,run.W).IndexOfAnyExcept(run.Pen)>=0) return null;
        int left=run.W,right=0,bottom=0;
        var mask=(byte[])run.Ink.Clone();
        for (int y=0;y<run.H;y++)
        for (int x=0;x<run.W;x++)
        {
            int i=y*run.W+x;
            if (y==rule) mask[i]=y+1<run.H && mask[i-run.W]==mask[i+run.W] ? mask[i-run.W] : run.Paper;
            if (mask[i]==run.Paper) continue;
            left=Math.Min(left,x);
            right=Math.Max(right,x+1);
            bottom=y+1;
        }
        if (right-left<8 || bottom<5) return null;
        var box=new Rectangle(run.Area.X+left,run.Area.Y,right-left,bottom);
        var ink=new byte[box.Width*box.Height];
        for(int y=0;y<bottom;y++) Array.Copy(mask,y*run.W+left,ink,y*box.Width,box.Width);
        return new Strip(run.Row,box,ink,run.Paper,run.Pen);
    }

    // A compact caption can have a perfectly identifiable initial while
    // the unchanged letters have slightly different antialiasing. Only
    // split on a clear ink boundary. Verify every ARGB pixel of the first
    // glyph, including its fringe, and retain all other text and geometry.
    private static bool ProveInitial(Bitmap source, Strip run, Rectangle box,
        Font font, Bitmap canvas, Graphics g, StringFormat standard, StringFormat fmt)
    {
        int gap=0;
        for (int x=0;x<run.W;x++)
        {
            bool blank=true;
            for (int y=0;y<run.H;y++)
                if (run.Ink[y*run.W+x]!=run.Paper) { blank=false; break; }
            if (blank) { gap=x; break; }
        }
        if (gap<4 || gap>run.H*2 || run.W-gap<4) return false;
        var clip=Rectangle.FromLTRB(box.Left,box.Top,run.Area.Left+gap+1,box.Bottom);
        if (Crop(source,run.Row,clip) is not { } first || first.W!=gap) return false;
        bool Paint(string glyph) =>
            VerifyNativeInk(source,first,glyph,font,canvas,g,clip,format:standard) ||
            VerifyNativeInk(source,first,glyph,font,canvas,g,clip,format:fmt);
        return Paint("O") && !Paint("0");
    }

    // For multi-word controls, use the gap between the first two OCR
    // words. A long caption can have different kerning further down the
    // line. Case changes still require an exact, unambiguous word raster.
    private static bool ProveFirstWord(Bitmap source, Strip run, Rectangle box, Font font,
        Bitmap canvas, Graphics g, StringFormat standard, StringFormat fmt)
    {
        var line=run.Row;
        if (line.Words.Count<2 || string.Join(" ",line.Words.Select(w=>w.Text))!=line.Text) return false;
        var first=line.Words[0];
        var next=line.Words[1];
        if (first.Text.Length is < 2 or > 24 || !char.IsAsciiLetterLower(first.Text[0]) ||
            first.Bounds.Right+1>next.Bounds.Left || next.Bounds.Left>run.Area.Right) return false;
        int split=(int)Math.Floor((first.Bounds.Right+next.Bounds.Left)/2);
        if (split<=run.Area.Left || split>=run.Area.Right) return false;
        var clip=Rectangle.FromLTRB(box.Left,box.Top,split,box.Bottom);
        if (Crop(source,line,clip) is not { } word) return false;
        bool Paint(string value) =>
            VerifyNativeInk(source,word,value,font,canvas,g,clip,format:standard) ||
            VerifyNativeInk(source,word,value,font,canvas,g,clip,format:fmt);
        return Paint(char.ToUpperInvariant(first.Text[0])+first.Text[1..]) && !Paint(first.Text);
    }

    // Propose one visual confusion at a time. Re-render the complete
    // caption before accepting a change, including spaces and underline.
    private static IEnumerable<string> CaptionAlternates(string text, bool link)
    {
        if (link && text[^1] is '1' or 'I' or 'l' or '|')
        {
            int left=text.LastIndexOf('(');
            if (left>=0 && left<text.Length-2 && text.LastIndexOf(')')<left)
                yield return text[..^1]+")";
        }
        for (int i=0;i<text.Length;i++)
        {
            if (text[i]=='m') yield return text[..i]+"rn"+text[(i+1)..];
            if (text[i]=='r' && i+1<text.Length && text[i+1]=='n')
                yield return text[..i]+"m"+text[(i+2)..];
        }
    }

    // A second read can separate two letters that the first read joined.
    // Compact hyphenated identifiers also admit competing stem readings.
    // Neither source of proposals determines the spelling.
    private static IEnumerable<string> LabelWordAlternates(string text, HashSet<string> recovered,
        List<TextWordRegion> row)
    {
        if (recovered.Count>0)
            foreach (string option in CaptionAlternates(text,false))
                if (recovered.Contains(option)) yield return option;
        for (int i=2;i<text.Length;i++)
        {
            if (text[i-1]!='-' || !char.IsAsciiLetterOrDigit(text[i-2]) ||
                text[i] is not ('I' or 'l' or '1') || i+1<text.Length && char.IsLetter(text[i+1])) continue;
            foreach (char stem in "Il1")
                if (stem!=text[i]) yield return text[..i]+stem+text[(i+1)..];
        }

        // Nearby identifiers can supply a missing separator or a possible
        // letter prefix. Keep each suffix verbatim, including leading zeros.
        // The candidate must still reproduce this word's own pixels.
        if (CodeParts(text) is not { } current) yield break;
        foreach (var other in row)
        {
            if (other.Text==text || CodeParts(other.Text,prefixOnly:true) is not { } peer ||
                current.Prefix.Length!=peer.Prefix.Length || !current.Dashed && !peer.Dashed) continue;
            string prefix=current.Prefix.All(char.IsAsciiLetterUpper) ? current.Prefix : peer.Prefix;
            if (!prefix.All(char.IsAsciiLetterUpper)) continue;
            string candidate=prefix+"-"+current.Suffix;
            if (candidate!=text) yield return candidate;
        }

        static (string Prefix,string Suffix,bool Dashed)? CodeParts(string value,bool prefixOnly=false)
        {
            if (value.Length is <2 or >12) return null;
            int dash=value.IndexOf('-');
            int split=dash;
            if (split<0)
            {
                split=0;
                while (split<value.Length && char.IsAsciiLetterUpper(value[split])) split++;
            }
            if (split is <1 or >4) return null;
            string prefix=value[..split], suffix=value[(dash<0 ? split : split+1)..];
            // Corrections on a line are committed together. A second
            // identifier can supply its letter prefix even if its own
            // trailing stem has not yet been resolved. Never copy that stem.
            bool unresolved=prefixOnly && dash>=0 && (suffix is "I" or "l");
            if (suffix.Length==0 || !unresolved && !suffix.All(char.IsAsciiDigit) ||
                !prefix.All(char.IsAsciiLetterUpper) && !prefix.All(char.IsAsciiDigit)) return null;
            return (prefix,suffix,dash>=0);
        }
    }

    // A single Windows label can have a different background or weight
    // than every neighboring row. Decode the whole run independently of
    // provider spelling. Verify the full ARGB raster of the changed region.
    internal static void RecoverInterfaceRows(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            Math.Abs(result.TextAngle ?? 0) > 1 || result.Lines.Count is < 1 or > 64 ||
            source.Width is < 80 or > 3000 || source.Height > 2200) return;
        var budget=new WorkBudget();
        var buffer=new AtlasBuffer();
        var faces=new Dictionary<(string,int,byte,byte),Atlas>();
        using var canvas=new Bitmap(Math.Min(1300,source.Width+64),Cell);
        using var g=Graphics.FromImage(canvas);
        g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        using var fmt=CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
        using var standard=StringFormat.GenericDefault;
        // Leave room for both members of up to eight paired identifiers.
        int trials=0, captionChecks=96, wordChecks=16;
        var recovered=result.RecoveryRawText is { Length: >0 and <=16384 } raw
            ? raw.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Take(512).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var substitutions=new List<(TextLineRegion Line,int Start,TextWordRegion Word,string Value)>();
        var changes=new List<(TextLineRegion Line, Strip Ink, string Text, List<TextWordRegion> Words)>();
        var frame=new Rectangle(Point.Empty,source.Size);
        static bool ShortLabel(TextLineRegion l) => l.Words.Count==1 && l.Text.Length is >=2 and <=4 &&
            l.Text.Any(char.IsAsciiDigit) && l.Text.Any(char.IsAsciiLetter);
        // Spend the bounded search on mixed short captions and uncertain
        // glyphs before rows made entirely of ordinary words. Only the
        // order of the checks changes, never the document's reading order.
        foreach (var line in result.Lines.OrderByDescending(l=>ShortLabel(l) ||
            l.Text.Length<=124 && l.Text.Any(c=>c>127)))
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted || trials>=640) break;
            bool shortLabel=ShortLabel(line);
            if (line.Text.Length>124 || line.Bounds.Width>1120 ||
                !shortLabel && (line.Text.Length<5 || line.Bounds.Width<28 || line.Words.Count<2) ||
                line.Bounds.Height is < 6 or > 22 || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w=>w.Footprint!=null) || line.Text.Any(char.IsControl)) continue;
            var box=Rectangle.Inflate(Rectangle.Ceiling(line.Bounds),4,4);
            // A checkbox can lie just inside our search margin. Trim only
            // the margin, never the OCR ink or the original exclusion.
            var graphic=line.ExcludedGraphicBounds;
            if (!graphic.IsEmpty)
            {
                if (graphic.Right>=line.Bounds.Left) continue;
                box=Rectangle.FromLTRB(Math.Max(box.Left,(int)Math.Ceiling(graphic.Right)),box.Top,box.Right,box.Bottom);
            }
            // A tight checklist can put the next checkbox just inside the
            // four-pixel margin. Only allow isolated word proof in that case.
            bool fullMargin=Isolated(box);
            if (!fullMargin)
            {
                box=Rectangle.Inflate(box,-1,-1);
                if (!Isolated(box)) continue;
            }
            // If the underline reaches the edge of the initial crop the
            // regular crop must reject it. Find the connected extent first.
            for (int y=box.Bottom-3; y>=box.Top+box.Height/2; y--)
            {
                int c=source.GetPixel(box.Left,y).ToArgb();
                if (c==source.GetPixel(box.Left,box.Top).ToArgb() ||
                    c!=source.GetPixel(box.Right-7,y).ToArgb()) continue;
                int l=box.Left;
                while (l>0 && box.Left-l<128 && source.GetPixel(l-1,y).ToArgb()==c) l--;
                if (l<box.Left) box=Rectangle.FromLTRB(l-3,box.Top,box.Right,box.Bottom);
                break;
            }
            if (!Isolated(box) || box.Width>1200 || Crop(source,line,box) is not { } run) continue;
            var body=run;
            bool link=false;
            // A solid underline gives both ends of the text, even when
            // recognition skipped a word. Separate it for glyph search,
            // then require it to render exactly with the candidate label.
            int rule=-1;
            for (int i=run.H-1;i>=run.H*2/3;i--)
            {
                if (run.Ink.AsSpan(i*run.W,run.W).IndexOfAnyExcept(run.Pen)>=0) continue;
                rule=run.Area.Top+i;
                break;
            }
            if (rule>=0)
            {
                int l=run.Area.Left,r=run.Area.Right;
                int ink=source.GetPixel(l,rule).ToArgb();
                while(l>0 && run.Area.Left-l<128 && source.GetPixel(l-1,rule).ToArgb()==ink) l--;
                while(r<source.Width && r-run.Area.Right<128 && source.GetPixel(r,rule).ToArgb()==ink) r++;
                box=Rectangle.FromLTRB(l-3,box.Top,r+3,box.Bottom);
                if (box.Width>1200 || !Isolated(box) || Crop(source,line,box) is not { } whole ||
                    UnderlineBody(whole,rule-whole.Area.Y) is not { } letters) continue;
                body=letters; run=whole; link=true;
            }
            if (!ProveLabelWords() && fullMargin && !ProveCaption()) Read();

            bool Isolated(Rectangle b) => frame.Contains(b) && (graphic.IsEmpty || !graphic.IntersectsWith(b)) &&
                !result.ProtectedGraphics.Any(p=>p.IntersectsWith(b)) &&
                !result.Lines.Any(other=>other!=line && other.Bounds.IntersectsWith(b));

            // Adjacent text can have different spacing or antialiasing.
            // Verify the entire isolated word and its margins in ARGB.
            // Retain every space, neighboring word and native selection box.
            bool ProveLabelWords()
            {
                if (link || shortLabel || wordChecks<=0 || !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                    !line.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries).SequenceEqual(line.Words.Select(w=>w.Text)))
                    return false;
                int end=0, prior=substitutions.Count;
                foreach (var word in line.Words)
                {
                    if (wordChecks<=0) break;
                    string text=word.Text;
                    int start=line.Text.IndexOf(text,end,StringComparison.Ordinal);
                    end=start+text.Length;
                    if (text.Length is <2 or >32 || !line.Bounds.Contains(word.Bounds)) continue;
                    var candidates=LabelWordAlternates(text,recovered,line.Words).Distinct().Take(5).ToArray();
                    if (candidates.Length is 0 or >4) continue;
                    var clip=Rectangle.Inflate(Rectangle.Ceiling(word.Bounds),3,3);
                    // The adjacent word can paint one ClearType column left
                    // of its native box. Keep two full columns of padding
                    // and compare every channel up to that shared boundary.
                    if (line.Words.Any(w=>w!=word && w.Bounds.Left==clip.Right)) clip.Width--;
                    if (!box.Contains(clip) || !Isolated(clip) ||
                        line.Words.Any(w=>w!=word && w.Bounds.IntersectsWith(clip)) ||
                        Crop(source,line,clip) is not { } ink) continue;
                    wordChecks--;
                    if (ProveWord(text,ink,clip,candidates) is { } match)
                        substitutions.Add((line,start,word,match));
                }
                return substitutions.Count!=prior;

                // A ClearType diagonal on an unchanged initial can round
                // differently on the second render. Only allow this when an
                // independent, isolated copy of the same prefix on this row
                // matches every source pixel. Never relax the disputed stem.
                int SharedInitialWidth(string text, Strip ink)
                {
                    if (text.Length!=3 || !char.IsAsciiLetterUpper(text[0]) || text[1]!='-' ||
                        text[2] is not ('1' or 'I' or 'l') || ink.W<16 || ink.H<9 ||
                        ink.Paper!=255 || ink.Pen!=0) return 0;
                    int width=Math.Min(ink.H,ink.W/2);
                    var initial=new Rectangle(ink.Area.Left,ink.Area.Top,width,ink.H);
                    foreach (var peer in line.Words)
                    {
                        if (peer.Text.Length<3 || peer.Text.Length>12 || peer.Text[0]!=text[0] ||
                            peer.Text[1]!='-' || peer.Text[2]==text[2] || !char.IsAsciiDigit(peer.Text[2]) ||
                            !line.Bounds.Contains(peer.Bounds)) continue;
                        var clip=Rectangle.Inflate(Rectangle.Ceiling(peer.Bounds),3,3);
                        if (!box.Contains(clip) || !Isolated(clip) ||
                            line.Words.Any(w=>w!=peer && w.Bounds.IntersectsWith(clip)) ||
                            Crop(source,line,clip) is not { } other || other.H!=ink.H ||
                            other.Area.Top!=initial.Top || other.W<width+4 ||
                            other.Pen!=ink.Pen || other.Paper!=ink.Paper) continue;
                        var copy=new Rectangle(other.Area.Location,initial.Size);
                        if (!copy.IntersectsWith(initial) && TextRecognition.ReadPixels(source,initial).AsSpan()
                            .SequenceEqual(TextRecognition.ReadPixels(source,copy))) return width;
                    }
                    return 0;
                }

                string? ProveWord(string text, Strip ink, Rectangle clip, string[] candidates)
                {
                    int sharedInitial=SharedInitialWidth(text,ink);
                    string? winner=null;
                    foreach (string family in new[] { "Tahoma","Segoe UI" })
                    foreach (int size in Enumerable.Range(10,11))
                    {
                        token.ThrowIfCancellationRequested();
                        if (size<ink.H*.8 || size>ink.H*1.7) continue;
                        using var face=new Font(family,size,GraphicsUnit.Pixel);
                        bool Matches(string s)
                        {
                            int prefix=sharedInitial>0 && s.Length==3 && s[0]==text[0] && s[1]=='-' &&
                                s[2] is 'I' or 'l' or '1' ? sharedInitial : 0;
                            return VerifyNativeInk(source,ink,s,face,canvas,g,clip,format:standard,sharedInitial:prefix) ||
                                VerifyNativeInk(source,ink,s,face,canvas,g,clip,format:fmt,sharedInitial:prefix);
                        }
                        if (Matches(text)) return null;
                        foreach (string option in candidates)
                        {
                            if (!Matches(option)) continue;
                            if (winner!=null && winner!=option) return null;
                            winner=option;
                        }
                    }
                    return winner;
                }
            }

            bool ProveCaption()
            {
                if (captionChecks<=0 || shortLabel ||
                    !line.Text.Contains('m') && !line.Text.Contains("rn",StringComparison.Ordinal) && !link)
                    return false;
                var proposals=CaptionAlternates(line.Text,link).Take(6).ToArray();
                if (proposals.Length==0) return false;
                var style=link ? FontStyle.Underline : FontStyle.Bold;
                foreach (int size in Enumerable.Range(10,11).OrderBy(s=>Math.Abs(s-run.H)))
                {
                    token.ThrowIfCancellationRequested();
                    if (size<run.H*.8 || size>run.H*1.6) continue;
                    using var face=new Font("Segoe UI",size,style,GraphicsUnit.Pixel);
                    if (Math.Abs(g.MeasureString(line.Text,face,2048,fmt).Width-run.W)>12) continue;
                    bool Matches(string s) => VerifyNativeInk(source,run,s,face,canvas,g,box,format:fmt) ||
                        VerifyNativeInk(source,run,s,face,canvas,g,box,format:standard);
                    foreach (var value in proposals)
                    {
                        if (Math.Abs(g.MeasureString(value,face,2048,fmt).Width-run.W)>6) continue;
                        if (--captionChecks<0) return false;
                        if (!Matches(value)) continue;
                        if (Matches(line.Text) || Words(body,value,face,g,fmt) is not { Count: >0 } words)
                            return false;
                        changes.Add((line,run,value,words));
                        return true;
                    }
                }
                return false;
            }

            void Read()
            {
                string[] families = body.H<=10 || shortLabel || !graphic.IsEmpty
                    ? ["Segoe UI","Tahoma","Segoe UI Semibold"]
                    : ["Segoe UI","Segoe UI Semibold"];
                foreach (int px in Enumerable.Range(10,9).OrderBy(n=>Math.Abs(n-body.H*1.08)))
                foreach (string family in families)
                {
                    token.ThrowIfCancellationRequested();
                    if (++trials>640 || budget.Exhausted) return;
                    using var normal=new Font(family,px,GraphicsUnit.Pixel);
                    // Control spacing need not equal the font's natural
                    // space advance. Check the isolated word independently
                    // of the total line width and keep the provider's boxes.
                    if (!link && !shortLabel && body.H<=10 && char.IsAsciiLetterLower(line.Text[0]) &&
                        ProveFirstWord(source,run,box,normal,canvas,g,standard,fmt))
                    {
                        var first=line.Words[0];
                        char upper=char.ToUpperInvariant(line.Text[0]);
                        substitutions.Add((line,0,first,upper+first.Text[1..]));
                        return;
                    }
                    float advance=g.MeasureString(line.Text,normal,2048,fmt).Width;
                    if (advance>body.W+body.H*2 || advance<body.W-(link?130:body.H*2)) continue;
                    // A short control can lack enough independent strokes
                    // for a unique atlas path. Try the case and round-glyph
                    // alternatives as whole captions first. Keep the original
                    // if it too renders identically. Never infer a number.
                    if (!link && family!="Segoe UI Semibold" && (shortLabel ||
                        body.H<=10 && char.IsAsciiLetterLower(line.Text[0])))
                    {
                        string? option=shortLabel && line.Text.Count(c=>c=='0')==1 &&
                            line.Text.All(c=>c=='0' || char.IsAsciiLetterUpper(c))
                            ? line.Text.Replace('0','O')
                            : char.IsAsciiLetterLower(line.Text[0])
                                ? char.ToUpperInvariant(line.Text[0])+line.Text[1..] : null;
                        bool Paint(string s) => VerifyNativeInk(source,run,s,normal,canvas,g,box,format:standard) ||
                            VerifyNativeInk(source,run,s,normal,canvas,g,box,format:fmt);
                        if (option!=null && Math.Abs(advance-body.W)<6 && Paint(option) && !Paint(line.Text) &&
                            Words(body,option,normal,g,fmt) is { Count: >0 } confirmed)
                        {
                            changes.Add((line,run,option,confirmed));
                            return;
                        }
                        if (shortLabel && option!=null && line.Text[0]=='0' && line.Words[0].Text==line.Text &&
                            Math.Abs(advance-body.W)<6 && ProveInitial(source,run,box,normal,canvas,g,standard,fmt))
                        {
                            // The only change is a single-character substitution
                            // in the existing word. Avoid moving either boundary.
                            substitutions.Add((line,0,line.Words[0],option));
                            return;
                        }
                    }
                    var key=(family,px,body.Paper,body.Pen);
                    if (!faces.TryGetValue(key,out var atlas))
                    {
                        if (faces.Count>=64) continue;
                        using var brush=new SolidBrush(Gray(body.Pen));
                        atlas=MakeAtlas(normal,g.TextRenderingHint,body.Paper,brush,fmt,buffer:buffer);
                        faces.Add(key,atlas);
                    }
                    float accepted=px;
                    var match=Decode(body,atlas,Prove,budget,token);
                    if (match==null) continue;
                    using var fitted=new Font(family,accepted,GraphicsUnit.Pixel);
                    if (match!=line.Text && Words(body,match,fitted,g,fmt) is { Count: > 0 } words)
                        changes.Add((line,run,match,words));
                    return;

                    bool Prove(string value)
                    {
                        if (value.Length<2 || value.Length>124 ||
                            atlas.IdenticalStems && !KeepsIdenticalLetters(value,line.Text)) return false;
                        // Fractional advances can survive DPI scaling even
                        // when the actual glyph height was grid-fitted.
                        var style=link?FontStyle.Underline:FontStyle.Regular;
                        if (Verify(px)) return true;
                        float measured=g.MeasureString(value,normal,2048,fmt).Width;
                        float fit=px*run.W/measured;
                        if (Math.Abs(fit-px)>.6) return false;
                        float quarter=MathF.Round(fit*4)/4;
                        // A whole point can span a fractional number
                        // of pixels at the Windows logical DPI.
                        float points=MathF.Round(fit*.75f)*4/3;
                        return quarter!=px && Verify(quarter) ||
                            points!=px && points!=quarter && Verify(points);

                        bool Verify(float size)
                        {
                            using var font=new Font(family,size,style,GraphicsUnit.Pixel);
                            if (!VerifyNativeInk(source,run,value,font,canvas,g,box,format:fmt) &&
                                !VerifyNativeInk(source,run,value,font,canvas,g,box,format:standard)) return false;
                            accepted=size;
                            return true;
                        }
                    }
                }
            }
        }
        token.ThrowIfCancellationRequested();
        if (changes.Count==0 && substitutions.Count==0) return;
        // Offsets refer to the original string. Commit backwards so a
        // length change cannot shift any remaining replacement.
        foreach (var (line,start,word,value) in substitutions.AsEnumerable().Reverse())
        {
            line.Text=line.Text[..start]+value+line.Text[(start+word.Text.Length)..];
            word.Text=value;
        }
        foreach(var change in changes)
        {
            change.Line.Text=change.Text;
            change.Line.Bounds=change.Ink.Area;
            change.Line.Words.Clear();
            change.Line.Words.AddRange(change.Words);
        }
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
    }
}
