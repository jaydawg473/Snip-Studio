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
    // Some transparent Windows labels render with a very narrow range of
    // foreground levels. The provider can miss entire columns, so find
    // text bands independently from recognized words. Ignore solid fills.
    private static IEnumerable<Strip> FlatStrips(Bitmap image, CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        byte[] data = TextRecognition.ReadPixels(image);
        byte At(int x, int y) => data[4*(y*w+x)+1];
        var active = new bool[h];
        for (int y=0; y<h; y++)
        {
            token.ThrowIfCancellationRequested();
            int changes = 0, before = Math.Max(0,y-7), after = Math.Min(h-1,y+7);
            for (int x=1; x<w; x++)
                if (Math.Abs(At(x,y)-At(x-1,y)) >= 75 &&
                    (At(x,before)!=At(x,y) || At(x-1,before)!=At(x-1,y)) &&
                    (At(x,after)!=At(x,y) || At(x-1,after)!=At(x-1,y)) && ++changes >= 4)
                {
                    active[y] = true;
                    break;
                }
        }
        for (int y=0; y<h; y++)
        {
            if (!active[y]) continue;
            int first = y;
            while (y+1<h && (active[y+1] || y+2<h && active[y+2])) y++;
            if (first == 0 || y == h-1 || y-first is < 4 or > 28) continue;
            // A lone ascender or descender may have only two transitions.
            int top = Math.Max(0,first-4), bottom = Math.Min(h-1,y+5);
            int left = -1, end = -1;
            for (int x=0; x<=w; x++)
            {
                bool ink = false;
                if (x<w)
                {
                    int a=At(x,top), b=At(x,bottom);
                    for (int j=first; j<=y; j++)
                        if (At(x,j)!=a && At(x,j)!=b)
                        {
                            ink = true;
                            break;
                        }
                }
                if (ink)
                {
                    if (left<0) left=x;
                    end=x;
                }
                else if (left>=0 && (x==w || x-end>=8))
                {
                    int start=left;
                    left=-1;
                    if (start==0 || end>=w-1 || end-start is < 2 or > 1060) continue;
                    var box = Rectangle.FromLTRB(start-1,top,end+2,bottom+1);
                    var line = new TextLineRegion { Text="" };
                    var strip = Crop(image,line,box);
                    if (strip == null)
                        strip = Crop(image,line,Rectangle.FromLTRB(start-1,first-1,end+2,y+2));
                    if (strip != null) yield return strip;
                }
            }
        }
    }

    private static bool TryReadFlatText(TextRecognitionResult result, Bitmap image, CancellationToken token)
    {
        if (image.Width is < 150 or > 2000 || image.Height is < 60 or > 1400 ||
            result.DetectedGrid != null || result.ProtectedGraphics.Count != 0 ||
            result.Lines.Any(l => l.Words.Any(w => w.Footprint != null))) return false;
        var strips=FlatStrips(image,token).Take(201).ToArray();
        if (strips.Length is < 4 or > 200) return false;
        if (strips.Count(s => Flat(s) && s.W>24) < 3) return false;
        var read=ReadFlatStrips(result,strips,token);
        if (read.Count<4 || read.Count*4<strips.Length*3 ||
            strips.Any(s=>s.W>16 && !read.ContainsKey(s.Area)) ||
            !CoversOriginal(result,read.Values)) return false;
        var ordered = strips.Where(s=>read.ContainsKey(s.Area)).Select(s=>read[s.Area]).ToArray();
        token.ThrowIfCancellationRequested();
        result.Lines.Clear();
        result.Lines.AddRange(ordered);
        result.Text=string.Join(Environment.NewLine,ordered.Select(l=>l.Text));
        return true;
    }

    private static bool Flat(Strip s) => s.Paper > 150 && s.Pen < 130 &&
        s.Ink.All(v => v==s.Paper || v<=s.Pen+100 && v<s.Paper-68);

    private static Dictionary<Rectangle,TextLineRegion> ReadFlatStrips(TextRecognitionResult result,
        Strip[] strips, CancellationToken token)
    {
        using var canvas = new Bitmap(1120,Cell);
        using var g = Graphics.FromImage(canvas);
        using var sample = new Bitmap(96,Cell);
        using var probe = Graphics.FromImage(sample);
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        var budget = new WorkBudget { Nodes = 44000, Renders=600 };
        var atlases = new Dictionary<(string,int,FontStyle,byte,byte),Atlas>();
        var known = new List<(string family, int size, FontStyle style)>();
        var widths = new Dictionary<(string,int,FontStyle,char,char),int>();
        var read = new Dictionary<Rectangle,TextLineRegion>();
        int misses=0, discoveries=0;
        var pending = new List<Strip>();
        foreach (var observed in strips.OrderByDescending(s => Flat(s)).ThenByDescending(s => s.W).Concat(pending))
        {
            token.ThrowIfCancellationRequested();
            if (budget.Exhausted) return new();
            bool retry = pending.Contains(observed);
            var existing = result.Lines.Where(l => l.Bounds.IntersectsWith(observed.Area)).ToArray();
            string hint = string.Join(" ",existing.OrderBy(l=>l.Bounds.Left).Select(l=>l.Text));
            byte foreground = Flat(observed) ? observed.Ink.Where(v=>v!=observed.Paper).Max() : observed.Pen;
            foreach (var tone in new[] { foreground, (byte)Math.Max(0,foreground-1) })
            {
                var strip = observed with { Pen = tone };
                IEnumerable<(string family,int size,FontStyle style)> Candidates()
                {
                    foreach(var face in known) yield return face;
                    if (retry || strip.W < 15 || misses>12 || known.Count>=7) yield break;
                    foreach(int size in Enumerable.Range(10,13).OrderBy(n => Math.Abs(n-strip.H*1.2)))
                    foreach(string family in new[]{"Segoe UI","Arial","Tahoma"})
                    foreach(var style in new[]{FontStyle.Regular,FontStyle.Bold})
                    {
                        if (strip.H < size*.58 || strip.H>size*1.24 ||
                            known.Contains((family,size,style))) continue;
                        yield return (family,size,style);
                    }
                }
                foreach (var face in Candidates())
                {
                    token.ThrowIfCancellationRequested();
                    if (budget.Exhausted) return new();
                    using var font = new Font(face.family,face.size,face.style,GraphicsUnit.Pixel);
                    if (!known.Contains(face) && !HasAnchor(strip,hint,font,
                        new DesktopFace(face.family,face.size,face.style,true,true),sample,probe,fmt))
                    {
                        // Even when the original OCR missed every character,
                        // allow bounded discovery for a new size or tone.
                        if (discoveries>=42 || !Flat(strip) || Math.Abs(face.size-strip.H*1.12)>2 ||
                            known.Any(k => k.family == face.family && k.size==face.size && k.style==face.style) ||
                            known.Count>0 && (known.All(k=>k.family!=face.family) ||
                            read.Keys.Any(box => box.Top==strip.Area.Top))) continue;
                        discoveries++;
                    }
                    bool Matches(string text) => CellMatches(strip,text,font,canvas,g,true);
                    string? value = hint.Length>0 && Matches(hint) ? hint : null;
                    if (value == null)
                    {
                        var key = (face.family,face.size,face.style,strip.Paper,strip.Pen);
                        if (!atlases.TryGetValue(key,out var atlas))
                        {
                            if (atlases.Count>=120) break;
                            using var pen = new SolidBrush(Gray(strip.Pen));
                            atlas = MakeAtlas(font,TextRenderingHint.SystemDefault,strip.Paper,pen,fmt,true,true);
                            atlases.Add(key,atlas);
                        }
                        int Pair(char a,char b)
                        {
                            var pair = (face.family,face.size,face.style,a,b);
                            if (!widths.TryGetValue(pair,out var adjustment))
                            {
                                adjustment = CellWidth(g,string.Concat(a,b),font)-CellWidth(g,a.ToString(),font)
                                    -CellWidth(g,b.ToString(),font);
                                widths.Add(pair,adjustment);
                            }
                            return adjustment;
                        }
                        // Some fonts give I and l the same outline. Use the case
                        // convention of a repeated column of uppercase phrases
                        // only for an interior letter in another such phrase.
                        // Never apply this to paths, codes or mixed-case names.
                        bool capitals = retry && atlas.IdenticalStems && read.Values.Count(l =>
                            Math.Abs(l.Bounds.Left-strip.Area.Left)<=2 && UpperPhrase(l.Text)) >= 2;
                        value = Decode(strip,atlas,t => Matches(t) &&
                            (!atlas.IdenticalStems || KeepsIdenticalLetters(t,hint) &&
                             !(capitals && LowercaseStem(t))),budget,token,Pair);
                    }
                    if (value == null || Words(strip,value,font,g,fmt,true) is not {Count:>0} words) continue;
                    if (!known.Contains(face) && value.Length>=3) known.Add(face);
                    var line = new TextLineRegion { Text=value, Bounds=strip.Area };
                    line.Words.AddRange(words);
                    read.Add(strip.Area,line);
                    break;
                }
                if (read.ContainsKey(strip.Area) || !Flat(strip)) break;
            }
            if (!read.ContainsKey(observed.Area) && !retry)
            {
                misses++;
                if (observed.W>16 && pending.Count<12) pending.Add(observed);
            }
        }
        return read;
    }

    private static bool CoversOriginal(TextRecognitionResult result, IEnumerable<TextLineRegion> replacements,
        Func<RectangleF,bool>? divider = null, HashSet<RectangleF>? numericCells = null)
    {
        var runs = replacements.ToArray();
        if (runs.Any(r => result.ProtectedGraphics.Any(p=>r.Bounds.IntersectsWith(p) &&
            numericCells?.Contains(p)!=true))) return false;
        bool Covered(RectangleF word)
        {
            float cy=word.Top+word.Height/2;
            bool Contains(RectangleF box) => cy>=box.Top-2 && cy<=box.Bottom+2 &&
                word.Left>=box.Left-3 && word.Right<=box.Right+3;
            return runs.Any(r => Contains(r.Bounds) ||
                !r.ExcludedGraphicBounds.IsEmpty && Contains(r.ExcludedGraphicBounds));
        }
        foreach (var line in result.Lines)
        {
            if (!line.ExcludedGraphicBounds.IsEmpty &&
                numericCells?.Contains(line.ExcludedGraphicBounds)!=true)
            {
                var replacement = runs.FirstOrDefault(r=>r.Bounds.IntersectsWith(line.Bounds));
                if (replacement==null || replacement.Bounds.IntersectsWith(line.ExcludedGraphicBounds) ||
                    !result.ProtectedGraphics.Contains(line.ExcludedGraphicBounds)) return false;
                replacement.ExcludedGraphicBounds=line.ExcludedGraphicBounds;
            }
            if (line.Words.Count==0 ? !Covered(line.Bounds) :
                line.Words.Any(w=>!Covered(w.Bounds) && (w.Text.Length!=1 || divider?.Invoke(w.Bounds)!=true)))
                return false;
            // A verified run may cross a spurious native column split.
            // Restrict editing to its exact ink instead of retaining a
            // partial clip or allowing expansion into the next column.
            if (!line.RecognitionClipBounds.IsEmpty)
                foreach (var run in runs.Where(r=>r.Bounds.IntersectsWith(line.Bounds)))
                    run.RecognitionClipBounds=Rectangle.Ceiling(run.Bounds);
        }
        return true;
    }

    private static bool UpperPhrase(string value) =>
        value.Count(char.IsAsciiLetterUpper)>=7 && !value.Any(char.IsAsciiLetterLower) &&
        value.Split(' ').Count(word=>word.Count(char.IsAsciiLetterUpper)>=2)>=2 &&
        value.IndexOfAny(['\\',':','_','@'])<0;

    private static bool LowercaseStem(string value)
    {
        int i=value.IndexOf('l');
        return i>0 && i+1<value.Length && i==value.LastIndexOf('l') &&
            char.IsAsciiLetterUpper(value[i-1]) && char.IsAsciiLetterUpper(value[i+1]) &&
            UpperPhrase(value.Replace('l','I'));
    }
}
