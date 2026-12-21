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
    private static bool TryEditorZone(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        int w=image.Width, h=image.Height;
        if (w<220 || h<120 || result.Lines.Count<5) return false;
        var pixels=WinUI.Backend.OcrMonospace.Green(image);
        byte At(int x,int y) => pixels[y*w+x];
        int top=0, bottom=h;
        for (int y=1;y<h;y++)
        {
            if (At(w-1,y)==At(w-1,y-1)) continue;
            if (y>=16 && y<=Math.Min(120,h/4)) top=y;
            if (y>=h-Math.Min(64,h/6) && h-y>=16) bottom=y;
        }
        if (top==0 || bottom-top<80) return false;
        var headers=result.Lines.Where(l=>l.Bounds.Bottom<=top).OrderBy(l=>l.Bounds.Top)
            .ThenBy(l=>l.Bounds.Left).ToArray();
        var footers=result.Lines.Where(l=>l.Bounds.Top>=bottom).OrderBy(l=>l.Bounds.Left).ToArray();
        if (headers.Length is <1 or >6 || footers.Length>8 || bottom<h && footers.Length==0 ||
            result.Lines.Any(l=>l.Bounds.Top<top && l.Bounds.Bottom>top ||
                l.Bounds.Top<bottom && l.Bounds.Bottom>bottom)) return false;
        int gutter=0;
        while (gutter<w && At(gutter,top)!=At(w-1,top)) gutter++;
        if (gutter>Math.Min(96,w/5) || gutter is >0 and <12) return false;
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
                if (At(gutter,y)!=paper) return false;
                if (gutter>0 && At(0,y)!=At(0,top) &&
                    (y<bottom-2 || At(0,y)!=paper)) return false;
                for (int x=0;x<gutter;x++)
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
        using var fmt=StringFormat.GenericTypographic;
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
        if (!CoversOriginal(native,merged)) return false;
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
                if (label.Text.Length is <1 or >100 || !label.ExcludedGraphicBounds.IsEmpty ||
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
                    var label=new TextLineRegion { Text=decoded.Value, Bounds=strip.Area };
                    if (PanelWords(strip with { Row=label },canvas,g,fmt,token) is not { Count:>0 } words)
                        continue;
                    label.Words.AddRange(words);
                    footers[Array.IndexOf(footers,strip.Row)]=label;
                }
            }
        }
        token.ThrowIfCancellationRequested();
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
