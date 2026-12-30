#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Windows text controls advance in integral cells. Editors can instead
    // position each run independently with fractional advances and guides.
    internal static bool TryReadMonoRows(TextRecognitionResult result, Bitmap source, CancellationToken token,
        WinUI.Backend.OcrMonospace.GreenPlane? plane = null)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.DetectedGrid != null || result.Lines.Count is < 3 or > 160 ||
            source.Width is < 80 or > 2400 || source.Height > 1600 || Math.Abs(result.TextAngle ?? 0) > 2 ||
            result.Lines.Count(l => l.Text.IndexOfAny(['(', ';', '=', '[', '{', '\\', '>', ':']) >= 0) < 2 ||
            result.Lines.Any(l => l.Words.Any(w => w.Footprint != null))) return false;
        try
        {
            if (TryRichTerminal(result, source, token) || TryCodePanel(result, source, token) ||
                TryNativeList(result, source, token) ||
                TryNativeEditor(result, source, token)) return true;
            var pixels = plane?.Read(source) ?? WinUI.Backend.OcrMonospace.Green(source);
            if (TryConsoleWindow(result, source, pixels, token)) return true;
            if (TryGuidedPane(result, source, pixels, token)) return true;
            if (TryEditorZone(result, source, pixels, token)) return true;
            var guides = new Dictionary<Strip,List<MonoGuide>>();
            var runs = MonoStrips(source, pixels, guides, token);
            if (runs == null || runs.Count is < 3 or > 64) return false;
            using var fmt = CreateProofFormat(StringFormatFlags.MeasureTrailingSpaces);
            using var canvas = new Bitmap(source.Width + 64, Cell);
            using var g = Graphics.FromImage(canvas);
            if (guides.Values.All(v=>v.Count==0) &&
                TryPanelBody(result,source,runs,canvas,g,fmt,token)) return true;
            // A rejected mixed-panel probe must leave the ordinary editor
            // and integral-cell probes their full original raster budget.
            var raster = new MonoRaster(canvas.Width);
            var labels = MonoWindowLabels(result,source,runs,canvas,g,fmt,token);
            if (runs.Count < 3) return false;
            // A crop of the editor body has no separate tab or title.
            // Syntax only selects the probe. All glyphs must still match
            // and their origins must lie on the same column grid.
            bool plainPanel = runs.All(r=>r.Paper==runs[0].Paper) &&
                (result.Lines.Any(l=>l.Text.Contains('\\')) ||
                 result.Lines.Count(l=>l.Text.IndexOfAny(['(', '{', '[', '=', ';'])>=0)>=2);
            if ((labels.Count>0 || plainPanel) && guides.Values.All(v=>v.Count==0) &&
                ScaledEditor(runs,fmt,raster,token,consoleNative:plainPanel && labels.Count==0 ?
                    result : null,consoleSource:source) is { } body &&
                CoversOriginal(result,body.Concat(labels)))
            {
                token.ThrowIfCancellationRequested();
                result.Lines.Clear();
                result.Lines.AddRange(body.Concat(labels).OrderBy(l=>l.Bounds.Top));
                result.IsCodeLayout=false;
                result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
                return true;
            }
            return TryCellRows(result,runs,labels,canvas,g,fmt,raster,token,source,guides);
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or InvalidOperationException)
        {
            // The provider's result is retained on an unavailable font or raster.
        }
        return false;
    }

    private static bool TryCellRows(TextRecognitionResult result,List<Strip> runs,List<TextLineRegion> labels,
        Bitmap canvas,Graphics g,StringFormat fmt,MonoRaster raster,CancellationToken token,
        Bitmap? source=null,Dictionary<Strip,List<MonoGuide>>? guides=null)
    {
        using var sample = new Bitmap(96, Cell);
        using var probe = Graphics.FromImage(sample);
        var hints = runs.Skip(1).OrderByDescending(r => r.W).Select(r =>
            (Run:r, Text:string.Join(" ",result.Lines.Where(l => l.Bounds.IntersectsWith(r.Area))
                .OrderBy(l => l.Bounds.Left).Select(l => l.Text))))
            .Where(x => x.Text.Length >= 3 && x.Run.W >= 48).Take(4).ToArray();
        if (hints.Length < 2) return false;
        int attempts = 0;
        foreach (int size in Enumerable.Range(10,14).OrderBy(n => Math.Abs(n - hints.Average(x => x.Run.H)*1.1)))
        foreach (string family in new[] { "Consolas", "Cascadia Mono", "Courier New", "Lucida Console" })
        {
            using var font = new Font(family,size,GraphicsUnit.Pixel);
            if (font.Name != family) continue;
            foreach (var mode in new[] { TextRenderingHint.SystemDefault, TextRenderingHint.AntiAliasGridFit,
                TextRenderingHint.ClearTypeGridFit })
            {
                token.ThrowIfCancellationRequested();
                bool gdi = mode == TextRenderingHint.SystemDefault;
                if (!gdi && guides==null) continue;
                var face = new DesktopFace(family,size,FontStyle.Regular,gdi,false);
                probe.TextRenderingHint = g.TextRenderingHint = mode;
                if (!hints.Any(h => HasAnchor(h.Run,h.Text,font,face,sample,probe,fmt))) continue;
                if (++attempts > 8) return false;
                var lines = new List<TextLineRegion>();
                var origins = new List<(TextLineRegion Line, int X)>();
                var budget = new WorkBudget();
                var cache = new Dictionary<(byte,byte),Atlas>();
                int pitch = 0;
                foreach (var run in runs.OrderByDescending(r => r.W))
                {
                    token.ThrowIfCancellationRequested();
                    if (result.ProtectedGraphics.Any(p => p.IntersectsWith(run.Area)) && run != runs[0]) break;
                    using var brush = new SolidBrush(Gray(run.Pen));
                    var key = (run.Paper,run.Pen);
                    if (!cache.TryGetValue(key,out var atlas))
                    {
                        if (!raster.Reserve(94*Cell)) return false;
                        cache[key] = atlas = MakeAtlas(font,mode,run.Paper,brush,fmt,gdi);
                    }
                    if (atlas.Space < 6 || atlas.IdenticalStems) break;
                    pitch = (int)atlas.Space;
                    string? value = gdi ? Decode(run,atlas,s =>
                        raster.Reserve(run.W+2*Pad+8) && CellMatches(run,s,font,canvas,g),
                        budget,token,static (_,_) => 0) :
                        FractionalRow(run,atlas,font,fmt,canvas,g,brush,guides![run],raster,token);
                    if (raster.Exhausted) return false;
                    if (value == null && source!=null && run == runs[0] && runs[1].Paper != run.Paper &&
                        MonoHeading(result,source,run,fmt,token) is { } title)
                    {
                        lines.Add(title);
                        continue;
                    }
                    if (value == null || budget.Exhausted ||
                        result.ProtectedGraphics.Any(p => p.IntersectsWith(run.Area)) ||
                        Words(run,value,font,g,fmt,gdi) is not { Count: > 0 } words) break;
                    var next = new TextLineRegion { Text=value, Bounds=run.Area };
                    next.Words.AddRange(words);
                    lines.Add(next);
                    origins.Add((next,run.Area.X-atlas.Glyphs.First(c => c.Letter == value[0]).Box.Left));
                }
                if (lines.Count != runs.Count || origins.Count < 3 ||
                    lines.Count(l => l.Text.IndexOfAny(['(', ';', '=', '[', '{', '\\', '>']) >= 0) < 2 ||
                    !CoversOriginal(result,lines.Concat(labels))) continue;

                // Only integral advances on a common origin prove literal
                // indentation. A separate editor gutter is not whitespace.
                if (gdi)
                {
                    // Coverage can attach a protected margin graphic to any
                    // code line. That must not change which origin belongs to it.
                    int margin = origins.Min(o => o.X);
                    if (origins.Any(o => (o.X-margin)%pitch != 0 || o.X-margin > pitch*80)) continue;
                    foreach (var (line,x) in origins)
                        line.Text = new string(' ',(x-margin)/pitch) + line.Text;
                }
                lines.AddRange(labels);
                lines.Sort((a,b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
                token.ThrowIfCancellationRequested();
                result.Lines.Clear();
                result.Lines.AddRange(lines);
                foreach (var line in lines)
                    if (!line.ExcludedGraphicBounds.IsEmpty && !result.ProtectedGraphics.Contains(line.ExcludedGraphicBounds))
                        result.ProtectedGraphics.Add(line.ExcludedGraphicBounds);
                // Text already includes all verified whitespace. The
                // heuristic layout pass would indent these rows twice.
                result.IsCodeLayout = false;
                result.Text = string.Join(Environment.NewLine,lines.Select(l => l.Text));
                return true;
            }
        }
        return false;
    }

    // Leave native controls on separate panels intact. In the body the
    // editor may draw a whole string (including its indentation) at a
    // fractional baseline, with different foreground colors on each row.
    private static bool TryPanelBody(TextRecognitionResult result,Bitmap source,List<Strip> runs,Bitmap canvas,
        Graphics g,StringFormat fmt,CancellationToken token)
    {
        if (runs.Count<4) return false;
        // A cropped output pane can have no separate heading. Only extend
        // this path to uniformly painted grayscale editor rows.
        bool plain=runs[0].Paper==runs[1].Paper;
        if (plain && runs.Any(s=>s.Ink.Distinct().Take(18).Count() is <9 or >17)) return false;
        // The active editor line can have a different background. Include
        // one such interior row only when the body paper resumes below it.
        // Its glyphs must reproduce exactly against its own background on
        // the same column grid as the rows above and below.
        int offset=plain ? 0 : 1;
        int last=runs.FindLastIndex(s=>s.Paper==runs[1].Paper);
        // Some log viewers place a link directly on the output paper.
        // Its underline and separation can propose a footer, but require
        // native coverage of the whole label and a verified timestamped
        // body before allowing this extra split.
        bool linkFooter=!plain && runs.Count>=5 && last==runs.Count-1 &&
            UnderlinedFooter(runs[^1],runs[^2]) && result.Lines.Count(l=>l.Text.Contains(':'))>=2;
        if (linkFooter) last--;
        var body=runs.GetRange(offset,last-offset+1).ToArray();
        if (body.Count(s=>s.Paper!=runs[1].Paper)>1 || plain && last!=runs.Count-1) return false;
        if (body.Length<3 || body.Length<runs.Count-2 || body.Max(s=>s.W)<100) return false;
        int top=body[0].Area.Top,bottom=body[^1].Area.Bottom;
        var panels=result.Lines.Where(l=>l.Bounds.Bottom<=top || l.Bounds.Top>=bottom).ToArray();
        if ((plain ? panels.Length!=0 : !panels.Any(l=>l.Text.Length>=2 && l.Bounds.IntersectsWith(runs[0].Area) &&
                l.Bounds.Width>runs[0].H)) ||
            panels.Any(l=>l.Words.Any(w=>w.Bounds.Bottom>top && w.Bounds.Top<bottom))) return false;
        // Include both the title and status strip. Allow space before
        // the title for a leading app icon, never for a missing suffix.
        bool CoveredPanel(Strip panel,bool title)
        {
            var labels=panels.Where(l=>!string.IsNullOrWhiteSpace(l.Text) &&
                l.Bounds.IntersectsWith(panel.Area)).ToArray();
            if (labels.Length==0) return false;
            Rectangle minimize=default,maximize=default,close=default;
            bool controls=title && TryCaptionControls(source,out minimize,out maximize,out close);
            int start=title ? Math.Clamp((int)labels.Min(l=>l.Bounds.Left)-panel.Area.Left,0,panel.H*2) : 0;
            for (int x=start;x<panel.W;x++)
            {
                int px=x+panel.Area.Left;
                if (labels.Any(l=>px>=l.Bounds.Left-3 && px<l.Bounds.Right+3)) continue;
                for (int y=0;y<panel.H;y++)
                {
                    if (panel.Ink[y*panel.W+x]==panel.Paper) continue;
                    int py=y+panel.Area.Top;
                    if (!controls || !(minimize.Contains(px,py) || maximize.Contains(px,py) ||
                        close.Contains(px,py))) return false;
                }
            }
            return true;
        }
        if (!plain && !CoveredPanel(runs[0],true) ||
            body.Length==runs.Count-2 && !CoveredPanel(runs[^1],false)) return false;
        // Only the body is replaced. Keep coverage checks and changes to
        // recognition clips off the native panel objects, even on failure.
        var original=new TextRecognitionResult { RecoveryRawText=result.RecoveryRawText };
        original.Lines.AddRange(result.Lines.Where(l=>!panels.Contains(l)));
        original.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        bool CommitBody(List<TextLineRegion> lines)
        {
            // Do not reinterpret wide column gutters as text spaces.
            if (linkFooter && (lines.Any(l=>l.Text.Contains("  ",StringComparison.Ordinal)) ||
                lines.Count(l=>l.Words.Take(2).Any(w=>w.Text.Count(c=>c==':')>=2 &&
                    w.Text.Count(char.IsAsciiDigit)>=5))<3)) return false;
            if (!CoversOriginal(original,lines)) return false;
            // A verified editor body bypasses the usual desktop pass.
            // Keep that pixel check for separate status-bar labels only.
            var footer=panels.Where(l=>l.Bounds.Top>=bottom).OrderBy(l=>l.Bounds.Left).ToArray();
            if (footer.Length is >=2 and <=8 && body.Length==runs.Count-2)
            {
                var status=new TextRecognitionResult();
                status.Lines.AddRange(footer);
                status.ProtectedGraphics.AddRange(result.ProtectedGraphics);
                RecoverDesktopRuns(status,source,token);
                var checkedLabels=status.Lines.OrderBy(l=>l.Bounds.Left).ToArray();
                if (checkedLabels.Length==footer.Length && checkedLabels.Zip(footer).All(pair=>
                    pair.First.Bounds.IntersectsWith(pair.Second.Bounds) &&
                    pair.First.Bounds.IntersectsWith(runs[^1].Area) && pair.First.ExcludedGraphicBounds.IsEmpty))
                    footer=checkedLabels;
            }
            token.ThrowIfCancellationRequested();
            result.Lines.Clear();
            // Subpixel differences in native boxes on one horizontal bar
            // must not put its rightmost label ahead of its leftmost one.
            result.Lines.AddRange(panels.Where(l=>l.Bounds.Bottom<=top).OrderBy(l=>l.Bounds.Left));
            result.Lines.AddRange(lines.OrderBy(l=>l.Bounds.Top));
            result.Lines.AddRange(footer);
            result.IsCodeLayout=false;
            result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
            return true;
        }
        var first=body.MinBy(s=>s.Area.Left)!;
        var raster=new MonoRaster(canvas.Width);
        // ClearType has fewer green levels than grayscale antialiasing.
        int levels=first.Ink.Distinct().Count();
        // Opaque GDI rendering and ClearType may have the same number
        // of shades. The integral reader still requires a full raster
        // match and a common column grid.
        if (levels<=8 && TryCellRows(original,body.ToList(),[],canvas,g,fmt,raster,token))
            return CommitBody(original.Lines);
        if (levels<=8)
        {
            if (linkFooter)
            {
                // ClearType can draw fully covered pixels at both the
                // brush shade and one step beyond it. Adjust the brush
                // only. Each glyph still has to match the original ink.
                var strips=body.Select(s=>s.Ink.Contains((byte)(s.Pen+Math.Sign(s.Paper-s.Pen))) ?
                    Tones(s,TextRenderingHint.ClearTypeGridFit).Last() : s).ToList();
                var log=ScaledEditor(strips,fmt,raster,token,panelBody:original,fractionalSizes:true)
                    ?? ScaledEditor(strips,fmt,raster,token,panelBody:original);
                return log!=null && CommitBody(log);
            }
            return ScaledEditor(body.ToList(),fmt,raster,token,panelBody:original) is { } scaled &&
                CommitBody(scaled);
        }
        if (first.H<10 || levels>17) return false;
        double center=body.Select(s=>s.H).Order().ElementAt(body.Length/2)+1;
        g.TextRenderingHint=TextRenderingHint.AntiAlias;
        // Scaling can put both the font size and the editor margin between
        // device pixels. Probe the nearest half sizes alongside integral
        // faces under the same raster budget. Preserve the fractional origin
        // in both the character rulers and the final full-string comparison.
        var sizes=Enumerable.Range(13,15).OrderBy(n=>Math.Abs(n-center)).Take(5)
            .Select(n=>(float)n).Concat(new[]{(float)center-.5f,(float)center+.5f})
            .Where(n=>n>=12 && n<=28).OrderBy(n=>Math.Abs(n-center));
        // The first native character only prioritizes probes, never supplies
        // output. A single-glyph probe leaves enough of the bounded raster
        // budget to check every column of long log lines at high DPI.
        char hint=original.Lines.Where(l=>l.Bounds.IntersectsWith(first.Area))
            .OrderBy(l=>l.Bounds.Left).SelectMany(l=>l.Text.TrimStart()).FirstOrDefault();
        // At 125% and 175% scaling an integer em size can be a quarter
        // pixel even when the glyph extents round to the next whole row.
        var quickSizes=sizes.Concat(Enumerable.Range(-10,21).Select(i=>(float)center+i*.25f))
            .Append((float)center-3f)
            .Distinct().Where(n=>n>=12 && n<=28).OrderBy(n=>Math.Abs(n-center));
        bool triedSymbolPair=false;
        foreach (bool quick in new[]{true,false})
        foreach (float size in quick ? quickSizes : sizes)
        foreach (string family in new[] { "Consolas","Cascadia Mono","Lucida Console" })
        {
            if (quick && (hint<'!' || hint>'~')) continue;
            using var font=new Font(family,size,GraphicsUnit.Pixel);
            if (font.Name!=family) continue;
            float pitch=g.MeasureString("M",font,4096,fmt).Width;
            var atlas=new Atlas([],pitch);
            foreach (float dx in quick && size*2!=MathF.Truncate(size*2) ? new[]{.25f,.75f,0f,.5f} :
                size==MathF.Truncate(size) ? new[]{0f} : new[]{.5f,0f})
            for (int phase=0;phase<4;phase++)
            {
                float dy=phase*.25f;
                var glyphs=PhaseAlphabet(first,font,fmt,raster,token,dy,dx,quick ? hint : null);
                if (glyphs==null) return false;
                // Determine the shared origin from a complete first glyph.
                int ink=0;
                while (ink<first.H && first.Ink[ink*first.W]==first.Paper) ink++;
                var margins=new HashSet<int>();
                foreach (var glyph in glyphs)
                {
                    if (glyph.Width>first.W || glyph.Height>first.H) continue;
                    int j=0;
                    while (j<glyph.Height && glyph.Ink[j*glyph.Width]==first.Paper) j++;
                    int y0=ink-j;
                    if (y0<0 || y0+glyph.Height>first.H) continue;
                    bool match=true;
                    for (int y=0;y<glyph.Height && match;y++)
                        match=first.Ink.AsSpan((y+y0)*first.W,glyph.Width)
                            .SequenceEqual(glyph.Ink.AsSpan(y*glyph.Width,glyph.Width));
                    if (match) margins.Add(first.Area.Left-(int)(glyph.Bearing+dx));
                }
                foreach (int margin in margins)
                {
                    var lines=new List<TextLineRegion>();
                    // The row spacing can be fractional too. Learn the
                    // vertical advance from the second line's pixel proof.
                    // Use it only to order the remaining phase probes. Every
                    // row must still match with the same horizontal origin.
                    int originPhase=phase, advance=0;
                    bool rounded=false;
                    int symbolRow=-1;
                    byte[]? symbolInk=null;
                    for (int i=0;i<body.Length;i++)
                    {
                        var run=body[i];
                        using var brush=new SolidBrush(Gray(run.Pen));
                        string? value=null;
                        // The leftmost glyph that proved the margin may
                        // occur later when the crop starts inside a block.
                        bool anchor=run==first;
                        for (int step=0;step<(anchor ? 1 : 4);step++)
                        {
                            int rowPhase=anchor ? phase : (originPhase+i*advance-step)&3;
                            value=FractionalRow(run,atlas,font,fmt,canvas,g,brush,[],raster,token,
                                margin-run.Area.Left,rowPhase*.25f,dx,
                                !rounded && quick && size!=MathF.Truncate(size) ? original : null,
                                () => rounded=true);
                            if (raster.Exhausted) return false;
                            if (value==null) continue;
                            if (i==0) originPhase=rowPhase;
                            if (i==1) advance=(rowPhase-originPhase)&3;
                            break;
                        }
                        if (value==null && !triedSymbolPair && lines.Count>=2)
                        {
                            // Only a grid already proved on two rows can
                            // predict the location of a disputed symbol.
                            triedSymbolPair=true;
                            int predicted=anchor ? phase : (originPhase+i*advance)&3;
                            value=ConfirmPanelSymbolPair(original,run,atlas,font,fmt,canvas,g,brush,
                                raster,token,margin,predicted*.25f,dx,out symbolInk);
                            if (value!=null) symbolRow=i;
                            if (raster.Exhausted) return false;
                        }
                        if (value==null || Words(run,value.TrimStart(' '),font,g,fmt) is not { Count:>0 } words) break;
                        var line=new TextLineRegion { Text=value,Bounds=run.Area };
                        line.Words.AddRange(words);
                        lines.Add(line);
                    }
                    if (lines.Count!=body.Length || !lines.Any(l=>l.Text[0]!=' ')) continue;
                    // Fractionally placed editor glyphs use grayscale
                    // antialiasing. The green projection alone can hide a
                    // corrupt red/blue sample. Reject ambiguous color ramps.
                    if (size!=MathF.Truncate(size))
                    {
                        for (int i=0;i<body.Length;i++)
                            if (!ConsistentEditorColors(source,body[i],i==symbolRow ? symbolInk : null,token))
                                return false;
                    }
                    if (CommitBody(lines)) return true;
                }
            }
        }
        return false;
    }

    private static bool ConsistentEditorColors(Bitmap image,Strip run,byte[]? symbolInk,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var bytes=TextRecognition.ReadPixels(image,run.Area);
        Span<int> colors=stackalloc int[256];
        colors.Clear();
        for (int i=0;i<bytes.Length;i+=4)
        {
            if (bytes[i+3]!=255) return false;
            int rb=1+(bytes[i+2]<<8)+bytes[i];
            // A marker pair confirmed independently by native text and
            // both glyphs can have a shifted green edge. Only its proven
            // samples use the reconstructed level for this comparison.
            byte level=symbolInk==null ? bytes[i+1] : symbolInk[i/4];
            ref int prior=ref colors[level];
            if (prior!=0 && prior!=rb) return false;
            prior=rb;
        }
        return true;
    }

    // A cached antialiased diagonal can move by one gray level inside a
    // stroke. Check one isolated, independently read pair of symbols. Each
    // member needs the same ink support as the rendered glyph. Neither a
    // changed letter nor an inferred operator is eligible for this retry.
    private static string? ConfirmPanelSymbolPair(TextRecognitionResult native,Strip run,Atlas atlas,
        Font font,StringFormat format,Bitmap canvas,Graphics g,SolidBrush brush,MonoRaster raster,
        CancellationToken token,int margin,float baseline,float horizontal,out byte[]? verifiedInk)
    {
        verifiedInk=null;
        var pairs=native.Lines.Where(l=>l.Bounds.IntersectsWith(run.Area)).SelectMany(l=>l.Words)
            .Where(w=>w.Text is { Length:2 } && w.Text[0]==w.Text[1] && w.Text[0] is >= '!' and <= '~' &&
                !char.IsAsciiLetterOrDigit(w.Text[0]) && w.Bounds.IntersectsWith(run.Area)).Take(2).ToArray();
        if (pairs.Length!=1 || atlas.Space<8) return null;
        var pair=pairs[0];
        var mark=pair.Bounds;
        int col=(int)Math.Round((mark.Left+mark.Width/2-margin-horizontal)/atlas.Space)-1;
        if (col is <1 or >196 || !raster.Reserve(canvas.Width)) return null;
        token.ThrowIfCancellationRequested();
        g.Clear(Gray(run.Paper));
        g.DrawString(new string(' ',col)+pair.Text,font,brush,Pad+horizontal,Pad+baseline,format);
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        var proof=TextRecognition.ReadPixels(canvas);
        var box=Bounds(proof,canvas.Width,0,canvas.Width,run.Paper);
        int left=margin+box.Left-Pad-run.Area.Left;
        if (left<1 || left+box.Width>=run.W || box.Height<6 || box.Height>run.H ||
            Math.Abs(run.Area.Left+left-mark.Left)>2 || Math.Abs(run.Area.Left+left+box.Width-mark.Right)>2)
            return null;
        var shades=run.Ink.Distinct().Order().ToArray();
        if (shades.Length is <9 or >17) return null;
        int split=Pad+(int)Math.Round(horizontal+(col+1)*atlas.Space)-box.X;
        for (int top=0;top<=run.H-box.Height;top++)
        {
            if (Math.Abs(run.Area.Top+top-mark.Top)>2 || Math.Abs(run.Area.Top+top+box.Height-mark.Bottom)>2)
                continue;
            var ink=(byte[])run.Ink.Clone();
            int[] support=[0,0], shifts=[0,0];
            bool valid=true;
            for (int y=0;valid && y<box.Height;y++)
            for (int x=0;x<box.Width;x++)
            {
                byte rendered=proof[4*((box.Top+y)*canvas.Width+box.Left+x)+1];
                int index=(top+y)*run.W+left+x, glyph=x<split ? 0 : 1;
                byte observed=ink[index];
                if (rendered==observed)
                {
                    if (observed!=run.Paper) support[glyph]++;
                    continue;
                }
                if (x==0 || x==box.Width-1 || y==0 || y==box.Height-1 ||
                    rendered==run.Paper || observed==run.Paper || rendered==run.Pen || observed==run.Pen ||
                    ++shifts[glyph]>3 || !SameInk(rendered,observed,run) ||
                    Array.IndexOf(shades,rendered)<0 ||
                    Math.Abs(Array.IndexOf(shades,rendered)-Array.IndexOf(shades,observed))!=1)
                { valid=false; break; }
                ink[index]=rendered;
            }
            if (!valid || shifts.Sum()==0 || support.Min()<32 || shifts.Sum()*20>support.Sum()) continue;
            // Run the normal unique-cell and full-string checks against a
            // private copy. The original pixels still determine word boxes.
            var value=FractionalRow(run with { Ink=ink },atlas,font,format,canvas,g,brush,[],raster,token,
                margin-run.Area.Left,baseline,horizontal);
            verifiedInk=ink;
            return value!=null && value.Length>col+3 && value[col-1]==' ' && value[col+2]==' ' &&
                value.AsSpan(col,2).SequenceEqual(pair.Text) ? value : null;
        }
        return null;
    }

    private static bool UnderlinedFooter(Strip label,Strip previous)
    {
        if (label.W<2*label.H || label.Area.Top-previous.Area.Bottom<previous.H ||
            label.Pen==previous.Pen) return false;
        int inset=Math.Max(1,label.W/20);
        for (int y=label.H*2/3;y<label.H;y++)
        {
            var row=label.Ink.AsSpan(y*label.W+inset,label.W-2*inset);
            if (row[0]!=label.Paper && row.IndexOfAnyExcept(row[0])<0) return true;
        }
        return false;
    }

    // A tab or status bar can sit on a separate panel outside the code.
    // Keep the native label only when the entire proportional run matches
    // its own pixels. Its horizontal position is independent of code columns.
    private static List<TextLineRegion> MonoWindowLabels(TextRecognitionResult result, Bitmap image,
        List<Strip> runs, Bitmap canvas, Graphics g, StringFormat format, CancellationToken token)
    {
        var labels = new List<TextLineRegion>();
        foreach (bool top in new[] { true,false })
        {
            if (runs.Count<3) break;
            int index = top ? 0 : runs.Count-1;
            var edge = runs[index];
            var native = top ? result.Lines.MinBy(l=>l.Bounds.Top)! : result.Lines.MaxBy(l=>l.Bounds.Bottom)!;
            bool outside = top ? native.Bounds.Bottom<=edge.Area.Top : native.Bounds.Top>=edge.Area.Bottom;
            if (!outside && edge.Paper==runs[top ? 1 : index-1].Paper) continue;
            if (native.Text.Length is < 2 or > 100 || !native.ExcludedGraphicBounds.IsEmpty ||
                !native.RecognitionClipBounds.IsEmpty || native.Text.Any(char.IsControl)) continue;
            var sample = new TextRecognitionResult();
            sample.Lines.Add(native);
            foreach (var run in DesktopRuns(image,sample,token,true))
            {
                if (!run.Row.ExcludedGraphicBounds.IsEmpty || !native.Bounds.IntersectsWith(run.Area) ||
                    (outside ? (top ? run.Area.Bottom>edge.Area.Top : run.Area.Top<edge.Area.Bottom) :
                        run.Area!=edge.Area)) continue;
                run.Row.Text=native.Text;
                using var font=FindCellFont(run,canvas,g,token);
                var words=font!=null ? Words(run,native.Text,font,g,format,true) :
                    PanelWords(run,canvas,g,format,token);
                if (words is not { Count: > 0 }) continue;
                run.Row.Bounds=run.Area;
                run.Row.Words.AddRange(words);
                labels.Add(run.Row);
                if (!outside) runs.RemoveAt(index);
                break;
            }
        }
        return labels;
    }

    private static List<TextWordRegion>? PanelWords(Strip s,Bitmap canvas,Graphics g,
        StringFormat format,CancellationToken token)
    {
        using var brush=new SolidBrush(Gray(s.Pen));
        foreach (float size in Enumerable.Range(20,33).Select(n=>n*.5f).OrderBy(n=>Math.Abs(n-s.H*1.2)))
        foreach (string name in new[] { "Segoe UI","Arial","Tahoma" })
        foreach (var style in new[] { FontStyle.Regular,FontStyle.Bold })
        {
            token.ThrowIfCancellationRequested();
            using var font=new Font(name,size,style,GraphicsUnit.Pixel);
            g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
            float measured=g.MeasureString(s.Row.Text,font,4096,format).Width;
            if (measured>canvas.Width-2*Pad || Math.Abs(measured-s.W)>size) continue;
            g.Clear(Gray(s.Paper));
            g.DrawString(s.Row.Text,font,brush,Pad,Pad,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var pixels=TextRecognition.ReadPixels(canvas);
            var b=Bounds(pixels,canvas.Width,0,canvas.Width,s.Paper);
            if (b.Size!=s.Area.Size) continue;
            bool ok=true;
            for (int y=0;ok && y<s.H;y++)
            for (int x=0;x<s.W;x++)
                if (pixels[4*((y+b.Top)*canvas.Width+x+b.Left)+1]!=s.Ink[y*s.W+x])
                { ok=false; break; }
            if (ok) return Words(s,s.Row.Text,font,g,format);
        }
        return null;
    }

    // A scaled editor may place glyphs on a fractional grid independent of
    // the rounded font size. Verify every non-overlapping glyph and all the
    // intervening paper, then require a common physical column grid.
    private sealed record PhaseGlyph(char Value,float Bearing,int Top,int Width,int Height,byte[] Ink);
    private readonly record struct EdgeShade(char Letter,int X,int Y,float Bearing,int Direction,int Column);
    private static List<PhaseGlyph>? PhaseAlphabet(Strip s,Font font,StringFormat format,MonoRaster raster,
        CancellationToken token,float? baseline=null,float horizontal=0,char? probe=null)
    {
        int count=probe.HasValue ? 1 : 94, width=count*Cell;
        char Letter(int index)=>probe??(char)(index+33);
        using var canvas=new Bitmap(width,Cell);
        using var g=Graphics.FromImage(canvas);
        using var brush=new SolidBrush(Gray(s.Pen));
        g.TextRenderingHint=baseline.HasValue ? TextRenderingHint.AntiAlias : TextRenderingHint.ClearTypeGridFit;
        var glyphs=new List<PhaseGlyph>();
        for (int phase=0;phase<(baseline.HasValue ? 1 : 8);phase++)
        {
            token.ThrowIfCancellationRequested();
            if (!raster.Reserve(width)) return null;
            float offset=horizontal+phase/8f;
            g.Clear(Gray(s.Paper));
            for (int i=0;i<count;i++)
                g.DrawString(Letter(i).ToString(),font,brush,i*Cell+Pad+offset,Pad+(baseline??0),format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            var p=TextRecognition.ReadPixels(canvas);
            for (int i=0;i<count;i++)
            {
                var box=Bounds(p,width,i*Cell,(i+1)*Cell,s.Paper);
                if (box.IsEmpty || box.Bottom>=Cell || box.Right>=(i+1)*Cell) continue;
                var ink=new byte[box.Width*box.Height];
                for (int y=0;y<box.Height;y++)
                for (int x=0;x<box.Width;x++) ink[y*box.Width+x]=p[4*((box.Y+y)*width+x+box.X)+1];
                glyphs.Add(new(Letter(i),box.X-i*Cell-Pad-offset,box.Y,box.Width,box.Height,ink));
            }
        }
        return glyphs;
    }

    // A path or template inside an otherwise proportional dialog has its
    // own column origin. Keep this probe small and share the raster budget
    // across the dialog, including rejected candidates.
    private static TextLineRegion? MonoDialogLine(Strip run,StringFormat format,MonoRaster raster,
        CancellationToken token)
    {
        if (run.H is < 10 or > 26 || run.W<100 || run.W>1800 || raster.Exhausted) return null;
        using var canvas=new Bitmap(96,Cell);
        using var g=Graphics.FromImage(canvas);
        foreach (int size in Enumerable.Range(12,16).OrderBy(n=>Math.Abs(n-run.H*1.1)).Take(3))
        {
            token.ThrowIfCancellationRequested();
            using var font=new Font("Consolas",size,GraphicsUnit.Pixel);
            if (font.Name!="Consolas") return null;
            float pitch=g.MeasureString("M",font,4096,format).Width;
            var glyphs=PhaseAlphabet(run,font,format,raster,token);
            if (glyphs==null) return null;
            if (PhaseLine(run,glyphs,pitch,token) is { } read && read.Line.Text.Length>=10)
                return read.Line;
        }
        return null;
    }

    // A second read can confirm an entire line when only a distant stem
    // differs in the first read. It cannot supply or change any glyph.
    private static bool ConfirmPanelLine(TextRecognitionResult body,TextLineRegion decoded,int column)
    {
        foreach (var native in body.Lines)
        {
            if (native.Text.Length!=decoded.Text.Length ||
                Math.Abs(native.Bounds.Left-decoded.Bounds.Left)>3 ||
                Math.Abs(native.Bounds.Right-decoded.Bounds.Right)>3 ||
                Math.Abs(native.Bounds.Top-decoded.Bounds.Top)>3 ||
                Math.Abs(native.Bounds.Bottom-decoded.Bounds.Bottom)>3) continue;
            if (native.Text==decoded.Text) return true;
            int count=0;
            for (int i=0;i<decoded.Text.Length;i++)
            {
                if (native.Text[i]==decoded.Text[i]) continue;
                if (++count>1 || Math.Abs(i-column)<6 ||
                    native.Text[i] is not ('1' or 'I' or 'l') ||
                    decoded.Text[i] is not ('1' or 'I' or 'l')) { count=-1; break; }
            }
            if (count==1 && !string.IsNullOrEmpty(body.RecoveryRawText) &&
                body.RecoveryRawText.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries)
                    .Contains(decoded.Text,StringComparer.Ordinal)) return true;
        }
        return false;
    }

    private static List<TextLineRegion>? ScaledEditor(List<Strip> runs,StringFormat format,MonoRaster raster,
        CancellationToken token, bool independentCells=false,TextRecognitionResult? panelBody=null,
        bool fractionalSizes=false,TextRecognitionResult? consoleNative=null,Bitmap? consoleSource=null)
    {
        var first=runs.MaxBy(s=>s.W)!;
        if (first.H<12 || first.W<100) return null;
        using var canvas=new Bitmap(96,Cell);
        using var g=Graphics.FromImage(canvas);
        var center=runs.Select(s=>s.H).Order().ElementAt(runs.Count/2)*1.1;
        var ordered=runs.OrderByDescending(r=>r.W).ToArray();
        var consoleRead=consoleNative?.RecoveryRawText;
        var support=consoleRead is not { Length: >0 and <=16384 } ? null :
            consoleRead.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var sizes=Enumerable.Range(13,15).Select(n=>fractionalSizes ? n+.5f : n).OrderBy(n=>Math.Abs(n-center));
        string[] families=["Consolas","Cascadia Mono","Lucida Console"];
        // Digits alone have no descenders. Search the taller em sizes for
        // isolated cells, keeping the same cumulative raster budget.
        int limit=(int)Math.Floor(runs.Max(s=>s.H)*1.58);
        var faces=independentCells ?
            families.SelectMany(name=>sizes.Where(n=>n<=limit).Select(n=>(size:n,name))) :
            sizes.Take(5).SelectMany(n=>families.Select(name=>(size:n,name)));
        var candidates=faces.ToList();
        int initialCount=candidates.Count;
        for (int candidate=0;candidate<candidates.Count;candidate++)
        {
            var (size,name)=candidates[candidate];
            token.ThrowIfCancellationRequested();
            using var font=new Font(name,size,GraphicsUnit.Pixel);
            if (font.Name!=name) continue;
            float nominal=g.MeasureString("M",font,4096,format).Width;
            var grids=new Dictionary<(byte,byte),List<PhaseGlyph>>();
            var lines=new List<(TextLineRegion Line,float X,float Last)>();
            var edges=independentCells ? null : new List<EdgeShade>();
            bool confirmed=panelBody!=null;
            foreach (var s in ordered)
            {
                var key=(s.Paper,s.Pen);
                if (!grids.TryGetValue(key,out var glyphs))
                {
                    glyphs=PhaseAlphabet(s,font,format,raster,token);
                    if (glyphs==null) return null;
                    grids.Add(key,glyphs);
                }
                int previous=edges?.Count??0;
                var read=PhaseLine(s,glyphs,nominal,token,edges,support!=null);
                if (read==null && support!=null && consoleNative!=null && consoleSource!=null &&
                    edges is { Count: 0 })
                {
                    read=ConfirmConsoleFringes(consoleNative,consoleSource,s,support,font,format,
                        glyphs,nominal,raster,edges,token,out bool inconsistentAtlas);
                    // A first-use glyph cache can change between drawing the
                    // alphabet and the complete row. Rebuild only that face,
                    // once, under the original budget. Never retain a partial
                    // row or a prior decision across the two attempts.
                    if (inconsistentAtlas && candidates.Count==initialCount)
                        candidates.Add((size,name));
                }
                if (read is not { } line) break;
                // A ClearType edge inside a symbol can round differently
                // between captures. Allow one such shade in the whole
                // viewport only when the independent read confirms the
                // entire row. Never relax digit or stem matching here.
                if (support!=null && edges!=null && edges.Count>previous &&
                    !char.IsAsciiLetter(edges[previous].Letter))
                    confirmed=line.Line.Text.Length>=10 && support.Contains(line.Line.Text);
                if (confirmed && panelBody!=null && edges!=null && edges.Count>previous)
                    confirmed=line.Line.Text.Length>=10 &&
                        ConfirmPanelLine(panelBody!,line.Line,edges[previous].Column);
                lines.Add(line);
            }
            if (lines.Count!=runs.Count || lines[0].Line.Text.Length<10) continue;
            if (support!=null && edges!=null && edges.Any(edge=>!char.IsAsciiLetter(edge.Letter)) &&
                (edges.Count!=1 || lines.Any(l=>l.Line.Text.Contains("  ",StringComparison.Ordinal)))) continue;
            // A single shade requires a confirmed row. A pair requires
            // both rows independently confirmed and the same letter edge
            // at two fractional positions. Preserve the existing repeated
            // edge proof for three or more rows.
            if (edges is { Count: > 0 } &&
                (edges.Count<3 && !confirmed ||
                 edges.Count>=2 && (edges.Select(e=>(e.Letter,e.X,e.Y,e.Direction)).Distinct().Count()!=1 ||
                    edges.Select(e=>e.Bearing).Distinct().Count()<2)))
            {
                // ClearType's cached edge rounding may vary with the last
                // scaled font. Re-render one near match after the other
                // faces, under the same work budget and acceptance rules.
                if (panelBody!=null && edges.Count==1 && candidates.Count==initialCount)
                    candidates.Add((size,name));
                continue;
            }
            // Each table cell has its own origin. Preserve row-major order
            // without interpreting column gaps as leading spaces.
            if (independentCells)
            {
                var byArea=lines.ToDictionary(l=>l.Line.Bounds,l=>l.Line);
                return runs.Select(s=>byArea[s.Area]).ToList();
            }
            float pitch=(lines[0].Last-lines[0].X)/(lines[0].Line.Text.Length-1);
            float margin=lines.Min(l=>l.X);
            bool ok=true;
            foreach (var (line,x,last) in lines)
            {
                int columns=(int)Math.Round((x-margin)/pitch);
                if (columns is < 0 or > 80 || Math.Abs(x-margin-columns*pitch)>.55 ||
                    Math.Abs(last-x-(line.Text.Length-1)*pitch)>.65) { ok=false; break; }
                line.Text=new string(' ',columns)+line.Text;
            }
            if (ok) return lines.Select(l=>l.Line).ToList();
        }
        return null;
    }

    // The raster cache can change glyphs independently between two
    // draws. Two triplets may therefore move in the same direction.
    // Still require one letter and one symbol at most, and the same
    // single interior symbol that must survive the full glyph check.
    internal static bool ClassifyConsoleEdges(string text, float pitch, int height,
        List<(int Y,int Subpixel,int Step)> changes, out int interior, out List<(int X,int Y)> samples)
    {
        samples=[];
        interior=-1;
        if (changes.Count is 0 or >9 || !(pitch>0) || !float.IsFinite(pitch)) return false;
        int letter=-1,symbol=-1;
        for (int i=0;i<changes.Count;)
        {
            var first=changes[i];
            int end=i+1;
            while (end<changes.Count && changes[end].Y==first.Y &&
                changes[end].Subpixel==changes[end-1].Subpixel+1) end++;
            int left=first.Subpixel/3,right=changes[end-1].Subpixel/3;
            int col=(int)Math.Floor((left-Pad)/pitch);
            if ((uint)col>=text.Length || (int)Math.Floor((right-Pad)/pitch)!=col ||
                text[col] is ' ' or 'I' or 'l' or '|' || char.IsAsciiDigit(text[col]) ||
                first.Y<=0 || first.Y>=height-1) return false;
            if (end-i==3 && first.Step is -1 or 1 && changes[i+1].Step==first.Step &&
                changes[i+2].Step==first.Step)
            {
                if (char.IsAsciiLetter(text[col]))
                {
                    if (letter>=0) return false;
                    letter=col;
                }
                else
                {
                    if (symbol>=0) return false;
                    symbol=col;
                }
                samples.Add(((first.Subpixel+1)/3,first.Y));
            }
            else
            {
                if (interior>=0 || left!=right || char.IsAsciiLetter(text[col])) return false;
                interior=col;
            }
            i=end;
        }
        return interior>=0 && (symbol<0 || symbol==interior);
    }


    // ClearType rounds each glyph independently. A changed coverage
    // sample moves three consecutive subpixels by one palette level.
    // Check each full triplet against the rendered row, including the
    // neighboring pixel when the triplet straddles a pixel boundary.
    // A second triplet must belong to the other glyph, with either direction.
    private static (TextLineRegion Line,float X,float Last)? ConfirmConsoleFringes(
        TextRecognitionResult native,Bitmap source,Strip run,HashSet<string> support,Font font,
        StringFormat format,List<PhaseGlyph> glyphs,float pitch,MonoRaster raster,List<EdgeShade> edges,
        CancellationToken token,out bool inconsistentAtlas)
    {
        inconsistentAtlas=false;
        token.ThrowIfCancellationRequested();
        var originals=native.Lines.Where(l=>l.Bounds.IntersectsWith(run.Area)).Take(2).ToArray();
        if (originals.Length!=1 || !originals[0].RecognitionClipBounds.IsEmpty ||
            !originals[0].ExcludedGraphicBounds.IsEmpty || native.ProtectedGraphics.Any(p=>p.IntersectsWith(run.Area)))
            return null;
        string text=originals[0].Text;
        // Numeric rows never enter this path. Neither agreeing reads nor
        // subpixel colors can override a digit or an ambiguous vertical stem.
        if (text.Length is <10 or >160 || !support.Contains(text) ||
            text.Any(c=>c<' ' || c>'~' || char.IsAsciiDigit(c)) ||
            !text.Any(c=>c!=' ' && !char.IsAsciiLetter(c)) ||
            Math.Abs(text.Length*pitch-run.W)>pitch || run.Area.Left<2 || run.Area.Right>source.Width-2 ||
            run.Area.Top<1 || run.Area.Bottom>=source.Height) return null;
        int width=run.W+2*Pad+16;
        if (!raster.Reserve(width)) return null;
        using var image=new Bitmap(width,Cell);
        using var draw=Graphics.FromImage(image);
        using var brush=new SolidBrush(Gray(run.Pen));
        draw.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        draw.Clear(Gray(run.Paper));
        draw.DrawString(text,font,brush,Pad,Pad,format);
        draw.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        var reference=TextRecognition.ReadPixels(image);
        var box=Bounds(reference,width,0,width,run.Paper);
        if (box.Size!=run.Area.Size || box.Left<2 || box.Right>width-2 ||
            box.Top<1 || box.Bottom>=Cell) return null;
        // ClearType's seven channel values include both end colors. Use
        // this actual rendering as the palette, including its nonlinear ramp.
        var levels=new SortedSet<byte>();
        for (int i=0;i<reference.Length;i+=4)
        {
            for (int c=0;c<3;c++) levels.Add(reference[i+c]);
            if (levels.Count>7) return null;
        }
        if (levels.Count!=7 || levels.Min!=Math.Min(run.Paper,run.Pen) ||
            levels.Max!=Math.Max(run.Paper,run.Pen)) return null;
        var ramp=levels.ToArray();
        var clip=new Rectangle(0,run.Area.Top-1,source.Width,run.H+2);
        var original=TextRecognition.ReadPixels(source,clip);
        var changes=new List<(int Y,int Subpixel,int Step)>();
        for (int y=0;y<clip.Height;y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x=0;x<clip.Width;x++)
            {
                int u=x-run.Area.Left+box.Left;
                int from=4*(y*clip.Width+x),to=4*((y+box.Top-1)*width+u);
                if (original[from+3]!=255) return null;
                for (int c=2;c>=0;c--)
                {
                    byte actual=original[from+c], expected=(uint)u<width ? reference[to+c] : run.Paper;
                    if (actual==expected) continue;
                    if (changes.Count>=9 || !box.Contains(u,y+box.Top-1)) return null;
                    int index=Array.IndexOf(ramp,actual);
                    changes.Add((y-1,3*u+2-c,index<0 ? 0 : index-Array.IndexOf(ramp,expected)));
                }
            }
        }
        if (!ClassifyConsoleEdges(text,pitch,run.H,changes,out int interior,out var samples)) return null;
        var corrected=(byte[])run.Ink.Clone();
        foreach (var (x,y) in samples)
        {
            int pixel=y*run.W+x-box.Left;
            byte value=reference[4*((box.Top+y)*width+x)+1];
            if (!SameInk(corrected[pixel],value,run)) return null;
            corrected[pixel]=value;
        }
        if (samples.Count==0)
        {
            // No fringe to correct. Only rebuilding the atlas can resolve
            // a disagreement with the complete row in this case.
            inconsistentAtlas=true;
            return null;
        }
        var residual=new List<EdgeShade>();
        if (PhaseLine(run with { Ink=corrected },glyphs,pitch,token,residual,true) is not { } result ||
            result.Line.Text!=text || residual.Count!=1 || residual[0].Column!=interior)
        {
            inconsistentAtlas=true;
            return null;
        }
        edges.Add(residual[0]);
        return result;
    }

    private static (TextLineRegion Line,float X,float Last)? PhaseLine(Strip s,List<PhaseGlyph> glyphs,
        float pitch,CancellationToken token,List<EdgeShade>? edges=null,bool symbolEdges=false)
    {
        var row=new TextLineRegion { Bounds=s.Area,Text="" };
        EdgeShade? rowEdge=null;
        int x=0,baseline=0,wordStart=0,wordLeft=0;
        float first=0,prev=0;
        while (x<s.W)
        {
            token.ThrowIfCancellationRequested();
            int top=0;
            while (top<s.H && s.Ink[top*s.W+x]==s.Paper) top++;
            if (top==s.H) { x++; continue; }
            PhaseGlyph? selected=null;
            EdgeShade? selectedEdge=null;
            int chosenY=0,spaces=0;
            foreach (var glyph in glyphs)
            {
                if (x+glyph.Width>s.W || glyph.Height>s.H) continue;
                float distance=(x-glyph.Bearing-prev)/pitch;
                int gap=row.Text.Length==0 ? 0 : (int)Math.Round(distance)-1;
                if (gap is < 0 or > 8 || row.Text.Length!=0 && Math.Abs(distance-gap-1)>.25) continue;
                int y0=baseline+glyph.Top;
                if (row.Text.Length==0)
                {
                    int j=0;
                    while (j<glyph.Height && glyph.Ink[j*glyph.Width]==s.Paper) j++;
                    y0=top-j;
                }
                if (y0<0 || y0+glyph.Height>s.H || top<y0 || top>=y0+glyph.Height ||
                    s.Ink[top*s.W+x]!=glyph.Ink[(top-y0)*glyph.Width]) continue;
                bool ok=true;
                EdgeShade? edge=null;
                for (int y=0;ok && y<s.H;y++)
                for (int k=0;k<glyph.Width;k++)
                {
                    byte v=y<y0 || y>=y0+glyph.Height ? s.Paper : glyph.Ink[(y-y0)*glyph.Width+k];
                    byte observed=s.Ink[y*s.W+x+k];
                    if (v==observed) continue;
                    if (edges==null || edge!=null || rowEdge!=null ||
                        !char.IsAsciiLetter(glyph.Value) && (!symbolEdges || char.IsAsciiDigit(glyph.Value)) ||
                        k==0 || k==glyph.Width-1 || y<=y0 || y>=y0+glyph.Height-1 ||
                        !SameInk(v,observed,s)) { ok=false; break; }
                    edge=new(glyph.Value,k,y-y0,glyph.Bearing,Math.Sign(observed-v),row.Text.Length+gap);
                }
                if (!ok) continue;
                if (selected!=null && (selected.Value!=glyph.Value || selected.Width!=glyph.Width))
                {
                    // A short glyph can be a prefix of a wider one. Reject
                    // that interpretation only if it leaves a stroke in the
                    // same cell, before the next glyph could start.
                    if (selected.Width==glyph.Width) return null;
                    var shorter=selected.Width<glyph.Width ? selected : glyph;
                    int end=Math.Min(s.W,(int)Math.Floor(x-shorter.Bearing+pitch*.95));
                    bool stroke=false;
                    for (int k=x+shorter.Width;k<end && !stroke;k++)
                    for (int y=0;y<s.H;y++)
                        if (s.Ink[y*s.W+k]!=s.Paper) { stroke=true; break; }
                    if (!stroke) return null;
                    if (shorter==glyph) continue;
                }
                if (selected!=null && selectedEdge==null && edge!=null &&
                    selected.Value==glyph.Value && selected.Width==glyph.Width) continue;
                selected=glyph; selectedEdge=edge; chosenY=y0; spaces=gap;
            }
            if (selected==null) return null;
            rowEdge??=selectedEdge;
            if (row.Text.Length==0)
            {
                first=x-selected.Bearing;
                baseline=chosenY-selected.Top;
            }
            if (spaces>0)
            {
                AddWord(x);
                row.Text+=new string(' ',spaces);
                wordStart=row.Text.Length;
                wordLeft=x;
            }
            row.Text+=selected.Value;
            prev=x-selected.Bearing;
            x+=selected.Width;
        }
        if (row.Text.Length==0) return null;
        if (rowEdge is { } residual) edges!.Add(residual);
        AddWord(s.W);
        return (row,first+s.Area.Left,prev+s.Area.Left);

        void AddWord(int end)
        {
            int right=end,top=s.H,bottom=0;
            for (int j=wordLeft;j<end;j++)
            for (int y=0;y<s.H;y++)
                if (s.Ink[y*s.W+j]!=s.Paper)
                { right=j+1; top=Math.Min(top,y); bottom=Math.Max(bottom,y+1); }
            row.Words.Add(new TextWordRegion { Text=row.Text[wordStart..],
                Bounds=Rectangle.FromLTRB(s.Area.X+wordLeft,s.Area.Y+top,s.Area.X+right,s.Area.Y+bottom) });
        }
    }

    private static TextLineRegion? MonoHeading(TextRecognitionResult result, Bitmap image, Strip top,
        StringFormat format, CancellationToken token)
    {
        // A proportional title beside an icon is outside the code grid.
        var header = new TextRecognitionResult();
        header.Lines.AddRange(result.Lines.Where(l => l.Bounds.IntersectsWith(top.Area)));
        foreach (var run in DesktopRuns(image,header,token,true))
        {
            if (run.Row.ExcludedGraphicBounds.IsEmpty || run.Area.Right != top.Area.Right) continue;
            string hint = string.Join(" ",header.Lines.OrderBy(l => l.Bounds.Left).Select(l => l.Text));
            int split = hint.IndexOf(' ');
            if (split is 1 or 2) hint = hint[(split+1)..];
            run.Row.Text = hint;
            if (Identify([run],format,token) is not { } face ||
                ReadStrip(run,face,format,new(),new(),token) is not { } decoded) continue;
            run.Row.Bounds = run.Area;
            run.Row.Text = decoded.Value;
            run.Row.Words.AddRange(decoded.Words);
            return run.Row;
        }
        return null;
    }

    private readonly record struct MonoGuide(int X,int Height,byte Shade);

    private static List<Strip>? MonoStrips(Bitmap image, byte[] pixels, Dictionary<Strip,List<MonoGuide>> guides,
        CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        var bg = new byte[h];
        var counts = new int[256];
        for (int y=0; y<h; y++)
        {
            Array.Clear(counts);
            for (int x=0; x<w; x++)
            {
                byte v = pixels[y*w+x];
                if (++counts[v] > counts[bg[y]]) bg[y] = v;
            }
            if (counts[bg[y]] < w/2) return null;
        }
        // A single inset tab can occupy less than half of the title bar.
        // Use its local background only when the complete rectangle is
        // visible, with flat margins and no icons on either side.
        int a0=0,b0=w;
        while (a0<w && pixels[a0]==bg[0]) a0++;
        while (b0>a0 && pixels[b0-1]==bg[0]) b0--;
        if (b0<w && b0-a0>=24)
        {
            byte shade=pixels[a0];
            int row=0;
            while (row<h && row<64 && bg[row]==bg[0] &&
                pixels[row*w+a0]==shade && pixels[row*w+b0-1]==shade &&
                pixels.AsSpan(row*w,a0).IndexOfAnyExcept(bg[0])<0 &&
                pixels.AsSpan(row*w+b0,w-b0).IndexOfAnyExcept(bg[0])<0) row++;
            if (row is >= 12 and < 64 && row<h &&
                pixels.AsSpan(a0,b0-a0).IndexOfAnyExcept(shade)<0 &&
                pixels.AsSpan((row-1)*w+a0,b0-a0).IndexOfAnyExcept(shade)<0)
                Array.Fill(bg,shade,0,row);
        }
        // An indentation guide may run behind a glyph. Require a long
        // straight section and a continuation of the same shade, then draw
        // it underneath the proposed text during pixel verification.
        var rule = new bool[pixels.Length];
        for (int x=0; x<w; x++)
        {
            token.ThrowIfCancellationRequested();
            for (int y=0; y<h;)
            {
                int first = y++;
                while (y<h && pixels[y*w+x] == pixels[first*w+x]) y++;
                if (y-first < 32) continue;
                for (int j=first; j<y; j++) rule[j*w+x] = true;
                byte shade = pixels[first*w+x];
                if (shade==bg[first] || Math.Abs(shade-bg[first])>60) continue;
                for (int j=y; j<Math.Min(h,y+24) && bg[j]==bg[first]; j++)
                    if (pixels[j*w+x]==shade) rule[j*w+x]=true;
            }
            // Antialiased tips and a highlighted row can change the shade
            // of a continuous guide. Keep such columns out of band detection
            // only. The original pixels still participate in every proof.
            for (int y=0; y<h; y++)
            {
                int first=y;
                while (y<h && pixels[y*w+x]!=bg[y] && Math.Abs(pixels[y*w+x]-bg[y])<=40) y++;
                if (y-first>=32)
                    for (int j=first;j<y;j++) rule[j*w+x]=true;
            }
        }
        var rows = new List<Strip>();
        int start = -1, end = -1, left = w, right = 0;
        for (int y=0; y<=h+2; y++)
        {
            if (y<h)
            {
                int a = 0, b = w;
                while (a<b && pixels[y*w+a]!=bg[y]) a++;
                while (a<b && pixels[y*w+b-1]!=bg[y]) b--;
                for (int x=a;x<b;x++)
                {
                    if (pixels[y*w+x]==bg[y] || rule[y*w+x]) continue;
                    if (start<0) start=y;
                    end=y;
                    left=Math.Min(left,x);
                    right=Math.Max(right,x+1);
                }
            }
            if (start<0 || y-end<3) continue;
            // An underscore may be a single detached scan line under a
            // capital-only row. The complete run must still match exactly.
            if (y<h-1 && end-start>=9 && bg[y]==bg[start] && bg[y+1]==bg[start] &&
                Enumerable.Range(left,right-left).Any(x=>pixels[(y+1)*w+x]!=bg[y+1]) &&
                y+2<h && Enumerable.Range(left,right-left).All(x=>pixels[(y+2)*w+x]==bg[y+2]))
                continue;
            if (end-start is < 4 or > 28 || start==0 || end==h-1 || rows.Count>=64) return null;
            var box = Rectangle.FromLTRB(left,start,right,end+1);
            var ink = new byte[box.Width*box.Height];
            byte paper=bg[start], pen=paper;
            for (int j=start;j<=end;j++)
            {
                if (bg[j]!=paper) return null;
                for (int x=left;x<right;x++)
                {
                    byte v=pixels[j*w+x];
                    ink[(j-start)*box.Width+x-left]=v;
                    if (Math.Abs(v-paper)>Math.Abs(pen-paper)) pen=v;
                }
            }
            if (Math.Abs(pen-paper)<70) return null;
            var run = new Strip(new TextLineRegion(),box,ink,paper,pen);
            rows.Add(run);
            var behind = new List<MonoGuide>();
            for (int x=left;x<right;x++)
            {
                int before=(start-1)*w+x, after=(end+1)*w+x;
                if (!rule[before] || pixels[before]==paper || bg[start-1]!=paper) continue;
                int extent=0;
                if (rule[after] && pixels[before]==pixels[after] && bg[end+1]==paper)
                    extent=box.Height;
                else
                    while (extent<box.Height && rule[before+(extent+1)*w] &&
                        pixels[before+(extent+1)*w]==pixels[before]) extent++;
                if (extent>0) behind.Add(new(x-left,extent,pixels[before]));
            }
            if (behind.Count > 4) return null;
            guides.Add(run,behind);
            start=-1; left=w; right=0;
        }
        return rows;
    }

    // A per-image scratch set shared by all rows, offsets and faces. Only
    // the green plane is needed, at most 95 * 2464 * 40 bytes. Also bound
    // cumulative atlas, ruler and proof readback across font attempts.
    private sealed class MonoRaster(int stride)
    {
        private readonly byte[]?[] rulers = new byte[95][];
        private readonly byte[] scan = new byte[stride*4];
        private int remaining = 128*1024*1024;
        internal bool Exhausted => remaining < 0;
        internal bool Reserve(int width) => !Exhausted && (remaining -= width*Cell*4) >= 0;

        internal byte[] Read(Bitmap canvas,int width,char letter)
        {
            var green = rulers[letter-' '] ??= new byte[stride*Cell];
            var data = canvas.LockBits(new Rectangle(0,0,width,Cell),ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                for (int y=0;y<Cell;y++)
                {
                    Marshal.Copy(data.Scan0+y*data.Stride,scan,0,width*4);
                    for (int x=0;x<width;x++) green[y*width+x]=scan[4*x+1];
                }
            }
            finally { canvas.UnlockBits(data); }
            return green;
        }
    }

    // At fractional advances even the same glyph can have different edge
    // coverage in successive cells. Render a ruler for each character at
    // the candidate pitch, then verify the winning string including edges.
    private static string? FractionalRow(Strip run, Atlas atlas, Font font, StringFormat format,
        Bitmap canvas, Graphics g, SolidBrush brush, List<MonoGuide> guides, MonoRaster raster, CancellationToken token,
        int? sharedX=null,float baseline=0,float horizontal=0,
        TextRecognitionResult? corroboration=null,Action? usedEdge=null)
    {
        int X(int col) => (int)Math.Round(col*atlas.Space+horizontal);
        int count = (int)Math.Ceiling((run.W-(sharedX??0))/atlas.Space)+2;
        if (count > 200) return null;
        int width = X(count)+Pad*2;
        if (width > canvas.Width) return null;
        var rulers = new Dictionary<char,byte[]>();
        void Render(string value,int x0,int y0)
        {
            g.Clear(Gray(run.Paper));
            foreach (var guide in guides)
            {
                using var shade = new SolidBrush(Gray(guide.Shade));
                g.FillRectangle(shade,Pad-x0+guide.X,Pad-y0,1,guide.Height);
            }
            g.DrawString(value,font,brush,Pad+horizontal,Pad+baseline,format);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        }
        byte At(int x,int y) => (uint)x < run.W && (uint)y < run.H ?
            run.Ink[y*run.W+x] : run.Paper;
        string? best = null;
        bool needsEdge=false;
        // A fractional GDI+ glyph can round one interior edge to an
        // adjacent coverage level. Never infer a digit or punctuation
        // this way. Require independent native text and a unique glyph.
        bool allowEdge=corroboration!=null && run.W>=80 && run.H>=10 && atlas.Space>=8;
        var offsets = new HashSet<(int,int)>();
        if (sharedX is int origin)
            for (int top=0;top<=Cell-run.H;top++) offsets.Add((origin,Pad-top));
        foreach (var glyph in atlas.Glyphs)
        {
            if (glyph.Box.Height > run.H || glyph.Box.Width > run.W) continue;
            int y = 0;
            while (y<run.H && At(glyph.Anchor,y)==run.Paper) y++;
            int top=y-glyph.First;
            if (top<0 || top+glyph.Box.Height>run.H) continue;
            bool ok=true;
            for (int j=0;j<glyph.Box.Height;j++)
                if (At(glyph.Anchor,j+top)!=glyph.Mask[j*glyph.Box.Width+glyph.Anchor]) { ok=false; break; }
            if (ok) offsets.Add((-glyph.Box.Left,top-glyph.Box.Top));
        }
        foreach (var (x0,y0) in offsets)
        {
            token.ThrowIfCancellationRequested();
            if (guides.Count != 0) rulers.Clear();
            int n=(int)Math.Ceiling((run.W-x0-horizontal-1)/atlas.Space);
            if (n<1 || n>=count || y0>Pad || Pad-y0+run.H>Cell) continue;
            var chars = new char[n];
            int edgeColumn=-1;
            bool complete=true;
            for (int col=0;col<n;col++)
            {
                // Interior columns are independent of the two adjacent
                // bearings. All omitted columns are checked in the final pass.
                int a=X(col)+1,b=X(col+1)-1;
                char found='\0', near='\0';
                bool ambiguous=false;
                for (char c=' '; c<='~'; c++)
                {
                    if (!rulers.TryGetValue(c,out var pixels))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!raster.Reserve(width)) return null;
                        Render(new string(c,count),x0,y0);
                        rulers[c]=pixels=raster.Read(canvas,width,c);
                    }
                    bool matches=true, different=false;
                    for (int y=0;matches && y<Cell;y++)
                    for (int x=a;x<b;x++)
                    {
                        byte predicted=pixels[y*width+Pad+x], actual=At(x0+x,y-Pad+y0);
                        if (predicted==actual) continue;
                        if (!allowEdge || different || edgeColumn>=0 ||
                            !char.IsAsciiLetter(c) || c is 'l' or 'I' ||
                            actual==run.Pen || predicted==run.Pen || !SameInk(predicted,actual,run))
                        { matches=false; break; }
                        different=true;
                    }
                    if (!matches) continue;
                    if (different)
                    {
                        if (near!='\0') ambiguous=true;
                        near=c;
                        continue;
                    }
                    if (found!='\0') { complete=false; break; }
                    found=c;
                }
                if (!complete) break;
                if (found=='\0' && !ambiguous && near!='\0')
                { found=near; edgeColumn=col; }
                if (found=='\0') { complete=false; break; }
                chars[col]=found;
            }
            if (!complete || (!sharedX.HasValue && chars[0]==' ') || chars[^1]==' ') continue;
            string value = new(chars);
            if (!raster.Reserve(width)) return null;
            Render(value,x0,y0);
            var proof=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
            var area=Bounds(proof,width,0,width,run.Paper);
            if (area.Size!=run.Area.Size || area.X!=Pad-x0 || area.Y!=Pad-y0) continue;
            bool rounded=false;
            for (int y=0;complete && y<run.H;y++)
            for (int x=0;x<run.W;x++)
            {
                byte predicted=proof[4*((area.Y+y)*width+area.X+x)+1],actual=At(x,y);
                if (predicted==actual) continue;
                if (!allowEdge || rounded || y==0 || y==run.H-1 ||
                    actual==run.Pen || predicted==run.Pen || !SameInk(predicted,actual,run))
                { complete=false; break; }
                int col=(int)Math.Floor((x-x0-horizontal)/atlas.Space);
                if ((uint)col>=value.Length || edgeColumn>=0 && col!=edgeColumn ||
                    !char.IsAsciiLetter(value[col]) || value[col] is 'I' or 'l' ||
                    x-x0<=X(col) || x-x0>=X(col+1)-1)
                { complete=false; break; }
                var shades=run.Ink.Distinct().Order().ToArray();
                int expected=Array.IndexOf(shades,predicted);
                // The disputed sample cannot introduce a new level into
                // its own palette. Require an independent second pixel of
                // the same shade elsewhere in the source row.
                if (shades.Length is <9 or >17 || expected<0 ||
                    run.Ink.AsSpan().Count(actual)<2 ||
                    Math.Abs(expected-Array.IndexOf(shades,actual))!=1)
                { complete=false; break; }
                rounded=true;
            }
            if (!complete) continue;
            if (rounded || edgeColumn>=0)
            {
                var matches=corroboration!.Lines.Where(l=>l.Bounds.IntersectsWith(run.Area)).Take(2).ToArray();
                if (matches.Length!=1 || !matches[0].ExcludedGraphicBounds.IsEmpty ||
                    !matches[0].RecognitionClipBounds.IsEmpty ||
                    corroboration.ProtectedGraphics.Any(r=>r.IntersectsWith(run.Area))) continue;
                string candidate=value.TrimStart();
                if (candidate.Length<8 || candidate!=matches[0].Text &&
                    candidate.Replace("\"","")!=matches[0].Text) continue;
                needsEdge=true;
            }
            if (best!=null && best!=value) return null;
            best=value;
        }
        if (best!=null && needsEdge) usedEdge?.Invoke();
        return best;
    }
}
