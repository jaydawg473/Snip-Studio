#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Work in the editor viewport, not in the title, tab and status bars.
    // A selection may change the paper for one row. A numbered margin has
    // a different paper and must be read separately from real indentation.
    private static bool TryEditorZone(TextRecognitionResult result, Bitmap image, byte[] pixels, CancellationToken token)
    {
        int w=image.Width, h=image.Height;
        if (w<220 || h<120 || result.Lines.Count<5) return false;
        if (TryInsetLog(result, image, pixels, token)) return true;
        byte At(int x,int y) => pixels[y*w+x];
        int top=0, bottom=h;
        for (int y=1;y<h;y++)
        {
            if (At(w-1,y)==At(w-1,y-1)) continue;
            if (y>=16 && y<=Math.Min(120,h/4)) top=y;
            if (y>=h-Math.Min(64,h/6) && h-y>=16) bottom=y;
        }
        // A log viewer can use the same paper for its title and output.
        // Recognize an isolated, inset horizontal rule between them.
        // It only proposes a split. Every output row still needs proof.
        if (top==0 && result.Lines.Count(l=>l.Text.Contains(':'))>=3)
        {
            for (int y=16;y<Math.Min(120,h/4);y++)
            {
                byte paper=At(0,y), shade=At(w/2,y);
                if (shade==paper || At(w-1,y)!=paper ||
                    pixels.AsSpan((y-1)*w,w).IndexOfAnyExcept(paper)>=0 ||
                    pixels.AsSpan((y+1)*w,w).IndexOfAnyExcept(paper)>=0) continue;
                var row=pixels.AsSpan(y*w,w);
                int ruleStart=row.IndexOfAnyExcept(paper), ruleEnd=row.LastIndexOfAnyExcept(paper);
                if (ruleEnd-ruleStart<w*.85 || row.Slice(ruleStart,ruleEnd-ruleStart+1).IndexOfAnyExcept(shade)>=0) continue;
                top=y+1;
                break;
            }
        }
        if (top==0 || bottom-top<80) return false;
        var headers=result.Lines.Where(l=>l.Bounds.Bottom<=top).OrderBy(l=>(int)(l.Bounds.Top/8))
            .ThenBy(l=>l.Bounds.Left).ToArray();
        var footers=result.Lines.Where(l=>l.Bounds.Top>=bottom).OrderBy(l=>l.Bounds.Left).ToArray();
        if (headers.Length is <1 or >6 || footers.Length>8 || bottom<h && footers.Length==0 ||
            result.Lines.Any(l=>l.Bounds.Top<top && l.Bounds.Bottom>top ||
                l.Bounds.Top<bottom && l.Bounds.Bottom>bottom)) return false;
        int gutter=0;
        while (gutter<w && At(gutter,top)!=At(w-1,top)) gutter++;
        if (gutter>Math.Min(96,w/5) || gutter is >0 and <12) return false;
        var marginNumbers=new List<TextLineRegion>();
        if (gutter==0 && bottom<h)
            gutter=ReadNumberedMargin(image,result,top,bottom,marginNumbers,token);
        bool scaledMargin=marginNumbers.Count>0 || gutter>0 && At(0,top)!=At(1,top);
        int start=-1, end=-1, left=w, right=0;
        bool hasGutterInk=false;
        var runs=new List<Strip>();
        var gutterRuns=new List<Strip>();
        for (int y=top;y<bottom+3;y++)
        {
            token.ThrowIfCancellationRequested();
            if (y<bottom)
            {
                byte paper=At(w-1,y);
                if (scaledMargin && (At(gutter,y)!=paper || At(w-1,y)!=At(w-1,y-1) && y>top))
                {
                    // The antialiased edge of a selection or footer may
                    // contain several background shades, but no text ink.
                    bool edge=true;
                    for (int x=gutter;x<w;x++)
                        if (Math.Abs(At(x,y)-paper)>36) { edge=false; break; }
                    if (edge) continue;
                }
                if (At(gutter,y)!=paper) return false;
                if (!scaledMargin && gutter>0 && At(0,y)!=At(0,top) &&
                    (y<bottom-2 || At(0,y)!=paper)) return false;
                for (int x=0;!scaledMargin && x<gutter;x++)
                    if (At(x,y)!=At(0,y)) hasGutterInk=true;
                for (int x=gutter;x<w;x++)
                {
                    if (At(x,y)==paper) continue;
                    if (start<0) start=y;
                    end=y;
                    left=Math.Min(left,x);
                    right=Math.Max(right,x+1);
                }
            }
            if (start<0 || y-end<3) continue;
            if (end-start is <4 or >27 || start==top || end==bottom-1 || runs.Count>=60) return false;
            var area=Rectangle.FromLTRB(left,start,right,end+1);
            if (Crop(image,new TextLineRegion(),Rectangle.Inflate(area,1,1)) is not { } strip ||
                strip.Area!=area || strip.Paper!=At(w-1,start)) return false;
            // ClearType can round the full-coverage shade one unit past
            // the foreground. Only accept this probe via exact glyph proof.
            if (scaledMargin && strip.Ink.Contains((byte)(strip.Pen+Math.Sign(strip.Paper-strip.Pen))))
                strip=Tones(strip,TextRenderingHint.ClearTypeGridFit).Last();
            runs.Add(strip);
            start=-1;
            left=w;
            right=0;
        }
        if (runs.Count<4 || runs.Select(r=>r.Paper).Distinct().Count()>2 ||
            runs.Max(r=>r.W)<120 || runs.Count(r=>r.W>64)<3 ||
            runs.Any(r=>r.Ink.Distinct().Take(10).Count()>8)) return false;

        var body=new TextRecognitionResult { Available=true, RecoveryRawText=result.RecoveryRawText };
        body.Lines.AddRange(result.Lines.Where(l=>l.Bounds.Top>=top && l.Bounds.Bottom<=bottom &&
            l.Bounds.Left>=gutter));
        body.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        if (body.Lines.Count<3 || body.Lines.Count(l=>l.Text.IndexOfAny(['{','[','=',':',';','\\','>'])>=0)<2)
            return false;
        using var canvas=new Bitmap(w+64,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=(StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var numbers=new List<TextLineRegion>();
        if (hasGutterInk)
        {
            // Check the entire margin, including glyphs the engine missed.
            // No number is inserted solely because its neighbors suggest it.
            for (int i=0;i<runs.Count;i++)
            {
                int a=i==0 ? top : (runs[i-1].Area.Bottom+runs[i].Area.Top)/2;
                int b=i==runs.Count-1 ? bottom : (runs[i].Area.Bottom+runs[i+1].Area.Top)/2;
                if (Crop(image,new TextLineRegion(),Rectangle.FromLTRB(0,a,gutter,b)) is not { } number ||
                    number.Area.Bottom<=runs[i].Area.Top || number.Area.Top>=runs[i].Area.Bottom ||
                    number.W>=gutter-4) return false;
                gutterRuns.Add(number);
            }
            int? first=null;
            for (int i=0;i<gutterRuns.Count;i++)
            {
                var label=result.Lines.FirstOrDefault(l=>l.Bounds.IntersectsWith(gutterRuns[i].Area));
                if (!int.TryParse(label?.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int n)) continue;
                if (n<i || n>999999 || first!=null && first!=n-i) return false;
                first=n-i;
            }
            if (first==null) return false;
            g.TextRenderingHint=TextRenderingHint.SystemDefault;
            bool verified=false;
            foreach (string name in new[] { "Consolas","Segoe UI","Cascadia Mono","Arial" })
            foreach (int size in Enumerable.Range(9,14).OrderBy(n=>Math.Abs(n-gutterRuns[0].H*1.4)))
            {
                token.ThrowIfCancellationRequested();
                if (verified) break;
                using var font=new Font(name,size,GraphicsUnit.Pixel);
                numbers.Clear();
                foreach (var r in gutterRuns)
                {
                    string value=(first.Value+numbers.Count).ToString(CultureInfo.InvariantCulture);
                    if (!CellMatches(r,value,font,canvas,g)) break;
                    var line=new TextLineRegion { Text=value,Bounds=r.Area };
                    line.Words.Add(new TextWordRegion { Text=value,Bounds=r.Area });
                    numbers.Add(line);
                }
                verified=numbers.Count==runs.Count;
            }
            if (!verified) return false;
        }

        // A terminal cursor can be brighter than every glyph on its line.
        // Only remove the separate solid block from a repeated prompt.
        var cursor=SeparatePromptCursor(runs,image);
        var raster=new MonoRaster(canvas.Width);
        List<TextLineRegion>? lines=null;
        if (TryCellRows(body,runs,[],canvas,g,fmt,raster,token))
            lines=body.Lines;
        else
            lines=ReadEditorCells(runs,canvas,g,fmt,token)
                ?? ScaledEditor(runs,fmt,raster,token,panelBody:body,fractionalSizes:true)
                ?? ScaledEditor(runs,fmt,raster,token,panelBody:body);
        if (lines==null || lines.Count!=runs.Count) return false;
        var ordered=lines.OrderBy(l=>l.Bounds.Top).ToArray();
        var merged=new List<TextLineRegion>();
        for (int i=0;i<ordered.Length;i++)
        {
            if (numbers.Count>0) merged.Add(numbers[i]);
            merged.Add(ordered[i]);
        }
        if (marginNumbers.Count>0)
        {
            merged.AddRange(marginNumbers);
            merged.Sort((a,b)=>(a.Bounds.Top+a.Bounds.Height/2).CompareTo(b.Bounds.Top+b.Bounds.Height/2));
            foreach (var line in ordered)
            {
                int position=merged.IndexOf(line);
                if (position+1<merged.Count && merged[position+1].Bounds.Left<gutter &&
                    merged[position+1].Bounds.Top<line.Bounds.Bottom)
                    (merged[position],merged[position+1])=(merged[position+1],line);
            }
        }
        var native=new TextRecognitionResult();
        native.Lines.AddRange(result.Lines.Where(l=>l.Bounds.Top>=top && l.Bounds.Bottom<=bottom));
        native.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        var prompt=ordered[^1];
        var ink=prompt.Bounds;
        if (!cursor.IsEmpty)
        {
            if (!prompt.Text.EndsWith('>') || !ordered.Take(ordered.Length-1)
                .Any(l=>l.Text.StartsWith(prompt.Text+" ",StringComparison.Ordinal))) return false;
            // Native OCR may combine the caret and the last word. Check
            // coverage of both, then keep the caret outside editing bounds.
            prompt.Bounds=RectangleF.Union(ink,cursor);
        }
        // A repeated leading field (for example the hour of a timestamp)
        // can be both recognized and marked as an icon. Reclaim it only
        // after reading the complete editor grid, including the mark.
        var prefixes=new HashSet<RectangleF>();
        foreach (var mark in native.ProtectedGraphics)
        {
            if (ordered.Any(line=>line.Bounds.IntersectsWith(mark)) &&
                IsVerifiedNumericPrefix(mark,ordered,native.Lines))
                prefixes.Add(mark);
        }
        if (!CoversOriginal(native,merged,numericCells:prefixes)) return false;
        var icons=new List<RectangleF>();
        if (scaledMargin)
        {
            SeparateTabControls(headers,image,result,icons);
            SeparateTabControls(footers,image,result,icons);
        }
        // A breadcrumb can be entirely absent from the first native read.
        // Do not bypass recovery until any separate strip below the tabs
        // has been checked, including the drive, separators and suffix.
        int lastTab=(int)Math.Ceiling(headers.Max(l=>l.Bounds.Bottom));
        if (top-lastTab>=18)
        {
            int edge=top-1;
            while (edge>lastTab && At(w-2,edge)!=At(w-2,top)) edge--;
            int begin=edge;
            while (begin>lastTab && At(w-2,begin-1)==At(w-2,edge)) begin--;
            if (edge-begin>=12 && Crop(image,new TextLineRegion(),
                    Rectangle.FromLTRB(2,begin+1,w-2,edge)) is { } path && path.W>=path.H*4)
            {
                var samples=new List<Strip>();
                foreach (var tab in headers)
                {
                    var box=Rectangle.Inflate(Rectangle.Ceiling(tab.Bounds),3,3);
                    if (box.Left<0 || box.Top<0 || box.Right>w || box.Bottom>begin ||
                        !tab.Text.Contains('.') || Crop(image,tab,box) is not { } sample) continue;
                    samples.Add(sample);
                }
                if (samples.Count==0 || Identify(samples,fmt,token) is not { } face) return false;
                // Supply a spelling hint for ambiguous stems, but accept only
                // a unique raster match for the entire file path.
                path.Row.Text=samples[0].Row.Text;
                if (ReadStrip(path,face,fmt,new(),new(),token) is not { } decoded ||
                    !DrivePath(decoded.Value) || !samples.Any(sample=>
                        decoded.Value.EndsWith("\\"+sample.Row.Text,StringComparison.Ordinal))) return false;
                var label=new TextLineRegion { Text=decoded.Value,Bounds=path.Area };
                if (PanelWords(path with { Row=label },canvas,g,fmt,token) is not { Count:>0 } words)
                    return false;
                label.Words.AddRange(words);
                headers=[..headers,label];
            }
        }
        prompt.Bounds=ink;
        if (!cursor.IsEmpty && !prompt.RecognitionClipBounds.IsEmpty)
            prompt.RecognitionClipBounds=Rectangle.Ceiling(ink);
        if (footers.Length>=2)
        {
            // The desktop reader can treat the gaps on a status strip as
            // columns extending up into code. Isolate each native label
            // and require a shared face and a complete rendered match.
            var strips=new List<Strip>();
            foreach (var label in footers)
            {
                var box=Rectangle.Inflate(Rectangle.Ceiling(label.Bounds),4,4);
                if (label.Text.Length is <1 or >100 || label.ExcludedGraphicBounds.IntersectsWith(box) ||
                    !label.RecognitionClipBounds.IsEmpty || box.Top<bottom || box.Left<0 ||
                    box.Bottom>h || box.Right>w || result.ProtectedGraphics.Any(p=>p.IntersectsWith(box)) ||
                    footers.Any(l=>l!=label && l.Bounds.IntersectsWith(box))) continue;
                if (Crop(image,label,box) is { } strip) strips.Add(strip);
            }
            if (strips.Count>=2 && Identify(strips,fmt,token) is { } face)
            {
                var cache=new Dictionary<(byte,byte,FontStyle),Atlas>();
                var budget=new WorkBudget();
                foreach (var strip in strips)
                {
                    if (ReadStrip(strip,face,fmt,cache,budget,token) is not { } decoded) continue;
                    var label=new TextLineRegion { Text=decoded.Value, Bounds=strip.Area,
                        ExcludedGraphicBounds=strip.Row.ExcludedGraphicBounds };
                    if (PanelWords(strip with { Row=label },canvas,g,fmt,token) is not { Count:>0 } words)
                        continue;
                    label.Words.AddRange(words);
                    footers[Array.IndexOf(footers,strip.Row)]=label;
                }
                if (scaledMargin && ReadTrailingLabel(image,footers[^1],bottom,face,fmt,canvas,g,token)
                    is { } extra) footers=[..footers,extra];
            }
        }
        token.ThrowIfCancellationRequested();
        result.ProtectedGraphics.RemoveAll(prefixes.Contains);
        result.ProtectedGraphics.AddRange(icons);
        if (!cursor.IsEmpty && !result.ProtectedGraphics.Contains(cursor))
            result.ProtectedGraphics.Add(cursor);
        result.Lines.Clear();
        result.Lines.AddRange(headers);
        result.Lines.AddRange(merged);
        result.Lines.AddRange(footers);
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        result.IsCodeLayout=false;
        return true;
    }

    private static bool IsVerifiedNumericPrefix(RectangleF mark,TextLineRegion[] decoded,
        IReadOnlyList<TextLineRegion> native)
    {
        var line=decoded.FirstOrDefault(l=>l.Words.Count>0 &&
            RectangleF.Inflate(l.Words[0].Bounds,1,1).Contains(mark));
        if (line==null || Math.Abs(mark.Left-line.Bounds.Left)>1) return false;
        string word=line.Words[0].Text;
        int digits=0;
        while (digits<word.Length && char.IsAsciiDigit(word[digits])) digits++;
        if (digits is <2 or >6 || digits+2>=word.Length || word[digits] is not (':' or '.' or '-') ||
            !char.IsAsciiDigit(word[digits+1]) || !char.IsAsciiDigit(word[digits+2])) return false;
        string prefix=word[..digits];
        int cells=line.Text.TrimStart().Length;
        if (cells<12 || Math.Abs(mark.Width-digits*line.Bounds.Width/cells)>2) return false;
        bool Supported(TextLineRegion row) =>
            Math.Abs(row.Bounds.Left-mark.Left)<=1 && row.Words.Count>0 &&
            row.Words[0].Text.StartsWith(word[..(digits+1)],StringComparison.Ordinal) &&
            native.Any(n=>Math.Abs(n.Bounds.Left-mark.Left)<=2 && n.Bounds.IntersectsWith(row.Words[0].Bounds) &&
                n.Text.StartsWith(prefix,StringComparison.Ordinal) &&
                (n.Text.Length==digits || !char.IsAsciiDigit(n.Text[digits])));
        return Supported(line) && decoded.Count(Supported)>=3;
    }

    private static int ReadNumberedMargin(Bitmap image,TextRecognitionResult result,int top,int bottom,
        List<TextLineRegion> output,CancellationToken token)
    {
        var labels=result.Lines.Where(l=>l.Bounds.Top>=top && l.Bounds.Bottom<=bottom &&
            l.Bounds.Right<=Math.Min(88,image.Width/6) && l.Text.Length is >0 and <=6 &&
            l.Text.All(char.IsAsciiDigit)).OrderBy(l=>l.Bounds.Top).ToArray();
        if (labels.Length<5) return 0;
        int first=int.Parse(labels[0].Text,CultureInfo.InvariantCulture);
        int last=int.Parse(labels[^1].Text,CultureInfo.InvariantCulture);
        if (last-first is <4 or >59 || last-first+1>labels.Length*1.5) return 0;
        float Center(TextLineRegion l)=>l.Bounds.Top+l.Bounds.Height/2;
        float pitch=(Center(labels[^1])-Center(labels[0]))/(last-first);
        if (pitch is <12 or >58 || labels.Any(l=>Math.Abs(l.Bounds.Right-labels[0].Bounds.Right)>3 ||
            Math.Abs(Center(l)-Center(labels[0])-pitch*(int.Parse(l.Text,CultureInfo.InvariantCulture)-first))>2))
            return 0;
        int left=Math.Max(5,(int)labels.Min(l=>l.Bounds.Left)-8),right=(int)labels.Max(l=>l.Bounds.Right)+7;
        var digits=new List<Strip>();
        for(int n=first;n<=last;n++)
        {
            int cy=(int)Math.Round(Center(labels[0])+pitch*(n-first));
            int d=(int)(pitch*.35);
            var box=Rectangle.FromLTRB(left,Math.Max(top,cy-d),right,Math.Min(bottom,cy+d));
            if (Crop(image,new TextLineRegion(),box) is not { } strip) return 0;
            digits.Add(strip);
        }
        using var fmt=(StringFormat)StringFormat.GenericTypographic.Clone();
        using var canvas=new Bitmap(96,Cell);
        using var g=Graphics.FromImage(canvas);
        var raster=new MonoRaster(96);
        foreach(int size in Enumerable.Range(10,14).OrderBy(n=>Math.Abs(n-digits[0].H*1.5)).Take(5))
        foreach(string family in new[]{"Consolas","Cascadia Mono"})
        {
            using var font=new Font(family,size,GraphicsUnit.Pixel);
            var cache=new Dictionary<(byte,byte),List<PhaseGlyph>>();
            var rows=new List<TextLineRegion>();
            float advance=g.MeasureString("M",font,4096,fmt).Width;
            foreach(var strip in digits)
            {
                var key=(strip.Paper,strip.Pen);
                if (!cache.TryGetValue(key,out var glyphs))
                {
                    glyphs=PhaseAlphabet(strip,font,fmt,raster,token);
                    if (glyphs==null) return 0;
                    cache.Add(key,glyphs);
                }
                if (PhaseLine(strip,glyphs,advance,token) is not { } line ||
                    line.Line.Text!=(first+rows.Count).ToString(CultureInfo.InvariantCulture)) break;
                rows.Add(line.Line);
            }
            if (rows.Count!=digits.Count) continue;
            output.AddRange(rows);
            return right;
        }
        return 0;
    }

    private static void SeparateTabControls(TextLineRegion[] labels,Bitmap image,TextRecognitionResult result,
        List<RectangleF> icons)
    {
        for(int i=0;i<labels.Length;i++)
        {
            var old=labels[i];
            if (old.Words.Count<2 || old.Words[0].Text.Length!=1) continue;
            var icon=old.Words[0].Bounds;
            float gap=old.Words[1].Bounds.Left-icon.Right;
            if (gap<icon.Height*.5 || icon.Width<icon.Height*.6) continue;
            bool marked=result.ProtectedGraphics.Any(p=>p.IntersectsWith(icon));
            bool close=old.Words[0].Text.Equals("x",StringComparison.OrdinalIgnoreCase) &&
                gap>=icon.Height*2 && Math.Abs(icon.Width-icon.Height)<3;
            if (!marked && !close)
            {
                // A checkmark has a short descending arm and a longer
                // rising arm. Keep letters with a full-height left stem.
                if (i!=0 || icon.Left>icon.Height*2 || !IsStatusTick(image,icon)) continue;
            }
            var words=old.Words.Skip(1).ToArray();
            var line=new TextLineRegion { Bounds=words.Select(w=>w.Bounds).Aggregate(RectangleF.Union),
                Text=string.Join(" ",words.Select(w=>w.Text)),ExcludedGraphicBounds=icon };
            line.Words.AddRange(words);
            labels[i]=line;
            if (!result.ProtectedGraphics.Contains(icon)) icons.Add(icon);
        }
    }

    private static bool IsStatusTick(Bitmap image,RectangleF bounds)
    {
        if (bounds.Width<8 || bounds.Width>36 || bounds.Width<bounds.Height ||
            bounds.Left<2 || bounds.Top<0 || bounds.Right>=image.Width || bounds.Bottom>=image.Height)
            return false;
        var paper=image.GetPixel((int)bounds.Left-2,(int)bounds.Top);
        bool left=false,basePoint=false,right=false;
        int strokes=0;
        for (int y=(int)bounds.Top;y<bounds.Bottom;y++)
        for (int x=(int)bounds.Left;x<bounds.Right;x++)
        {
            var c=image.GetPixel(x,y);
            if (Math.Abs(c.R-paper.R)+Math.Abs(c.G-paper.G)+Math.Abs(c.B-paper.B)<125) continue;
            float u=(x-bounds.Left)/bounds.Width,v=(y-bounds.Top)/bounds.Height;
            if (u<.23 && v<.24 || u>.78 && v>.7) return false;
            left|=u<.2 && v is >.25f and <.65f;
            basePoint|=u is >.2f and <.58f && v>.72;
            right|=u>.75 && v<.24;
            strokes++;
        }
        return left && basePoint && right && strokes>=8;
    }

    private static TextLineRegion? ReadTrailingLabel(Bitmap image,TextLineRegion last,int bottom,Face face,
        StringFormat fmt,Bitmap canvas,Graphics g,CancellationToken token)
    {
        int start=(int)last.Bounds.Right+6;
        if (start>=image.Width-8 || bottom+6>=image.Height) return null;
        var box=Rectangle.FromLTRB(start,bottom+3,image.Width-3,image.Height-2);
        if (Crop(image,new TextLineRegion(),box) is not { } run || run.W>run.H*6 ||
            Math.Abs(run.Area.Top-last.Bounds.Top)>5) return null;
        using var font=new Font(face.Family,face.Size,GraphicsUnit.Pixel);
        using var brush=new SolidBrush(Gray(run.Pen));
        var atlas=MakeAtlas(font,face.Hint,run.Paper,brush,fmt);
        if(atlas.IdenticalStems) return null;
        bool Match(string value)
        {
            g.Clear(Gray(run.Paper));
            g.TextRenderingHint=face.Hint;
            g.DrawString(value,font,brush,Pad,Pad,fmt);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            byte[] data=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,run.W+32,Cell));
            var area=Bounds(data,run.W+32,0,run.W+32,run.Paper);
            if (area.Size!=run.Area.Size) return false;
            for(int y=0;y<run.H;y++)
            for(int x=0;x<run.W;x++)
                if(data[((area.Top+y)*(run.W+32)+area.Left+x)*4+1]!=run.Ink[y*run.W+x]) return false;
            return true;
        }
        if (Decode(run,atlas,Match,new WorkBudget(),token) is not { Length:>=2 } text ||
            !text.Any(char.IsAsciiLetter) || Words(run,text,font,g,fmt) is not { Count:>0 } words)
            return null;
        var label=new TextLineRegion { Text=text,Bounds=run.Area };
        label.Words.AddRange(words);
        return label;
    }

    private static Rectangle SeparatePromptCursor(List<Strip> runs,Bitmap image)
    {
        var last=runs[^1];
        if (last.W<last.H*3) return default;
        byte At(int x,int y)=>last.Ink[y*last.W+x];
        int right=last.W-1, top=0;
        while (top<last.H && At(right,top)==last.Paper) top++;
        if (top<last.H/2 || top==last.H) return default;
        byte color=At(right,top);
        int left=right, end=top;
        while (left>0 && At(left-1,top)==color) left--;
        while (end<last.H && At(right,end)==color) end++;
        if (end-top>3 || last.W-left<last.H/3 || last.W-left>last.H || left<3) return default;
        for (int x=left-2;x<=right;x++)
        for (int y=0;y<last.H;y++)
            if (At(x,y)!=(x>=left && y>=top && y<end ? color : last.Paper)) return default;
        var box=Rectangle.Inflate(last.Area,1,1);
        box.Width=left+1;
        if (Crop(image,new TextLineRegion(),box) is not { } prompt ||
            prompt.Paper!=last.Paper || prompt.Pen==color ||
            !runs.Take(runs.Count-1).Any(r=>r.Area.Left==prompt.Area.Left &&
                r.W>prompt.W && r.Paper==prompt.Paper && r.Pen==prompt.Pen)) return default;
        runs[^1]=prompt;
        return new Rectangle(last.Area.X+left,last.Area.Y+top,last.W-left,end-top);
    }

    // A ClearType editor can use a common integral origin with fractional
    // advances. Adjacent letters (especially repeated underscores) can share
    // a column. Identify the margin from the first complete glyph, decode
    // the cell interiors, then require a pixel match for every rendered row.
    private static List<TextLineRegion>? ReadEditorCells(List<Strip> runs,Bitmap canvas,
        Graphics g,StringFormat fmt,CancellationToken token)
    {
        var first=runs.Where(r=>r.W>=60).MinBy(r=>r.Area.Left)!;
        int top=0;
        while (top<first.H && first.Ink[top*first.W]==first.Paper) top++;
        if (top==first.H) return null;
        var raster=new MonoRaster(canvas.Width);
        var center=runs.Select(r=>r.H).Order().ElementAt(runs.Count/2)*1.1;
        g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        using var foreground=new SolidBrush(Gray(first.Pen));
        foreach (int size in Enumerable.Range(12,16).OrderBy(n=>Math.Abs(n-center)).Take(5))
        foreach (string family in new[]{"Consolas","Cascadia Mono","Lucida Console"})
        {
            token.ThrowIfCancellationRequested();
            using var font=new Font(family,size,GraphicsUnit.Pixel);
            if (font.Name!=family) continue;
            if (!raster.Reserve(106*Cell)) return null;
            var atlas=MakeAtlas(font,g.TextRenderingHint,first.Paper,foreground,fmt);
            if (atlas.Space<7 || atlas.IdenticalStems) continue;
            var margins=new HashSet<int>();
            foreach (var glyph in atlas.Glyphs)
            {
                int width=glyph.Box.Width,height=glyph.Box.Height;
                if (width>first.W || height>first.H) continue;
                int offset=0;
                while (offset<height && glyph.Mask[offset*width]==first.Paper) offset++;
                int y0=top-offset;
                if (y0<0 || y0+height>first.H) continue;
                bool matches=true;
                for (int y=0;y<height && matches;y++)
                    matches=first.Ink.AsSpan((y+y0)*first.W,width)
                        .SequenceEqual(glyph.Mask.AsSpan(y*width,width));
                if (matches) margins.Add(first.Area.Left-glyph.Box.Left);
            }
            foreach (int margin in margins)
            {
                if (runs.Any(r=>r.Area.Left<margin-1 || r.Area.Left-margin>atlas.Space*80)) continue;
                var lines=new List<TextLineRegion>();
                var cells=new Atlas([],atlas.Space);
                foreach (var run in runs)
                {
                    using var brush=new SolidBrush(Gray(run.Pen));
                    var value=FractionalRow(run,cells,font,fmt,canvas,g,brush,[],raster,token,
                        margin-run.Area.Left);
                    if (raster.Exhausted) return null;
                    if (value==null || Words(run,value.TrimStart(' '),font,g,fmt) is not { Count:>0 } words)
                        break;
                    var line=new TextLineRegion { Text=value,Bounds=run.Area };
                    line.Words.AddRange(words);
                    lines.Add(line);
                }
                if (lines.Count==runs.Count && lines.Any(l=>l.Text[0]!=' ')) return lines;
            }
        }
        return null;
    }
}
