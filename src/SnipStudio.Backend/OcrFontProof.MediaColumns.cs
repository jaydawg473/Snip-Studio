#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Media lists can put the size before the modification date and a
    // partially empty duration column after it. A short native time only
    // locates the column. Establish the font from the actual file names.
    private static void RecoverMediaColumns(TextRecognitionResult result,Bitmap source,
        TextLineRegion[] sizes,TextLineRegion[] files,CancellationToken token)
    {
        int right=(int)Math.Ceiling(sizes.Max(l=>l.Bounds.Right));
        int left=(int)sizes.Min(l=>l.Bounds.Left);
        if(left<6 || right-left>256 || sizes.Any(l=>right-l.Bounds.Right>4)) return;
        var dates=result.Lines.Where(l=>l.Bounds.Left>right+6 &&
            Regex.IsMatch(l.Text,@"\A\d{1,4}[/.-]\d{1,2}[/.-]\d{1,4}\s+\d{1,2}:\d{2}")).ToArray();
        if(dates.Length is <3 or >60 || dates.Max(l=>l.Bounds.Left)-dates.Min(l=>l.Bounds.Left)>4) return;
        float Mid(TextLineRegion l)=>l.Bounds.Top+l.Bounds.Height/2;
        bool OnRow(TextLineRegion date,TextLineRegion line)=>Math.Abs(Mid(date)-Mid(line))<date.Bounds.Height*.55;
        float after=dates.Max(l=>l.Bounds.Right);
        var times=result.Lines.Where(l=>l.Bounds.Left>after+6 &&
            Regex.IsMatch(l.Text,@"\A\d{1,3}:\d{2}(?::\d{2})?\z") &&
            dates.Any(d=>OnRow(d,l))).ToArray();
        if(times.Length==0 || times.Max(l=>l.Bounds.Left)-times.Min(l=>l.Bounds.Left)>4) return;
        int start=(int)times.Min(l=>l.Bounds.Left)-5;
        float end=times.Max(l=>l.Bounds.Right);
        int stop=Math.Min(start+200,(int)result.Lines.Where(l=>l.Bounds.Left>end+4 &&
            dates.Any(d=>OnRow(d,l))).Select(l=>l.Bounds.Left-4).DefaultIfEmpty(source.Width).Min());
        if(stop<=end || start<0) return;
        var frame=new Rectangle(Point.Empty,source.Size);
        bool Clear(Rectangle box)=>frame.Contains(box) && !result.ProtectedGraphics.Any(p=>p.IntersectsWith(box));
        var names=new List<Strip>();
        foreach(var date in dates)
        {
            var label=files.Where(l=>l.Bounds.Right<left-6 && OnRow(date,l)).MinBy(l=>l.Bounds.Left);
            if(label==null || !label.RecognitionClipBounds.IsEmpty || label.Words.Any(w=>w.Footprint!=null)) continue;
            var crop=Rectangle.Ceiling(RectangleF.Inflate(label.Bounds,5,5));
            if(crop.Width is <12 or >880 || !Clear(crop) || label.ExcludedGraphicBounds.IntersectsWith(crop) ||
                result.Lines.Any(l=>l!=label && l.Bounds.IntersectsWith(crop))) continue;
            // Keep staged lines independent of the provider until the
            // duration and filename columns both pass verification.
            if(Crop(source,label,crop) is { } name) names.Add(name);
        }
        if(names.Count<3 || names.Max(s=>s.Area.Left)-names.Min(s=>s.Area.Left)>4) return;
        using var fmt=(StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        if(Identify(names,fmt,token) is not { } face) return;
        using var font=new Font(face.Family,face.Size,GraphicsUnit.Pixel);
        var cache=new Dictionary<(byte,byte),Atlas>();
        var budget=new WorkBudget();
        var clocks=new List<TextLineRegion>();
        var missing=new List<Strip>();
        foreach(var date in dates)
        {
            token.ThrowIfCancellationRequested();
            int y=(int)Math.Round(Mid(date)), half=(int)(face.Size*.75);
            var box=Rectangle.FromLTRB(start,y-half,stop,y+half);
            if(!Clear(box) || result.Lines.Any(l=>l.Bounds.IntersectsWith(box) &&
                (!times.Contains(l) || !l.RecognitionClipBounds.IsEmpty || !l.ExcludedGraphicBounds.IsEmpty ||
                 l.Words.Any(w=>w.Footprint!=null)))) return;
            var size=Rectangle.FromLTRB(left-4,y-half,right+4,y+half);
            if(Clear(size) && !result.Lines.Any(l=>l.Bounds.IntersectsWith(size)) &&
                Crop(source,new TextLineRegion {Text=""},size) is { } gap &&
                Math.Abs(gap.Area.Right-right)<=3) missing.Add(gap);
            var line=new TextLineRegion {Text=""};
            if(Crop(source,line,box) is not { } run) continue;
            if(!cache.TryGetValue((run.Paper,run.Pen),out var atlas))
            {
                if(cache.Count>=8) return;
                using var brush=new SolidBrush(Gray(run.Pen));
                atlas=MakeAtlas(font,face.Hint,run.Paper,brush,fmt);
                cache.Add((run.Paper,run.Pen),atlas);
            }
            string? value=Decode(run,atlas,v=>MatchesDuration(run,atlas,v),budget,token);
            if(value==null || budget.Exhausted) return;
            line.Text=value;
            line.Bounds=run.Area;
            line.Words.Add(new TextWordRegion {Text=value,Bounds=run.Area});
            clocks.Add(line);
        }
        if(clocks.Count<3 || clocks.Max(c=>c.Bounds.Right)-clocks.Min(c=>c.Bounds.Right)>3 ||
            times.Any(t=>!clocks.Any(c=>c.Bounds.IntersectsWith(t.Bounds)))) return;
        using var canvas=new Bitmap(928,Cell);
        using var g=Graphics.FromImage(canvas);
        var staged=names.Select(s=>s with { Row=new TextLineRegion { Text=s.Row.Text } }).ToArray();
        if(!ReadProportionalCells(staged,staged.Take(5).ToArray(),canvas,g,fmt,budget,token)) return;
        var sizesRead=new List<TextLineRegion>();
        var alphabets=new Dictionary<(byte,byte,FontStyle),Atlas>();
        foreach(var gap in missing)
        {
            if(ReadStrip(gap,face,fmt,alphabets,budget,token) is not { } read || !SizeCell.IsMatch(read.Value)) continue;
            gap.Row.Text=read.Value;
            gap.Row.Bounds=gap.Area;
            gap.Row.Words.AddRange(read.Words);
            sizesRead.Add(gap.Row);
        }
        // The provider may treat a size unit as the next column's icon.
        // Require exact agreement with the unit's own word bounds and
        // reproduce the complete amount and unit in all three channels.
        var units=new HashSet<RectangleF>();
        g.TextRenderingHint=face.Hint;
        foreach(var size in sizes)
        {
            token.ThrowIfCancellationRequested();
            if(size.Words.Count!=2 || size.Words.Any(w=>w.Footprint!=null) ||
                size.Text!=size.Words[0].Text+" "+size.Words[1].Text) continue;
            var unit=size.Words[1].Bounds;
            if(!result.ProtectedGraphics.Contains(unit) ||
                !dates.Any(d=>d.ExcludedGraphicBounds==unit && OnRow(d,size))) continue;
            var crop=Rectangle.Ceiling(RectangleF.Inflate(size.Bounds,4,4));
            if(!frame.Contains(crop) || Crop(source,size,crop) is not { } strip ||
                strip.Area.Left<2 || !((RectangleF)strip.Area).Contains(unit) ||
                strip.Area.Right!=unit.Right) continue;
            if(VerifyCellColors(source,strip,size.Text,font,canvas,g,fmt)) units.Add(unit);
        }
        token.ThrowIfCancellationRequested();
        result.ProtectedGraphics.RemoveAll(units.Contains);
        foreach(var date in dates)
            if(units.Contains(date.ExcludedGraphicBounds)) date.ExcludedGraphicBounds=RectangleF.Empty;
        for(int i=0;i<names.Count;i++)
        {
            var original=names[i].Row;
            if(original.Text==staged[i].Row.Text) continue;
            original.Text=staged[i].Row.Text;
            original.Bounds=staged[i].Area;
            original.Words.Clear();
            original.Words.AddRange(staged[i].Row.Words);
        }
        result.Lines.RemoveAll(l=>times.Contains(l));
        result.Lines.AddRange(clocks);
        result.Lines.AddRange(sizesRead);
        OrderFileDetails(result,files,face.Size);
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
    }

    // Some list controls round each digit's advance up individually.
    // Replay that spacing and compare the entire raster including gaps.
    private static bool MatchesDuration(Strip run,Atlas atlas,string value)
    {
        if(!Regex.IsMatch(value,@"\A[0-9]{1,3}:[0-5][0-9]:[0-5][0-9]\z")) return false;
        var glyphs=value.Select(c=>atlas.Glyphs.First(g=>g.Letter==c)).ToArray();
        int top=glyphs.Min(g=>g.Box.Top), x=-glyphs[0].Box.Left;
        var ink=new byte[run.Ink.Length];
        Array.Fill(ink,run.Paper);
        foreach(var glyph in glyphs)
        {
            var b=glyph.Box;
            if(x+b.Left<0 || x+b.Right>run.W || b.Bottom-top>run.H) return false;
            for(int y=0;y<b.Height;y++)
                Array.Copy(glyph.Mask,y*b.Width,ink,(y+b.Top-top)*run.W+x+b.Left,b.Width);
            x+=(int)Math.Ceiling(glyph.Advance);
        }
        return run.Ink.AsSpan().SequenceEqual(ink);
    }
}
