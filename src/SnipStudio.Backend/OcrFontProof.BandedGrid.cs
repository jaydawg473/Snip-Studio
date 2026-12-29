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
    internal static bool TryVerifyPanel(TextRecognitionResult result, Bitmap source, CancellationToken token,
        WinUI.Backend.OcrMonospace.GreenPlane? plane = null)
    {
        if (!result.Available || result.IsCodeLayout || result.Lines.Count is < 3 or > 160) return false;
        try
        {
            if (TryReadBandedGrid(result, source, token, requireUnique:true)) return true;
            return TryReadMonoRows(result, source, token, plane);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }
    }

    // A list can have alternating backgrounds but dividers only in the
    // heading. Confirm the full grid before using a divider below it.
    private static bool TryReadBandedGrid(TextRecognitionResult result, Bitmap source, CancellationToken token,
        bool requireUnique=false)
    {
        int width=source.Width, height=source.Height;
        if (width<220 || height<80 || width>2800 || height>1800 || result.Lines.Count<10 ||
            result.IsCodeLayout || Math.Abs(result.TextAngle ?? 0)>1 ||
            result.Lines.Any(l=>l.Words.Any(w=>w.Footprint!=null))) return false;
        var pixels=TextRecognition.ReadPixels(source);
        if (!requireUnique && TryReadNativeCells(result, source, pixels, token)) return true;
        if(TryReadAlignedRows(result,source,pixels,token)) return true;
        if(TryReadRuledGrid(result,source,pixels,token,requireUnique)) return true;
        byte Shade(int x,int y) => pixels[(y*width+x)*4+1];
        int[] counts=new int[256];
        var bands=new List<(int Top,int Bottom,int Color)>();
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(counts);
            int color=0;
            for(int x=0;x<width;x++)
            {
                byte v=Shade(x,y);
                if (++counts[v]>counts[color]) color=v;
            }
            if(counts[color]<width/2) return false;
            if(bands.Count>0 && bands[^1].Color==color) bands[^1]=(bands[^1].Top,y+1,color);
            else bands.Add((y,y+1,color));
        }
        bands.RemoveAll(b=>b.Bottom-b.Top<=4);
        // An inset list may start with a few rows of header colour above
        // every divider. Trim only flat margins and only when multiple
        // independent rules start on that same scanline.
        if(bands.Count>=4)
        {
            var first=bands[0];
            int start=first.Top;
            while(start<first.Top+10 && start<first.Bottom-14 &&
                Enumerable.Range(0,width).All(x=>Shade(x,start)==first.Color)) start++;
            if(start>first.Top+1 && start<first.Bottom-14)
            {
                int rules=0;
                for(int x=1;x<width-1;x++)
                    if(Shade(x,start)!=first.Color && Shade(x-1,start)==first.Color &&
                        Enumerable.Range(start,first.Bottom-start).All(y=>Shade(x,y)==Shade(x,start))) rules++;
                if(rules>=2) bands[0]=(start,first.Bottom,first.Color);
            }
            var tail=bands[^1];
            if(tail.Bottom-tail.Top<=10 && tail.Top>bands[^2].Bottom-1 &&
                Enumerable.Range(tail.Top,tail.Bottom-tail.Top).All(y=>
                    Enumerable.Range(0,width).All(x=>Shade(x,y)==tail.Color)))
                bands.RemoveAt(bands.Count-1);
        }
        // A single selection splits an otherwise uniform list into two
        // runs. Use its height as the pitch only when the visible runs
        // are whole multiples of it (allow a device-pixel rounding error).
        bool selected=false;
        if(bands.Count==4 && bands[1].Color==bands[3].Color &&
            bands[1].Bottom==bands[2].Top && bands[2].Bottom==bands[3].Top)
        {
            int step=bands[2].Bottom-bands[2].Top;
            var split=new List<(int Top,int Bottom,int Color)>{bands[0]};
            if(step is >=16 and <=64)
            {
                foreach(var run in bands.Skip(1))
                {
                    int span=run.Bottom-run.Top;
                    int count=(int)Math.Round((double)span/step);
                    if(count is <1 or >60 || Math.Abs(span-count*step)>count) { split.Clear();break; }
                    for(int i=0;i<count;i++)
                        split.Add((run.Top+i*span/count,run.Top+(i+1)*span/count,run.Color));
                }
                if(split.Count>4) { bands=split; selected=true; }
            }
        }
        // Details lists may have only a heading and a single selected
        // row. Derive the pitch from a repeated vertical band of ink in
        // the body. Require clear margins, a complete final row and header
        // separators. Empty space alone cannot establish a row.
        bool uniform=bands.Count is 2 or 3 && bands[^1].Bottom-bands[^1].Top>=80;
        if(uniform)
        {
            var body=bands[^1];
            int top=body.Top, h=body.Bottom-top;
            var rows=new List<(int Start,int End)>();
            for(int y=top;y<body.Bottom;y++)
            {
                token.ThrowIfCancellationRequested();
                int n=0;
                for(int x=width/5;x<width;x++) if(Shade(x,y)!=body.Color) n++;
                if(n<3) continue;
                if(rows.Count>0 && y-rows[^1].End<=1) rows[^1]=(rows[^1].Start,y+1);
                else rows.Add((y,y+1));
            }
            if(rows.Count is <4 or >60 || h%rows.Count!=0) return false;
            int step=h/rows.Count;
            if(step is <16 or >64) return false;
            bands.RemoveAt(bands.Count-1);
            for(int i=0;i<rows.Count;i++)
            {
                int y=top+i*step;
                if(rows[i].Start<y+2 || rows[i].End>y+step-2 ||
                    Math.Abs(rows[i].Start+rows[i].End-2*y-step)>step/3) return false;
                bands.Add((y,y+step,body.Color));
            }
        }
        if(bands.Count is <4 or >64 || bands[0].Top>10 || height-bands[^1].Bottom>12) return false;
        if(bands[0].Top>4)
            for(int y=0;y<bands[0].Top;y++)
                for(int x=1;x<width;x++) if(Shade(x,y)!=Shade(0,y)) return false;
        // Beyond the normal border allowance require a uniform margin.
        if(height-bands[^1].Bottom>4)
            for(int y=bands[^1].Bottom+1;y<height;y++)
                for(int x=1;x<width;x++)
                    if(Shade(x,y)!=Shade(0,y)) return false;
        var head=bands[0];
        int pitch=bands[1].Bottom-bands[1].Top;
        if(pitch is <16 or >64 || Math.Abs(head.Bottom-head.Top-pitch)>Math.Max(6,(pitch+3)/4) ||
            bands.Skip(1).Any(b=>Math.Abs(b.Bottom-b.Top-pitch)>3)) return false;
        if(TryReadMonoGrid(result,source,pixels,bands,token)) return true;
        // A scrollbar spans the header too. Treat it as separate chrome
        // only when its track, gutter and a single rectangular thumb are
        // all accounted for, without clipping any native text.
        int tableRight=width;
        while(tableRight>width-32 && Shade(tableRight-1,head.Top+1)!=head.Color) tableRight--;
        if(width-tableRight is <5 or >=32 ||
            result.Lines.Any(l=>l.Bounds.Right>tableRight) ||
            !IsGridScrollbar(pixels,width,tableRight,head.Top,bands[^1].Bottom,token)) tableRight=width;
        var edges=new List<int>{-1};
        for(int x=0;x<tableRight;x++)
        {
            byte color=Shade(x,head.Top+1);
            if(color==head.Color || Shade(x,head.Bottom-2)!=color) continue;
            if(!Enumerable.Range(head.Top+1,head.Bottom-head.Top-2).All(y=>Shade(x,y)==color)) continue;
            if(x==edges[^1]+1) edges[^1]=x;
            else edges.Add(x);
        }
        // Borderless lists can mix proportional labels with monospaced
        // timestamps. Infer gutters only from whitespace shared by every
        // row. Each column must still have a header and fully verified ink.
        bool borderless=edges.Count==1 && bands.Count>=5 && tableRight==width;
        if((uniform || selected) && borderless) return false;
        if(borderless)
        {
            int blank=0;
            bool seen=false;
            for(int x=0;x<width;x++)
            {
                if((x&63)==0) token.ThrowIfCancellationRequested();
                bool ink=false;
                foreach(var b in bands)
                {
                    for(int y=b.Top;y<b.Bottom;y++)
                        if(Shade(x,y)!=b.Color) { ink=true; break; }
                    if(ink) break;
                }
                if(!ink) { blank++; continue; }
                if(seen && blank>=Math.Max(24,pitch)) edges.Add(x-blank/2);
                seen=true;
                blank=0;
            }
        }
        if(tableRight-edges[^1]>4) edges.Add(tableRight);
        if(edges.Count is <4 or >17 || (edges.Count-1)*bands.Count>240 ||
            edges.Zip(edges.Skip(1),(x,y)=>y-x).Any(size=>size is <24 or >900)) return false;
        var grid=new OcrGridRecovery.Grid(edges.ToArray(),bands.Select(b=>b.Top-1).Append(height).ToArray());
        var cells=new List<Strip>();
        var icons=new List<Rectangle>();
        // A small status dot is not a character. Require a single solid
        // colour, contiguous runs narrowing towards both ends, a clear
        // gutter and the same footprint on every data row.
        Rectangle StatusDot(Rectangle box,int first,int last,int paper)
        {
            int size=last-first;
            if(size is <6 or >18 || last+4>=box.Right || bands.Count<5) return Rectangle.Empty;
            int top=box.Bottom,bottom=-1,ink=0,colour=0;
            var spans=new List<int>();
            for(int y=box.Top;y<box.Bottom;y++)
            {
                int n=0,prev=-1;
                for(int x=first;x<last+4;x++)
                {
                    if(Shade(x,y)==paper) continue;
                    if(x>=last || n>0 && x!=prev+1) return Rectangle.Empty;
                    int i=(y*width+x)*4;
                    int rgb=pixels[i]+(pixels[i+1]<<8)+(pixels[i+2]<<16);
                    if(pixels[i+3]!=255 || ink>0 && rgb!=colour ||
                        Math.Abs(pixels[i]-pixels[i+2])<48) return Rectangle.Empty;
                    colour=rgb;
                    n++;
                    ink++;
                    prev=x;
                }
                if(n==0) continue;
                if(bottom>=0 && y!=bottom) return Rectangle.Empty;
                top=Math.Min(top,y);
                bottom=y+1;
                spans.Add(n);
            }
            if(Math.Abs(spans.Count-size)>1 || Math.Abs(top+bottom-box.Top-box.Bottom)>4 ||
                spans[0]>=size || spans[^1]>=size || spans.Max()!=size ||
                ink*3<size*spans.Count*2 || !spans.SequenceEqual(spans.AsEnumerable().Reverse()))
                return Rectangle.Empty;
            var dot=Rectangle.FromLTRB(first,top,last,bottom);
            return result.Lines.Any(l=>l.Bounds.IntersectsWith(dot)) ? Rectangle.Empty : dot;
        }
        var ornaments=new GridOrnaments(pixels,width);
        var badges=new Dictionary<int,List<Rectangle>>();
        for(int row=0;row<bands.Count;row++)
        for(int col=0;col<edges.Count-1;col++)
        {
            token.ThrowIfCancellationRequested();
            var b=bands[row];
            int left=edges[col]+1, right=edges[col+1];
            // A conditional fill (for example an overdue quantity) can
            // differ from the band. It must not suppress recovery of
            // unrelated, unrecognized cells in the rest of the table.
            // Require a ruled body cell with native text, a uniform RGB
            // perimeter and the same full raster proof as every peer.
            int paper=b.Color;
            if(row>0 && col>0 && !borderless && Shade((left+right)/2,b.Top+1)!=paper)
            {
                int color=BitConverter.ToInt32(pixels,4*((b.Top+1)*width+(left+right)/2));
                bool IsPaper(int x,int y)=>BitConverter.ToInt32(pixels,4*(y*width+x))==color;
                while(left<right && !IsPaper(left,b.Top+1)) left++;
                while(right>left && !IsPaper(right-1,b.Top+1)) right--;
                if(right-left<12 || !result.Lines.Any(l=>l.Bounds.Left>=left && l.Bounds.Right<=right &&
                    l.Bounds.Top>b.Top && l.Bounds.Bottom<b.Bottom)) return false;
                for(int x=left;x<right;x++)
                    if(!IsPaper(x,b.Top+1) || !IsPaper(x,b.Bottom-2)) return false;
                for(int y=b.Top+1;y<b.Bottom-1;y++)
                    if(!IsPaper(left,y) || !IsPaper(right-1,y)) return false;
                paper=Shade(left,b.Top+1);
            }
            while(left<right && Shade(left,b.Top+1)!=paper) left++;
            while(right>left && Shade(right-1,b.Top+1)!=paper) right--;
            if(left>edges[col]+4 || right<edges[col+1]-3) return false;
            var box=Rectangle.FromLTRB(left,b.Top+1,right,b.Bottom-1);
            if(!borderless) box=ornaments.Trim(box,row);
            var badge=!borderless && row>0 && bands.Count>=5 ?
                LeadingGridBadge(pixels,width,box,result,col==0) : Rectangle.Empty;
            if(!badge.IsEmpty)
            {
                if(!badges.TryGetValue(col,out var column)) badges.Add(col,column=new List<Rectangle>());
                if(column.Count>0 && (column[0].Left!=badge.Left || column[0].Size!=badge.Size)) return false;
                column.Add(badge);
                box=Rectangle.FromLTRB(badge.Right+1,box.Top,box.Right,box.Bottom);
            }
            else if(!borderless && row>0 && col==0 && box.Width>64)
            {
                // In Windows details lists, verify the icon and its entire
                // margin before separating the first text cell.
                int first=left;
                int inset=Math.Max(14,box.Height/2);
                while(first<left+inset && Enumerable.Range(box.Top,box.Height).All(y=>Shade(first,y)==b.Color)) first++;
                if(first<left+inset)
                {
                    int last=first;
                    while(last<left+48 && Enumerable.Range(box.Top,box.Height).Any(y=>Shade(last,y)!=b.Color)) last++;
                    int side=last-first;
                    var dot=StatusDot(box,first,last,b.Color);
                    if(!dot.IsEmpty)
                    {
                        // If native OCR skipped a row's label, its dot may
                        // pass the raster test but not LeadingGridBadge.
                        // Count the two proofs in the same column. Every
                        // row must still have the same badge footprint and
                        // the text beside it must be independently decoded.
                        if(!badges.TryGetValue(col,out var dots)) badges.Add(col,dots=new List<Rectangle>());
                        if(dots.Count>0 && (dots[0].Left!=dot.Left || dots[0].Size!=dot.Size)) return false;
                        dots.Add(dot);
                        badge=dot;
                        box=Rectangle.FromLTRB(dot.Right+1,box.Top,box.Right,box.Bottom);
                    }
                    else if(side>=12 && side<=box.Height-2)
                    {
                        var icon=new Rectangle(first,box.Top+(box.Height-side)/2,side,side);
                        // Transparent icon margins can make the apparent ink
                        // narrower than the icon. Only restore them on exact
                        // agreement with a Windows icon and its surroundings.
                        Rectangle stock=MatchListGraphic(source,box,icon,icons.FirstOrDefault(),token);
                        if(!stock.IsEmpty) icon=stock;
                        if(!stock.IsEmpty || (uniform || selected) && IsListIcon(icon))
                        {
                            icons.Add(icon);
                            box=Rectangle.FromLTRB(icon.Right+1,box.Top,box.Right,box.Bottom);
                        }
                    }
                }
            }
            var existing=result.Lines.Where(l=>box.IntersectsWith(Rectangle.Round(l.Bounds)))
                .OrderBy(l=>l.Bounds.Left).Select(l=>!badge.IsEmpty && l.Words.Count>1 &&
                    badge.IntersectsWith(Rectangle.Round(l.Words[0].Bounds))
                    ? string.Join(" ",l.Words.Skip(1).Select(w=>w.Text)) : l.Text);
            var line=new TextLineRegion { Text=string.Join(" ",existing),RecognitionClipBounds=box };
            if(!badge.IsEmpty) line.ExcludedGraphicBounds=badge;
            if(Crop(source,line,box) is { } strip) cells.Add(strip);
            else
            {
                if(row==0 || !badge.IsEmpty) return false;
                if(selected && col==0) return false;
                int first = 4*(box.Top*width+left);
                for(int y=box.Top;y<box.Bottom;y++)
                for(int x=left;x<right;x++)
                {
                    int i = 4*(y*width+x);
                    if(pixels[i+3]!=255 || pixels[i]!=pixels[first] || pixels[i+1]!=paper ||
                        pixels[i+2]!=pixels[first+2]) return false;
                }
            }
        }
        if(cells.Count<bands.Count*2) return false;
        if(badges.Values.Any(column=>column.Count!=bands.Count-1)) return false;
        // Only accept a repeated column of isolated, multicolour images.
        // Preserve all graphics as protected regions, never editable ink.
        bool IsListIcon(Rectangle icon)
        {
            if(!result.Lines.Any(l=>l.Bounds.Left>icon.Right && l.Bounds.Left<edges[1] &&
                l.Bounds.Top<icon.Bottom && l.Bounds.Bottom>icon.Top) ||
                result.Lines.Any(l=>l.Bounds.IntersectsWith(icon))) return false;
            int colored=0;
            for(int y=icon.Top;y<icon.Bottom;y++)
            for(int x=icon.Left;x<icon.Right;x++)
            {
                int i=4*(y*width+x);
                if(Math.Abs(pixels[i]-pixels[i+2])>=64) colored++;
            }
            return colored*8>=icon.Width*icon.Height;
        }
        if(icons.Count>0 && (icons.Count!=bands.Count-1 ||
            icons.Any(r=>r.Left!=icons[0].Left || r.Size!=icons[0].Size))) return false;
        if (!borderless && badges.Count == 0 && icons.Count == 0 &&
            TryReadTerminalTable(result, source, pixels, grid, cells, token)) return true;
        using var canvas=new Bitmap(928,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=(StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces;
        var budget=new WorkBudget();
        var labels=new HashSet<RectangleF>();
        bool retainedAmbiguity=false;
        TextLineRegion? tiedKey=null;
        int Group(Strip cell) => cell.Area.Top<head.Bottom ? -1 :
            borderless ? edges.FindIndex(x=>x>cell.Area.Left) : 0;
        foreach(var group in cells.GroupBy(Group))
        {
            var samples=group.Where(c=>c.Row.Text.Length>=3).Take(5).ToArray();
            if(samples.Length==0 && !borderless) return false;
            using var face=samples.Length==0 ? null : IdentifyBandedFont(samples,canvas,g,token);
            if(face==null)
            {
                var rows=group.ToList();
                List<TextLineRegion>? decoded=null;
                if(group.Key>=0 && rows.Count>=6 && rows.Select(s=>(s.Paper,s.Pen)).Distinct().Take(17).Count()<=16)
                {
                    var raster=new MonoRaster(width+64);
                    decoded=ScaledEditor(rows,fmt,raster,token,independentCells:true);
                    // A dark status grid can contain only short readings, with
                    // no long line to establish the editor's character pitch.
                    // Repeated badges establish the rows. Require the mono
                    // grid proof across every occupied body cell, including
                    // those with no native text. The proportional header was
                    // already processed as its own group.
                    if(decoded==null && !borderless && badges.Count>0 && rows.All(s=>s.W<100 &&
                        s.Paper<128 && s.Pen>s.Paper))
                        decoded=ReadMonoGridCells(rows,0,fmt,raster,token);
                }
                if(decoded!=null)
                {
                    for(int i=0;i<rows.Count;i++)
                    {
                        rows[i].Row.Text=decoded[i].Text;
                        rows[i].Row.Bounds=decoded[i].Bounds;
                        rows[i].Row.Words.AddRange(decoded[i].Words);
                    }
                }
                else
                {
                    if (samples.Length == 0) return false;
                    bool scaled = bands.Skip(1).Select(b => b.Bottom - b.Top).Distinct().Skip(1).Any();
                    if (!ReadProportionalCells(rows.ToArray(), samples, canvas, g, fmt, budget, token, scaledGrid: scaled) &&
                        (requireUnique || borderless || !ReadUnhintedCells(rows, result, source, canvas, g, fmt, token)))
                        return false;
                }
                continue;
            }
            var maps=new Dictionary<(byte,byte),Atlas>();
            int Pair(char a,char b) => CellWidth(g,string.Concat(a,b),face)-
                CellWidth(g,a.ToString(),face)-CellWidth(g,b.ToString(),face);
            foreach(var cell in group)
            {
                token.ThrowIfCancellationRequested();
                foreach(var s in Tones(cell,TextRenderingHint.ClearTypeGridFit))
                {
                    bool Matches(string text) => CellMatches(s,text,face,canvas,g);
                    string? text=s.Row.Text;
                    if(text.Length==0 || !Matches(text) && !MatchesClippedLabel(s,text,face,canvas,g))
                    {
                        if(!maps.TryGetValue((s.Paper,s.Pen),out var atlas))
                        {
                            if(maps.Count>=20) return false;
                            using var pen=new SolidBrush(Gray(s.Pen));
                            atlas=MakeAtlas(face,TextRenderingHint.SystemDefault,s.Paper,pen,fmt,true);
                            maps.Add((s.Paper,s.Pen),atlas);
                        }
                        string? firstMatch=null;
                        bool stemTie=false;
                        text=Decode(s,atlas,value=>
                        {
                            if(!Matches(value) || atlas.IdenticalStems && !KeepsIdenticalLetters(value,s.Row.Text))
                                return false;
                            firstMatch ??= value;
                            stemTie=atlas.IdenticalStems && firstMatch!=value &&
                                firstMatch.Replace('l','I')==value.Replace('l','I');
                            return true;
                        },budget,token,Pair);
                        // A capital I and lowercase l can have identical pixels.
                        // Never skip the second OCR pass on a tie. Afterwards
                        // retain the single aligned native token, without
                        // choosing a spelling or losing unrelated cells.
                        if(text==null && !requireUnique && !retainedAmbiguity && stemTie &&
                            group.Key>=0 && firstMatch!=null && firstMatch.Length==s.Row.Text.Length &&
                            firstMatch.Zip(s.Row.Text).All(p=>p.First==p.Second ||
                                p.First is 'I' or 'l' && p.Second is 'I' or 'l' or '1') &&
                            result.Lines.Any(l=>l.Text==s.Row.Text && l.Words.Count==1 &&
                                Math.Abs(l.Bounds.Left-s.Area.Left)<=1 && Math.Abs(l.Bounds.Right-s.Area.Right)<=1 &&
                                Math.Abs(l.Bounds.Top-s.Area.Top)<=1 && Math.Abs(l.Bounds.Bottom-s.Area.Bottom)<=1))
                        {
                            retainedAmbiguity=true;
                            text=s.Row.Text;
                            // Only consider a leading digit when the digit itself failed
                            // the full-cell proof above. Both letter readings must match
                            // in RGB, not just the green channel used for glyph search.
                            if (text.Length is >= 2 and <= 12 && text[0]=='1' &&
                                text.Skip(1).All(char.IsAsciiDigit) && s.Area.Left>=2 &&
                                VerifyCellColors(source,s,"I"+text[1..],face,canvas,g) &&
                                VerifyCellColors(source,s,"l"+text[1..],face,canvas,g) &&
                                !VerifyCellColors(source,s,text,face,canvas,g))
                                tiedKey=s.Row;
                        }
                    }
                    if(text==null || Words(s,text,face,g,fmt,true) is not {Count:>0} words) continue;
                    s.Row.Text=text;
                    s.Row.Bounds=s.Area;
                    s.Row.Words.AddRange(words);
                    // ClearType decimal digits can be classified as an
                    // icon before the following field. Verify the entire
                    // signed amount in RGB, including the decimal point.
                    if(group.Key>=0 && s.Area.Left>=2 &&
                        System.Text.RegularExpressions.Regex.IsMatch(text,@"\A-?[$£€¥][0-9][0-9,]*\.[0-9]{2}\z"))
                        foreach(var mark in result.ProtectedGraphics)
                            if(((RectangleF)s.Area).Contains(mark) && mark.Right==s.Area.Right &&
                                mark.Width<=s.W*.6 && mark.Height>=s.H*.7 &&
                                VerifyCellColors(source,s,text,face,canvas,g)) labels.Add(mark);
                    // A short heading can be misclassified as the icon of
                    // the next heading. Require native agreement, a matching
                    // rectangle and an exact full-colour raster before release.
                    if(group.Key<0 && s.Area.Left>=2 && text.Length>=2 && text.All(char.IsLetter) &&
                        result.Lines.Any(l=>l.Text==text && l.Bounds.IntersectsWith(s.Area)))
                        foreach(var mark in result.ProtectedGraphics)
                            if(((RectangleF)s.Area).Contains(mark) && s.Area.Width-mark.Width<=2 &&
                                s.Area.Height==mark.Height && VerifyCellColors(source,s,text,face,canvas,g))
                                labels.Add(mark);
                    break;
                }
                if(cell.Row.Words.Count==0 || budget.Exhausted) return false;
            }
        }
        var lines=cells.Select(c=>c.Row).ToArray();
        if(!ornaments.Bind(lines,result,labels)) return false;
        // A stock information icon can be recognized as an isolated O.
        // Account for those pixels only when the actual icon, including
        // the transparent border, was reproduced and stays protected.
        foreach(var icon in icons)
        {
            var first=lines.FirstOrDefault(l=>l.Bounds.Top<icon.Bottom && l.Bounds.Bottom>icon.Top &&
                l.Bounds.Left>icon.Right && l.Bounds.Left<edges[1]);
            if(first!=null && IsSystemDialogIcon(source,icon)) first.ExcludedGraphicBounds=icon;
        }
        bool Divider(RectangleF word)
        {
            if (borderless || word.Width>3 || word.Height<10) return false;
            int x=(int)Math.Round(word.Left+word.Width/2);
            int y=(int)(word.Top+word.Height/2);
            if(x<=0 || x>=width-1 || y<=0 || y>=height-1) return false;
            var b=bands.FirstOrDefault(b=>b.Top<y && b.Bottom>y);
            return b.Bottom>0 && edges.Any(edge=>edge>0 && edge<width && Math.Abs(edge-x)<=1 &&
                Shade(edge,y)!=b.Color &&
                Enumerable.Range(b.Top,b.Bottom-b.Top).All(j=>Shade(edge,j)==Shade(edge,y)));
        }
        // The provider sometimes labels the right-aligned quantity beside a
        // part number as its icon. Require both a separate native numeric
        // read and a proven cell, with the same extent to one pixel.
        bool ConfirmedNumber(RectangleF mark)
        {
            if(borderless || mark.Top<head.Bottom || !edges.Any(x=>x>mark.Right && x<tableRight-1)) return false;
            // An icon detector can claim just the right-hand end of a
            // number (especially percentages and grouped quantities).
            // The complete cell has already passed independent raster
            // verification. Also require a native read of that exact token,
            // the same physical column in other rows and an enclosed mark.
            bool Quantity(TextLineRegion line) =>
                System.Text.RegularExpressions.Regex.IsMatch(line.Text,
                    @"\A[+-]?[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?%?\z",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            foreach(var line in lines)
            {
                var box=line.Bounds;
                if(mark.Left<=box.Left || mark.Right!=box.Right ||
                    mark.Top<box.Top || mark.Bottom>box.Bottom ||
                    mark.Height<box.Height*.7f || !Quantity(line)) continue;
                var clip=line.RecognitionClipBounds;
                if(!result.Lines.Any(l=>l.Text==line.Text &&
                    Math.Abs(l.Bounds.Left-box.Left)<=2 && Math.Abs(l.Bounds.Right-box.Right)<=2 &&
                    Math.Abs(l.Bounds.Top-box.Top)<=2 && Math.Abs(l.Bounds.Bottom-box.Bottom)<=2 &&
                    clip.Contains(Rectangle.Round(l.Bounds)))) continue;
                if(lines.Count(other=>other.RecognitionClipBounds.Left==clip.Left &&
                    other.RecognitionClipBounds.Right==clip.Right &&
                    Math.Abs(other.Bounds.Right-box.Right)<=3 && Quantity(other))>=3)
                    return true;
            }
            bool Same(RectangleF b) => mark.Left-b.Left is >=-1 and <=3 && Math.Abs(b.Right-mark.Right)<=1 &&
                Math.Abs(b.Top-mark.Top)<=1 && Math.Abs(b.Bottom-mark.Bottom)<=1;
            var cell=lines.FirstOrDefault(r=>Same(r.Bounds));
            if(cell==null)
            {
                // A trailing decimal fraction may be tagged as a picture
                // beside the next column. Require a repeated currency column,
                // an exact shared right edge, and an independently decoded
                // amount with two fractional digits.
                bool Amount(TextLineRegion r) => r.Text.Length>=5 && "$£€¥".Contains(r.Text[0]) &&
                    r.Text[^3]=='.' && r.Text[^2..].All(char.IsAsciiDigit) &&
                    r.Text[1..^3].All(ch=>char.IsAsciiDigit(ch) || ch==',');
                var amounts=lines.Where(r=>Amount(r) && Math.Abs(r.Bounds.Right-mark.Right)<=1).ToArray();
                if(amounts.Length>=3 && amounts.Any(r=>mark.Left>r.Bounds.Left &&
                    mark.Top>=r.Bounds.Top-1 && mark.Bottom<=r.Bounds.Bottom+1 &&
                    mark.Width<=r.Bounds.Width*.65 && mark.Height>=r.Bounds.Height*.7 &&
                    result.Lines.Any(l=>l.Bounds.IntersectsWith(mark) &&
                        (l.Text.Any(char.IsAsciiDigit) || l.Text.EndsWith(".oo",StringComparison.OrdinalIgnoreCase)))))
                    return true;
                // An isolated hour was sometimes tagged as a leading icon.
                // Only reclaim its exact width in a fully decoded column
                // containing repeated, consistently aligned timestamps.
                var clocks=lines.Where(r=>Math.Abs(r.Bounds.Left-mark.Left)<=1 &&
                    TimeSpan.TryParseExact(r.Text,@"hh\:mm\:ss\.fff",
                        System.Globalization.CultureInfo.InvariantCulture,out _)).ToArray();
                return clocks.Length>=3 && clocks.Any(r=>r.Bounds.Top==mark.Top &&
                    r.Bounds.Bottom==mark.Bottom && Math.Abs(r.Bounds.Width/6-mark.Width)<=1 &&
                    result.Lines.Any(l=>l.Bounds.IntersectsWith(mark) &&
                        l.Text.StartsWith(r.Text[..2],StringComparison.Ordinal)));
            }
            if(cell.Text.Length==0 || !cell.Text.All(char.IsAsciiDigit)) return false;
            if(result.Lines.Any(l=>l.Bounds.IntersectsWith(mark) &&
                (l.Text==cell.Text || cell.Text=="0" && l.Text is "o" or "O") &&
                cell.RecognitionClipBounds.Contains(Rectangle.Round(l.Bounds)))) return true;
            // Some icon annotations entirely suppress the native token.
            // Only reclaim a whole, independently rendered multi-digit
            // value in an otherwise corroborated right-aligned column.
            if(cell.Text.Length<2 || Math.Abs(cell.Bounds.Left-mark.Left)>1 ||
                result.Lines.Any(l=>l.Bounds.IntersectsWith(mark))) return false;
            var column=lines.Where(l=>l.Bounds.Top>=head.Bottom &&
                l.RecognitionClipBounds.Left==cell.RecognitionClipBounds.Left &&
                l.RecognitionClipBounds.Right==cell.RecognitionClipBounds.Right).ToArray();
            return column.Length>=5 && column.All(l=>l.Text.Length>=2 && l.Text.All(char.IsAsciiDigit) &&
                Math.Abs(l.Bounds.Right-cell.Bounds.Right)<=3) &&
                column.Count(l=>result.Lines.Any(n=>n.Text==l.Text && n.Bounds.IntersectsWith(l.Bounds) &&
                    l.RecognitionClipBounds.Contains(Rectangle.Round(n.Bounds))))>=column.Length-1;
        }
        var numbers=result.ProtectedGraphics.Where(ConfirmedNumber).ToHashSet();
        numbers.UnionWith(labels);
        if(!CoversOriginal(result,lines,Divider,numbers)) return false;
        token.ThrowIfCancellationRequested();
        bool usedInitial=false;
        if (tiedKey!=null && RepeatedGridInitial(grid,lines,tiedKey) is { } resolved)
        {
            tiedKey.Text=tiedKey.Words[0].Text=resolved;
            usedInitial=true;
        }
        result.ProtectedGraphics.RemoveAll(numbers.Contains);
        ornaments.Protect(result);
        foreach(var badge in badges.Values.SelectMany(column=>column))
            if(!result.ProtectedGraphics.Contains(badge)) result.ProtectedGraphics.Add(badge);
        foreach(var icon in icons)
            if(!result.ProtectedGraphics.Contains(icon)) result.ProtectedGraphics.Add(icon);
        result.Lines.Clear();
        result.Lines.AddRange(lines);
        result.DetectedGrid=grid;
        if(usedInitial)
            result.Message+=" One ambiguous initial was inferred from the adjacent column. Check the original image.";
        else if(retainedAmbiguity)
            result.Message+=" One table cell has indistinguishable letter shapes. Check the original image.";
        result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
        return true;
    }

    // Resolve a raster tie only after the full grid was verified. Each body
    // row must pair one uppercase initial with the same initial in the next
    // column. Never invent or modify the digits, including leading zeroes.
    internal static string? RepeatedGridInitial(OcrGridRecovery.Grid grid, TextLineRegion[] lines,
        TextLineRegion key)
    {
        var (column,row)=grid.Locate(key.Bounds);
        int count=grid.Y.Length-2; // exclude header
        if (count<5 || row<1 || column<0 || column+2>=grid.X.Length ||
            key.Words.Count!=1 || key.Words[0].Text!=key.Text ||
            key.Text.Length<2 || key.Text[0]!='1' || !key.Text.All(char.IsAsciiDigit)) return null;
        var pairs=new TextLineRegion?[count,2];
        foreach (var line in lines)
        {
            var (x,y)=grid.Locate(line.Bounds);
            int side=x-column;
            if (y<1 || side is <0 or >1) continue;
            if (y>count || pairs[y-1,side]!=null || !line.ExcludedGraphicBounds.IsEmpty) return null;
            pairs[y-1,side]=line;
        }
        var initials=new HashSet<char>();
        for (int i=0;i<count;i++)
        {
            var code=pairs[i,0];
            var title=pairs[i,1];
            if (code==null || title==null || title.Text.Length<2 ||
                !char.IsAsciiLetterUpper(title.Text[0]) || !char.IsAsciiLetter(title.Text[1])) return null;
            if (i==row-1)
            {
                if (code!=key || title.Text[0]!='I') return null;
                continue;
            }
            if (code.Text.Length<2 || code.Text[0]!=title.Text[0] ||
                !code.Text.Skip(1).All(char.IsAsciiDigit)) return null;
            initials.Add(code.Text[0]);
        }
        return initials.Count>=3 ? "I"+key.Text[1..] : null;
    }

    // A filled symbol beside a label can be antialiased, contain a cutout
    // or change color with status. Require an isolated saturated component,
    // a separate native label and the same footprint throughout its column.
    private static Rectangle LeadingGridBadge(byte[] pixels,int width,Rectangle box,TextRecognitionResult result,
        bool firstColumn)
    {
        if(box.Width<44 || box.Height<12) return Rectangle.Empty;
        int Pixel(int x,int y) => BitConverter.ToInt32(pixels,4*(y*width+x));
        int paper=Pixel(box.Left,box.Top);
        int first=-1, end=-1, top=box.Bottom,bottom=box.Top;
        int limit=Math.Min(box.Right,box.Left+Math.Min(56,box.Height+22));
        var colors=new Dictionary<int,int>();
        int solid=0;
        for(int x=box.Left;x<limit;x++)
        {
            bool empty=true;
            for(int y=box.Top;y<box.Bottom;y++)
            {
                int rgb=Pixel(x,y);
                if(rgb==paper) continue;
                if(end>=0) return Rectangle.Empty;
                if(first<0) first=x;
                empty=false;
                top=Math.Min(top,y);
                bottom=Math.Max(bottom,y+1);
                var color=Color.FromArgb(rgb);
                if(color.A!=255) return Rectangle.Empty;
                if(Math.Max(color.R,Math.Max(color.G,color.B))-Math.Min(color.R,Math.Min(color.G,color.B))<60)
                    continue;
                int count=colors.GetValueOrDefault(rgb)+1;
                colors[rgb]=count;
                solid=Math.Max(solid,count);
            }
            if(first<0 && x-box.Left>=box.Height/2) return Rectangle.Empty;
            if(first>=0 && empty && end<0) end=x;
            if(end>=0 && x-end>=3) break;
        }
        if(first<0 || end<0 || end+4>limit || end-first is <8 or >28 || bottom-top<8 ||
            Math.Abs(top+bottom-box.Top-box.Bottom)>5) return Rectangle.Empty;
        var badge=Rectangle.FromLTRB(first,top,end,bottom);
        // An envelope can become the first "letter" in the sender's name.
        // Verify the closed outline, two descending diagonals, clear lower
        // panel and separate label, including when the provider joined them.
        if(firstColumn && badge.Width>badge.Height && solid>0 &&
            result.Lines.SelectMany(l=>l.Words).Any(w=>w.Bounds.IntersectsWith(box) &&
                w.Bounds.Left>=end+3 && w.Bounds.Left<=end+box.Height && w.Text.Any(char.IsLetter)) &&
            result.Lines.SelectMany(l=>l.Words).Where(w=>w.Bounds.IntersectsWith(badge))
                .All(w=>w.Text.Length==1 && RectangleF.Inflate(badge,1,1).Contains(w.Bounds)))
        {
            var tile=new byte[badge.Width*badge.Height*4];
            for(int y=0;y<badge.Height;y++)
                Buffer.BlockCopy(pixels,((top+y)*width+first)*4,tile,y*badge.Width*4,badge.Width*4);
            if(HasEnvelopeBadge(badge,tile)) return badge;
        }
        if(!result.Lines.Any(l=>l.Bounds.IntersectsWith(box) && l.Bounds.Left>=end+3 &&
                l.Bounds.Left<=end+box.Height && l.Text.Any(char.IsLetter))) return Rectangle.Empty;
        var native=result.Lines.Where(l=>l.Bounds.IntersectsWith(badge)).ToArray();
        // Document badges have a narrow coloured tab, not a solid square.
        // Use the same outlined-page proof as file-list editing. Every data
        // row must still have the identical footprint and a verified label.
        if(firstColumn && badge.Height>badge.Width && solid>=badge.Width*3 && native.Length==0)
        {
            var tile=new byte[badge.Width*badge.Height*4];
            for(int y=0;y<badge.Height;y++)
                Buffer.BlockCopy(pixels,((top+y)*width+first)*4,tile,y*badge.Width*4,badge.Width*4);
            if(HasDocumentBadge(badge,tile)) return badge;
        }
        if(Math.Abs(badge.Width-badge.Height)>4 || solid*5<badge.Width*badge.Height*2)
            return Rectangle.Empty;
        if(native.Length!=0)
        {
            // A filled indicator can be reported as a standalone letter.
            // At fractional DPI the first and last scan lines need not be
            // symmetric. Require one solid colour, a filled centre and
            // contiguous, widening then narrowing spans. A printed O, a
            // numeral or a mark connected to a label is not a filled disc.
            if(native.Length!=1 || native[0].Text.Length!=1 || native[0].Words.Count!=1 ||
                !native[0].ExcludedGraphicBounds.IsEmpty || !native[0].RecognitionClipBounds.IsEmpty ||
                !RectangleF.Inflate(badge,1,1).Contains(native[0].Bounds) ||
                Math.Abs(badge.Width-badge.Height)>1 || solid*3<badge.Width*badge.Height*2 ||
                solid*10>badge.Width*badge.Height*9) return Rectangle.Empty;
            int ink=colors.MaxBy(c=>c.Value).Key;
            bool shrinking=false;
            int previous=0;
            for(int y=top;y<bottom;y++)
            {
                int a=first,b=end;
                while(a<b && Pixel(a,y)==paper) a++;
                while(b>a && Pixel(b-1,y)==paper) b--;
                int span=b-a;
                if(span==0 || Math.Abs(a+b-first-end)>2 ||
                    (y==top || y==bottom-1) && span*3>badge.Width*2 ||
                    y==top+badge.Height/2 && span<badge.Width-1 ||
                    shrinking && span>previous) return Rectangle.Empty;
                for(int x=a;x<b;x++) if(Pixel(x,y)!=ink) return Rectangle.Empty;
                if(span<previous) shrinking=true;
                previous=span;
            }
        }
        return badge;
    }

    private static bool IsGridScrollbar(byte[] pixels,int width,int left,int top,int bottom,CancellationToken token)
    {
        int ColorAt(int x,int y) => BitConverter.ToInt32(pixels,(y*width+x)*4);
        int gutter=ColorAt(left,top), start=left, end=width;
        while(start<end && ColorAt(start,top)==gutter) start++;
        while(end>start && ColorAt(end-1,top)==gutter) end--;
        if(end-start is <4 or >22) return false;
        int track=ColorAt(start,top), thumb=0;
        Rectangle grip=Rectangle.Empty;
        for(int y=top;y<bottom;y++)
        {
            token.ThrowIfCancellationRequested();
            int first=end,last=-1;
            for(int x=left;x<width;x++)
            {
                int pixel=ColorAt(x,y);
                if(x<start || x>=end)
                {
                    if(pixel!=gutter) return false;
                    continue;
                }
                if(pixel==track) continue;
                if(x==start || x==end-1 || last>=0 && x!=last+1) return false;
                if(grip.IsEmpty && last<0) thumb=pixel;
                if(pixel!=thumb) return false;
                first=Math.Min(first,x);
                last=x;
            }
            if(last<0) continue;
            if(!grip.IsEmpty && (grip.Left!=first || grip.Right!=last+1 || grip.Bottom!=y)) return false;
            grip=Rectangle.FromLTRB(first,grip.IsEmpty ? y : grip.Top,last+1,y+1);
        }
        return grip.Width>=2 && grip.Height>=Math.Max(12,grip.Width*2);
    }

    private static Rectangle MatchListGraphic(Bitmap source,Rectangle box,Rectangle ink,Rectangle first,
        CancellationToken token)
    {
        if(!first.IsEmpty)
        {
            if(ink.Left<first.Left || ink.Right>first.Right) return Rectangle.Empty;
            ink=new Rectangle(first.Left,box.Top+(box.Height-first.Height)/2,first.Width,first.Height);
        }
        foreach(int dy in new[]{0,1,-1,2,-2})
        {
            token.ThrowIfCancellationRequested();
            var candidate=ink;
            candidate.Offset(0,dy);
            if(box.Contains(candidate) && IsSystemDialogIcon(source,candidate)) return candidate;
        }
        return Rectangle.Empty;
    }

    // A label drawn inside its measured advance can clip the side bearing
    // by a pixel. Only confirm existing text this way. Newly decoded values
    // still require the complete render, including any overhanging stroke.
    private static bool MatchesClippedLabel(Strip s,string text,Font face,Bitmap canvas,Graphics g)
    {
        if(text.Length<3 || !text.Any(char.IsLetter)) return false;
        int advance=CellWidth(g,text,face);
        if(advance<s.W || advance>s.W+4 || advance+2*Pad>=canvas.Width) return false;
        g.Clear(Gray(s.Paper));
        DrawCell(g,text,face,Pad,Gray(s.Pen),Gray(s.Paper));
        g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        int width=advance+2*Pad;
        var pixels=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
        var full=Bounds(pixels,width,0,width,s.Paper);
        var box=Bounds(pixels,width,Pad,Pad+advance,s.Paper);
        if(full.Width!=s.W+1 || box.Size!=s.Area.Size) return false;
        for(int y=0;y<s.H;y++)
        for(int x=0;x<s.W;x++)
            if(pixels[4*((box.Y+y)*width+box.X+x)+1]!=s.Ink[y*s.W+x]) return false;
        return true;
    }

    private static bool ReadProportionalCells(Strip[] group, Strip[] samples, Bitmap canvas, Graphics g,
        StringFormat format, WorkBudget budget, CancellationToken token, bool scaledGrid=false)
    {
        foreach(var hint in new[]{TextRenderingHint.ClearTypeGridFit,TextRenderingHint.AntiAliasGridFit})
        {
            g.TextRenderingHint=hint;
            // At fractional desktop scale both row heights and em sizes
            // can fall between the usual increments. Probe intervening
            // eighths before spending the budget on fixed-baseline cells.
            if(scaledGrid && hint==TextRenderingHint.AntiAliasGridFit &&
                MatchGridTypeface(group,samples,canvas,g,format,budget,token,interleaved:true)) return true;
            if(budget.Exhausted) break;
            if(MatchGridTypeface(group,samples,canvas,g,format,budget,token,variableBaseline:scaledGrid)) return true;
            if(budget.Exhausted) break;
        }
        return false;
    }

    private static bool MatchGridTypeface(Strip[] group, Strip[] samples, Bitmap canvas, Graphics g,
        StringFormat format, WorkBudget budget, CancellationToken token, bool interleaved=false,
        bool variableBaseline=false)
    {
        var faces=new List<(string Name,float Size,FontStyle Style,float Offset)>();
        float baselineOffset=0;
        // A vertically centered GDI+ label can land on a quarter-pixel
        // baseline. Learn that phase from actual ink, separately for
        // headers and body. Use the same phase to decode and re-render.
        int phases=g.TextRenderingHint==TextRenderingHint.AntiAliasGridFit ? 4 : 1;
        double guess=samples.Average(s=>s.H)*1.25;
        using var brush=new SolidBrush(Color.Black);
        using var singleLine=(StringFormat)format.Clone();
        using var labelFormat=StringFormat.GenericDefault;
        singleLine.FormatFlags=StringFormatFlags.NoWrap|StringFormatFlags.MeasureTrailingSpaces;
        bool Matches(Strip s, string text, Font font, bool checkSeparator=false)
        {
            if(RenderMatches(s,text,font,format,checkSeparator)) return true;
            return text.Contains('\\') && g.TextRenderingHint==TextRenderingHint.AntiAliasGridFit &&
                RenderMatches(s,text,font,singleLine,checkSeparator);
        }
        bool RenderMatches(Strip s, string text, Font font, StringFormat layout, bool checkSeparator)
        {
            if(text.Length==0 || Math.Abs(g.MeasureString(text,font,4096,format).Width-s.W)>7+text.Length*.65) return false;
            g.Clear(Gray(s.Paper));
            brush.Color=Gray(s.Pen);
            g.DrawString(text,font,brush,Pad,Pad+baselineOffset,layout);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
            int width=s.W+2*Pad+8;
            var pixels=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
            var area=Bounds(pixels,width,0,width,s.Paper);
            if(area.Size!=s.Area.Size) return false;
            int diff=0,ink=0,edges=0;
            for(int y=0;y<s.H;y++)
            for(int x=0;x<s.W;x++)
            {
                byte original=s.Ink[y*s.W+x], actual=pixels[4*((area.Top+y)*width+area.Left+x)+1];
                if(!SameInk(original,actual,s))
                {
                    // Faint edge coverage can round to paper. Keep the
                    // strong strokes, bounding box and native text fixed.
                    if(text!=s.Row.Text && !checkSeparator || ++edges>6 || Math.Abs(original-actual)>42 ||
                        Math.Abs(original-s.Paper)>42 || Math.Abs(actual-s.Paper)>42) return false;
                }
                diff+=Math.Abs(original-actual);
                ink+=Math.Abs(original-s.Paper);
            }
            return diff*100L<=ink*(text==s.Row.Text || checkSeparator ? 2L : 1L);
        }
        foreach(var sample in samples)
        {
            if(faces.Count>0) break;
            foreach(float px in Enumerable.Range(40,73).Select(n=>n/4f+(interleaved ? .125f : 0)).OrderBy(n=>Math.Abs(n-guess)))
            {
                if(Math.Abs(px-guess)>5) break;
                foreach(string name in new[]{"Segoe UI","Tahoma","Consolas","Calibri","Arial"})
                foreach(var style in new[]{FontStyle.Regular,FontStyle.Bold})
                {
                    token.ThrowIfCancellationRequested();
                    using var font=new Font(name,px,style,GraphicsUnit.Pixel);
                    for(int p=0;p<phases;p++)
                    {
                        baselineOffset=p/4f;
                        if(Tones(sample,g.TextRenderingHint).Any(s=>Matches(s,s.Row.Text,font)))
                            faces.Add((name,px,style,baselineOffset));
                    }
                }
                if(faces.Count>=12) break;
            }
        }
        // Grid fitting can quantize the same nominal size differently
        // across rows. Retain verified cells while trying the adjacent
        // sizes of the same family and weight, without publishing partials.
        foreach(var family in faces.GroupBy(f=>(f.Name,f.Style)))
        {
            var verified=new Dictionary<Rectangle,(string Text,List<TextWordRegion> Words)>();
            // Try the proven sizes first. Several can quantize to identical
            // ink for a seed while only one fits a missing path. Exhausting
            // every baseline at an early size can spend the shared render
            // budget before reaching that size.
            var primary=interleaved
                ? family.SelectMany(f=>Enumerable.Range(0,phases)
                    .Select(p=>(f.Name,f.Size,f.Style,Offset:p/4f))).Distinct()
                : family.AsEnumerable();
            var ordered=primary.OrderByDescending(f=>f.Size%1==0).ToArray();
            // A fractional row pitch can also shift the baseline at an
            // integral em size. Keep all previously verified cells while
            // checking other phases, starting with the opposite phase.
            var fontCandidates=variableBaseline && phases>1
                ? ordered.Concat(new[]{.5f,.25f,.75f}.SelectMany(delta=>ordered.Select(f=>
                    (f.Name,f.Size,f.Style,Offset:(f.Offset+delta)%1f)))).Distinct()
                : ordered.AsEnumerable();
            foreach(var face in fontCandidates)
            {
                using var font=new Font(face.Name,face.Size,face.Style,GraphicsUnit.Pixel);
                baselineOffset=face.Offset;
                var cache=new Dictionary<(byte,byte),Atlas>();
                foreach(var cell in group)
                {
                    if(verified.ContainsKey(cell.Area)) continue;
                    token.ThrowIfCancellationRequested();
                    foreach(var s in Tones(cell,g.TextRenderingHint))
                    {
                        string? value=s.Row.Text;
                        // Default GDI+ labels can space words differently
                        // from a typographic run. Confirm native labels in
                        // that layout and measure their bounds consistently.
                        bool native=Matches(s,value,font);
                        bool label=!native && value.Contains(' ') &&
                            RenderMatches(s,value,font,labelFormat,checkSeparator:false);
                        if(!native && !label)
                        {
                            if(!cache.TryGetValue((s.Paper,s.Pen),out var atlas))
                            {
                                if(cache.Count>=16) return false;
                                brush.Color=Gray(s.Pen);
                                atlas=MakeAtlas(font,g.TextRenderingHint,s.Paper,brush,format,baselineOffset:baselineOffset);
                                cache.Add((s.Paper,s.Pen),atlas);
                            }
                            value=Decode(s,atlas,t=>Matches(s,t,font) &&
                                (!atlas.IdenticalStems || KeepsIdenticalLetters(t,s.Row.Text)),budget,token);
                            // The slash and colon in a bare volume root can
                            // share a pixel column. Verify the entire short
                            // label when segmentation fails, rejecting ties.
                            if(value==null && !interleaved && s.Row.Text.Length<=3 && s.W>=s.H && s.W<=s.H*2 &&
                                g.TextRenderingHint==TextRenderingHint.AntiAliasGridFit)
                            {
                                for(char drive='A';drive<='Z';drive++)
                                {
                                    if(--budget.Renders<=0) return false;
                                    string root=drive+":\\";
                                    if(!Matches(s,root,font)) continue;
                                    if(value!=null) { value=null;break; }
                                    value=root;
                                }
                            }
                            string hint=s.Row.Text;
                            if(value==null)
                            {
                                foreach(string candidate in VersionPunctuation(hint))
                                {
                                    if(--budget.Renders<=0) return false;
                                    if(!Matches(s,candidate,font,checkSeparator:true)) continue;
                                    if(value!=null) { value=null;break; }
                                    value=candidate;
                                }
                            }
                            // A narrow decimal point in a grouped currency
                            // value can merge into a digit's bearing. Never
                            // assume a price scale. Try every digit boundary
                            // and require a unique full-cell raster match.
                            if(value==null && hint.Length is >=3 and <=24 &&
                                "$£€¥".Contains(hint[0]) && hint[1..].All(c=>char.IsAsciiDigit(c) || c==','))
                            {
                                for(int at=2;at<hint.Length;at++)
                                {
                                    if(!char.IsAsciiDigit(hint[at-1]) || !char.IsAsciiDigit(hint[at])) continue;
                                    if(--budget.Renders<=0) return false;
                                    string candidate=hint.Insert(at,".");
                                    if(!Matches(s,candidate,font,checkSeparator:true)) continue;
                                    if(value!=null) { value=null;break; }
                                    value=candidate;
                                }
                            }
                            // A sloping separator touching two capitals may
                            // have no clean glyph boundary. Compare the entire
                            // cell against both slash directions and a bar.
                            // Accept only one spelling, with the same font,
                            // baseline and complete ink as the original cell.
                            if(value==null && hint.Length is >=3 and <=64)
                            {
                                var stems=Enumerable.Range(1,hint.Length-2).Where(i=>
                                    hint[i] is 'I' or 'l' or '1' or '|' &&
                                    char.IsAsciiLetterUpper(hint[i-1]) &&
                                    char.IsAsciiLetterUpper(hint[i+1])).Take(3).ToArray();
                                if(stems.Length is 1 or 2)
                                {
                                    var candidates=new List<(string Text,bool Label)>();
                                    foreach(int at in stems)
                                    foreach(char separator in "/\\|")
                                    {
                                        if(hint[at]==separator) continue;
                                        if(--budget.Renders<=0) return false;
                                        string candidate=hint[..at]+separator+hint[(at+1)..];
                                        if(Matches(s,candidate,font,checkSeparator:true))
                                            candidates.Add((candidate,false));
                                        else if(hint.Contains(' ') &&
                                            RenderMatches(s,candidate,font,labelFormat,checkSeparator:true))
                                            candidates.Add((candidate,true));
                                    }
                                    if(candidates.Count==1) (value,label)=candidates[0];
                                }
                            }
                            // A missed capital can also hide a word break.
                            // Limit extra probes to a lower-case initial and
                            // a mixed identifier, so ordinary labels do not
                            // use up the budget on intermediate font sizes.
                            if(value==null && hint.Length is >=2 and <=40 &&
                                char.IsAsciiLetterLower(hint[0]) && hint.Any(char.IsAsciiDigit))
                            {
                                string alternate=char.ToUpperInvariant(hint[0])+hint[1..];
                                for(int at=0;at<alternate.Length;at++)
                                {
                                    if(at>0 && (!char.IsAsciiLetterOrDigit(alternate[at-1]) ||
                                        !char.IsAsciiLetterOrDigit(alternate[at]))) continue;
                                    if(--budget.Renders<=0) return false;
                                    string candidate=at==0 ? alternate : alternate.Insert(at," ");
                                    if(!Matches(s,candidate,font,checkSeparator:true)) continue;
                                    if(value!=null) { value=null;break; }
                                    value=candidate;
                                }
                            }
                            // An isolated hyphen can be lost between an initial
                            // and a number. Require a unique complete rendering.
                            if(value==null && hint.Length is >=2 and <=24 && hint.Any(char.IsAsciiDigit)
                                && hint.Any(char.IsAsciiLetter) && hint.All(char.IsAsciiLetterOrDigit))
                            {
                                for(int at=1;at<hint.Length;at++)
                                {
                                    if(--budget.Renders<=0) return false;
                                    string candidate=hint.Insert(at,"-");
                                    if(!Matches(s,candidate,font,checkSeparator:true)) continue;
                                    if(value!=null) { value=null; break; }
                                    value=candidate;
                                }
                            }
                        }
                        int PrefixWidth(string prefix)
                        {
                            // Fractional advances accumulate rounding error on
                            // long paths. Use the same raster as the cell proof.
                            g.Clear(Gray(s.Paper));
                            brush.Color=Gray(s.Pen);
                            g.DrawString(prefix,font,brush,Pad,Pad+baselineOffset,label ? labelFormat : format);
                            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
                            int width=s.W+2*Pad+8;
                            var pixels=TextRecognition.ReadPixels(canvas,new Rectangle(0,0,width,Cell));
                            return Bounds(pixels,width,0,width,s.Paper).Width;
                        }
                        if(value==null || Words(s,value,font,g,format,inkWidth:PrefixWidth) is not {Count:>0} words) continue;
                        verified.Add(cell.Area,(value,words));
                        break;
                    }
                    if(budget.Exhausted) return false;
                }
                if(verified.Count!=group.Length) continue;
                for(int i=0;i<group.Length;i++)
                {
                    var line=group[i].Row;
                    var decoded=verified[group[i].Area];
                    line.Text=decoded.Text;
                    line.Bounds=group[i].Area;
                    line.Words.AddRange(decoded.Words);
                }
                g.TextRenderingHint=TextRenderingHint.SystemDefault;
                return true;
            }
        }
        return false;
    }

    private static Font? IdentifyBandedFont(Strip[] samples, Bitmap canvas, Graphics g, CancellationToken token)
    {
        double size=samples.Average(s=>s.H)*1.24;
        foreach(int px in Enumerable.Range(10,19).OrderBy(n=>Math.Abs(n-size)))
        foreach(var name in new[]{"Segoe UI","Segoe UI Semibold","Arial","Calibri","Consolas","Tahoma","Cambria"})
        foreach(var style in new[]{FontStyle.Regular,FontStyle.Bold})
        {
            token.ThrowIfCancellationRequested();
            using var face=new Font(name,px,style,GraphicsUnit.Pixel);
            foreach(var item in samples)
            {
                if(Math.Abs(CellWidth(g,item.Row.Text,face)-item.W)>6) continue;
                foreach(var s in Tones(item,TextRenderingHint.ClearTypeGridFit))
                    if(CellMatches(s,s.Row.Text,face,canvas,g)) return (Font)face.Clone();
            }
        }
        return null;
    }
}
