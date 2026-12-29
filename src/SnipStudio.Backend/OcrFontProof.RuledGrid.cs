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
    // Explicit one-pixel rules determine the cells, even when the header
    // has a gradient or an individual column uses a different font.
    private static bool TryReadRuledGrid(TextRecognitionResult result, Bitmap source, byte[] pixels,
        CancellationToken token, bool requireUnique)
    {
        int w=source.Width, h=source.Height;
        if(result.ProtectedGraphics.Count!=0 || result.Lines.Any(l=>!l.ExcludedGraphicBounds.IsEmpty)) return false;
        // This recovery retains native headings, so never skip the second
        // read on its account. The first grid pass may include outer margins.
        if(!requireUnique && TryReadBitmapGrid(result,source,pixels,token)) return true;
        if(result.DetectedGrid!=null) return false;
        int Rgb(int x,int y)=>BitConverter.ToInt32(pixels,4*(y*w+x));
        var ys=new List<int>();
        for(int y=0;y<h;y++)
        {
            if((y&31)==0) token.ThrowIfCancellationRequested();
            int x=1;
            int edge=Rgb(0,y);
            while(x<w-1 && Rgb(x,y)==edge) x++;
            if(x!=w-1)
            {
                if(y==0) return false;
                continue;
            }
            if(ys.Count>=36 || ys.Count>0 && y-ys[^1] is <15 or >56) return false;
            ys.Add(y);
        }
        if(ys.Count<5 || ys[^1]!=h-1 ||
            ys.Skip(2).Select((y,i)=>y-ys[i+1]).Distinct().Count()>2) return false;
        var xs=new List<int>();
        for(int x=0;x<w-1;x++)
        {
            int y=1;
            while(y<h-1 && Rgb(x,y)==Rgb(0,y)) y++;
            if(y==h-1) xs.Add(x);
        }
        xs.Add(w-1);
        if(xs.Count is <4 or >13 || (xs.Count-1)*(ys.Count-1)>160 ||
            xs.Zip(xs.Skip(1),(a,b)=>b-a).Any(n=>n is <24 or >512)) return false;
        var grid=new OcrGridRecovery.Grid(xs.ToArray(),ys.ToArray());
        var strips=new List<Strip>();
        for(int row=0;row<ys.Count-1;row++)
        for(int col=0;col<xs.Count-1;col++)
        {
            token.ThrowIfCancellationRequested();
            var box=Rectangle.FromLTRB(xs[col]+1,ys[row]+1,xs[col+1],ys[row+1]);
            var prior=result.Lines.Where(l=>l.Bounds.IntersectsWith(box)).ToList();
            var words=prior.SelectMany(l=>l.Words).Where(v=>box.Contains(
                (int)(v.Bounds.Left+v.Bounds.Width/2),(int)(v.Bounds.Top+v.Bounds.Height/2)))
                .OrderBy(v=>v.Bounds.Left);
            var hint=prior.Count==1 && ((RectangleF)box).Contains(prior[0].Bounds)
                ? prior[0].Text : string.Join(" ",words.Select(v=>v.Text));
            var line=new TextLineRegion{Text=hint,RecognitionClipBounds=box};
            int paper=Rgb(box.Left,box.Top);
            if(row==0 && Rgb(box.Left,box.Bottom-1)!=paper)
            {
                // Normalize only a binary glyph mask. A gradient with any
                // additional color cannot be reduced to a single ink.
                int? ink=null;
                var bounds=Rectangle.Empty;
                for(int y=box.Top;y<box.Bottom;y++)
                for(int x=box.Left;x<box.Right;x++)
                {
                    int c=Rgb(x,y);
                    if(c==Rgb(box.Left,y)) continue;
                    if(ink.HasValue && c!=ink) return false;
                    ink=c;
                    var dot=new Rectangle(x,y,1,1);
                    bounds=bounds.IsEmpty ? dot : Rectangle.Union(bounds,dot);
                }
                if(bounds.IsEmpty || bounds.Height>28 || !Rectangle.Inflate(box,-1,-1).Contains(bounds)) return false;
                var mask=new byte[bounds.Width*bounds.Height];
                for(int i=0;i<mask.Length;i++)
                    mask[i]=Rgb(bounds.Left+i%bounds.Width,bounds.Top+i/bounds.Width)==ink ? (byte)0 : (byte)255;
                strips.Add(new Strip(line,bounds,mask,255,0));
            }
            else if(Crop(source,line,box) is { } strip) strips.Add(strip);
            else
            {
                if(row==0 || hint.Length!=0) return false;
                for(int y=box.Top;y<box.Bottom;y++)
                for(int x=box.Left;x<box.Right;x++)
                    if(Rgb(x,y)!=paper) return false;
            }
        }
        if(strips.Count<2*(ys.Count-1)) return false;
        using var canvas=new Bitmap(576,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=(StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        var known=new List<(string Family,int Size)>();
        var budget=new WorkBudget();
        int probes=560;
        foreach(var group in strips.GroupBy(s=>s.Area.Top<ys[1] ? -1 : xs.FindIndex(x=>x>s.Area.Left)))
        {
            var seeds=group.Where(s=>s.Row.Text.Length>=2).Take(6).ToArray();
            if(seeds.Length==0 && known.Count==0) return false;
            double guess=group.Average(s=>s.H)*1.25;
            var choices=Enumerable.Range(10,14).OrderBy(n=>Math.Abs(n-guess))
                .SelectMany(n=>new[]{"Segoe UI","Tahoma","Segoe UI Semibold","Cascadia Mono","Calibri","Arial","Consolas"}
                    .Select(name=>(Family:name,Size:n)));
            bool verified=false;
            foreach(var choice in known.Concat(choices).Distinct())
            {
                token.ThrowIfCancellationRequested();
                if(--probes<0) return false;
                using var font=new Font(choice.Family,choice.Size,GraphicsUnit.Pixel);
                // An entire short-code column can have no accurate native
                // label. Retain a font proven on another whole column as
                // a candidate, still requiring every cell to reproduce.
                if(!known.Contains(choice) && !seeds.Any(s=>CellMatches(s,s.Row.Text,font,canvas,g,true))) continue;
                var maps=new Dictionary<(byte,byte),Atlas>();
                var checkedCells=new List<(Strip Strip,string Value,List<TextWordRegion> Words)>();
                foreach(var s in group)
                {
                    bool Matches(string value)=>CellMatches(s,value,font,canvas,g,true);
                    string? value=s.Row.Text;
                    if(value.Length==0 || !Matches(value))
                    {
                        if(!maps.TryGetValue((s.Paper,s.Pen),out var atlas))
                        {
                            if(maps.Count>=8) return false;
                            using var pen=new SolidBrush(Gray(s.Pen));
                            atlas=MakeAtlas(font,g.TextRenderingHint,s.Paper,pen,fmt,true,true);
                            maps.Add((s.Paper,s.Pen),atlas);
                        }
                        int Pair(char a,char b)=>CellWidth(g,string.Concat(a,b),font)-
                            CellWidth(g,a.ToString(),font)-CellWidth(g,b.ToString(),font);
                        value=Decode(s,atlas,t=>Matches(t) &&
                            (!atlas.IdenticalStems || KeepsIdenticalLetters(t,s.Row.Text)),budget,token,Pair);
                    }
                    if(budget.Exhausted) return false;
                    if(value==null || Words(s,value,font,g,fmt,true) is not {Count:>0} boxes) break;
                    checkedCells.Add((s,value,boxes));
                }
                if(checkedCells.Count!=group.Count()) continue;
                foreach(var (s,value,boxes) in checkedCells)
                {
                    s.Row.Text=value;
                    s.Row.Bounds=s.Area;
                    s.Row.Words.AddRange(boxes);
                }
                known.Add(choice);
                verified=true;
                break;
            }
            if(!verified)
            {
                if(!requireUnique && group.Key<0)
                    ReviewRuledIdentifiers(result,source,strips,grid,token);
                return false;
            }
        }
        var lines=strips.Select(s=>s.Row).ToArray();
        // Native output can cross a divider. Require that every word
        // touches independently verified ink or a proven separator.
        if(result.Lines.SelectMany(l=>l.Words).Any(v=>!lines.Any(l=>l.Bounds.IntersectsWith(v.Bounds)) &&
            !(v.Bounds.Width<=4 && xs.Any(x=>Math.Abs(v.Bounds.Left+v.Bounds.Width/2-x)<=2)))) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(lines);
        result.DetectedGrid=grid;
        result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        return true;
    }

    // In a worksheet the first column can be a list of short equipment
    // codes. Native OCR may read a digit as a letter. Peer rows only
    // establish which cells to check. The entire cell has to match in RGB.
    private static void ReviewRuledIdentifiers(TextRecognitionResult result, Bitmap source,
        List<Strip> cells, OcrGridRecovery.Grid grid, CancellationToken token)
    {
        if(cells.Count!=result.Lines.Count || cells.Count>100) return;
        var rows=new List<TextLineRegion>();
        foreach(var s in cells)
        {
            var hits=result.Lines.Where(l=>l.Bounds.IntersectsWith(s.Area)).Take(2).ToArray();
            if(hits.Length!=1 || rows.Contains(hits[0])) return;
            rows.Add(hits[0]);
        }
        var column=cells.Where(s=>s.Area.Top>=grid.Y[1] && s.Area.Right<grid.X[1] &&
            s.Row.Text.Length is >=2 and <=40 && char.IsAsciiLetterUpper(s.Row.Text[0]) &&
            s.Row.RecognitionClipBounds.Height<=36 && s.Area.Left>2 && s.W<480).ToArray();
        if(column.Count(s=>char.IsAsciiDigit(s.Row.Text[1]))<2 ||
            !column.Any(s=>char.IsAsciiLetterUpper(s.Row.Text[1]))) return;
        using var canvas=new Bitmap(544,Cell);
        using var g=Graphics.FromImage(canvas);
        g.TextRenderingHint=TextRenderingHint.AntiAlias;
        using var layout=(StringFormat)StringFormat.GenericTypographic.Clone();
        layout.FormatFlags|=StringFormatFlags.NoWrap;
        layout.LineAlignment=StringAlignment.Center;
        var data=column.ToDictionary(s=>s,s=>TextRecognition.ReadPixels(source,s.Area));
        int limit=340;
        bool Matches(Strip s,string text,Font font)
        {
            token.ThrowIfCancellationRequested();
            if(--limit<0) return false;
            var bytes=data[s];
            var bg=source.GetPixel(s.Area.Left-2,s.Area.Top);
            int p=Array.IndexOf(s.Ink,s.Pen)*4;
            if(p<0) return false;
            using var brush=new SolidBrush(Color.FromArgb(bytes[p+2],bytes[p+1],bytes[p]));
            g.Clear(bg);
            g.DrawString(text,font,brush,new RectangleF(4,0,528,s.Row.RecognitionClipBounds.Height+1),layout);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            int width=s.W+24;
            var bitmap=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
            var ink=Bounds(bitmap,width,0,width,s.Paper);
            if(ink.Size!=s.Area.Size || ink.Right==width) return false;
            for(int y=0;y<s.H;y++)
            for(int x=0;x<s.W;x++)
            for(int c=0;c<3;c++)
                if(bitmap[4*((ink.Top+y)*width+ink.Left+x)+c]!=bytes[4*(y*s.W+x)+c]) return false;
            return true;
        }
        var seeds=column.Where(s=>char.IsAsciiDigit(s.Row.Text[1])).Take(3).ToArray();
        foreach(int size in Enumerable.Range(10,15).OrderBy(n=>Math.Abs(n-seeds[0].H)))
        foreach(string family in new[]{"Segoe UI","Calibri","Arial","Tahoma"})
        {
            if(limit<=0) return;
            using var font=new Font(family,size,GraphicsUnit.Pixel);
            if(!seeds.Any(s=>Matches(s,s.Row.Text,font))) continue;
            bool changed=false;
            foreach(var s in column)
            {
                string hint=s.Row.Text;
                if(!char.IsAsciiLetterUpper(hint[1]) || Matches(s,hint,font)) continue;
                var candidates="0123456789".Select(d=>hint[..1]+d+hint[2..])
                    .Where(t=>Matches(s,t,font)).Take(2).ToArray();
                if(limit<0 || candidates.Length!=1) continue;
                var line=rows[cells.IndexOf(s)];
                if(line.Text!=hint || line.Words.Count==0 || !hint.StartsWith(line.Words[0].Text,
                    StringComparison.Ordinal) || line.Words[0].Text.Length<2) continue;
                line.Text=candidates[0];
                line.Words[0].Text=line.Text[..line.Words[0].Text.Length];
                changed=true;
            }
            if(changed)
            {
                result.Lines.Clear();
                result.Lines.AddRange(rows);
                result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
            }
            return;
        }
    }
}
