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
        var runs=new List<Strip>();
        var gutterRuns=new List<Strip>();
        for (int y=top;y<bottom+3;y++)
        {
            token.ThrowIfCancellationRequested();
            if (y<bottom)
            {
                byte paper=At(w-1,y);
                if (At(gutter,y)!=paper || gutter!=0 && At(0,y)!=At(0,top)) return false;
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
        if (gutter>0)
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

        var raster=new MonoRaster(canvas.Width);
        List<TextLineRegion>? lines=null;
        if (TryCellRows(body,runs,[],canvas,g,fmt,raster,token))
            lines=body.Lines;
        else
            lines=ScaledEditor(runs,fmt,raster,token,panelBody:body,fractionalSizes:true)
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
        if (!CoversOriginal(native,merged)) return false;
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(headers);
        result.Lines.AddRange(merged);
        result.Lines.AddRange(footers);
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        result.IsCodeLayout=false;
        return true;
    }
}
