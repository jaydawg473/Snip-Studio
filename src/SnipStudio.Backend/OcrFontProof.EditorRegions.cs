#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Look for the two nested edges of a native edit control. Only the
    // plain inner paper may be used to locate the scrollbar boundary.
    private static bool FindEditorPane(Bitmap image,out int left,out int top,out int right,out int bottom)
    {
        int w=image.Width,h=image.Height;
        left=0; top=bottom=h/2; right=w;
        int At(int x,int y)=>image.GetPixel(x,y).ToArgb();
        int side=At(0,top);
        if (side==At(0,0) || side==At(0,h-1)) return false;
        while (top>0 && At(0,top-1)==side) top--;
        while (bottom<h && At(0,bottom)==side) bottom++;
        if (top<14 || top>h/3 || h-bottom<14 || h-bottom>h/3 || bottom-top<90) return false;
        top+=2;
        bottom--;
        int paper=At(w/2,top);
        while (left<8 && At(left,top)!=paper) left++;
        if (left is <1 or >=8) return false;
        right=left;
        while (right<w && At(right,top)==paper) right++;
        if (w-right is <8 or >40) return false;
        int upper=At(left,top-1),lower=At(left,bottom);
        if (upper==paper || lower==paper) return false;
        for (int x=left;x<right;x++)
            if (At(x,top-1)!=upper || At(x,bottom)!=lower) return false;
        for (int y=top;y<bottom;y++)
            if (At(left-1,y)!=upper || At(right,y)!=At(right,top)) return false;
        return true;
    }

    // Keep separate menu commands distinct even when OCR merged them,
    // and join fragments on one status label only after rendering the
    // entire proposed caption with a shared Windows UI font.
    private static bool ReadEditorBars(TextRecognitionResult result,Bitmap image,int top,int bottom,
        CancellationToken token,out TextLineRegion[] headers,out TextLineRegion[] footers)
    {
        headers=[]; footers=[];
        using var canvas=new Bitmap(image.Width+64,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=CreateProofFormat();
        TextLineRegion[]? ReadBar(IEnumerable<TextLineRegion> native)
        {
            var labels=native.ToArray();
            if (labels.Length is <1 or >18 || labels.Any(l=>l.Words.Count==0)) return null;
            var words=labels.SelectMany(l=>l.Words).OrderBy(w=>w.Bounds.Left).ToArray();
            if (words.Length>40 || words.Any(w=>w.Text.Length is <1 or >80 ||
                Math.Abs(w.Bounds.Top-words[0].Bounds.Top)>5)) return null;
            var runs=new List<Strip>();
            for (int i=0,j;i<words.Length;i=j)
            {
                j=i+1;
                while (j<words.Length && words[j].Bounds.Left-words[j-1].Bounds.Right<words[j].Bounds.Height)
                    j++;
                var group=words[i..j];
                var line=new TextLineRegion { Text=string.Join(" ",group.Select(w=>w.Text)) };
                var box=Rectangle.Inflate(Rectangle.Ceiling(group.Select(w=>w.Bounds).Aggregate(RectangleF.Union)),2,2);
                if (!new Rectangle(Point.Empty,image.Size).Contains(box) ||
                    Crop(image,line,box) is not { } strip) return null;
                runs.Add(strip);
            }
            if (runs.Count is <2 or >18) return null;
            using var face=FindCellFont(runs[0],canvas,g,token);
            if (face==null) return null;
            foreach (var s in runs)
            {
                token.ThrowIfCancellationRequested();
                string value=s.Row.Text;
                if (!CellMatches(s,value,face,canvas,g))
                {
                    string? found=null;
                    for (int i=0;i<value.Length;i++)
                    {
                        if (value[i] is not ('I' or 'l' or '1')) continue;
                        foreach (char c in "Il1")
                        {
                            if (c==value[i]) continue;
                            string candidate=value[..i]+c+value[(i+1)..];
                            if (!CellMatches(s,candidate,face,canvas,g)) continue;
                            if (found!=null) return null;
                            found=candidate;
                        }
                    }
                    if (found==null) return null;
                    value=found;
                }
                if (Words(s,value,face,g,fmt,true) is not { Count:>0 } verified) return null;
                s.Row.Text=value; s.Row.Bounds=s.Area;
                s.Row.Words.AddRange(verified);
            }
            return runs.Select(r=>r.Row).ToArray();
        }
        if (ReadBar(result.Lines.Where(l=>l.Bounds.Bottom<=top)) is not { } menu ||
            ReadBar(result.Lines.Where(l=>l.Bounds.Top>=bottom)) is not { } status) return false;
        headers=menu; footers=status;
        return true;
    }
}
