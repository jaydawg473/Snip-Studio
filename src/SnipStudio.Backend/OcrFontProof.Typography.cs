#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Native OCR can normalize typography even when it reads every word.
    // Alternatives are hypotheses only. Require a unique full-line pixel
    // match, including whitespace, before modifying any editable word.
    private static IEnumerable<string> TypesetVariants(string value)
    {
        if (value.Contains('"'))
        {
            int start=value.IndexOf('"'), end=value.LastIndexOf('"');
            if (end>start && value.Count(c=>c=='"')==2)
                yield return value[..start]+'“'+value[(start+1)..end]+'”'+value[(end+1)..];
        }
        if (value.Contains('\'')) yield return value.Replace('\'','’');
        if (value.Contains(" x ",StringComparison.Ordinal))
            yield return value.Replace(" x "," × ",StringComparison.Ordinal);
        if (value.Contains('—')) yield return value.Replace('—','–');
        if (value.Contains('–')) yield return value.Replace('–','—');
        // Paired counters in status strips are common, and a provider
        // sometimes lowercases the second label following the comma.
        int comma=value.IndexOf(", ",StringComparison.Ordinal);
        if (comma>=2 && comma+2<value.Length && char.IsAsciiDigit(value[comma-1]) &&
            char.IsAsciiLetterLower(value[comma+2]) && char.IsAsciiDigit(value[^1]) &&
            char.IsAsciiLetterUpper(value[0]))
            yield return value[..(comma+2)]+char.ToUpperInvariant(value[comma+2])+value[(comma+3)..];
    }

    private static void RecoverPrintedSymbols(TextRecognitionResult result,Bitmap source,CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count>80) return;
        int remaining=450;
        foreach (var line in result.Lines)
        {
            if (remaining<=0) break;
            if (line.Text.Length is < 4 or > 128 || line.Bounds.Width>1400 ||
                !line.ExcludedGraphicBounds.IsEmpty || !line.RecognitionClipBounds.IsEmpty ||
                line.Words.Any(w=>w.Footprint!=null) ||
                string.Join(" ",line.Words.Select(w=>w.Text))!=line.Text) continue;
            var choices=TypesetVariants(line.Text).ToArray();
            if (choices.Length==0) continue;
            var box=Rectangle.Intersect(new Rectangle(Point.Empty,source.Size),
                Rectangle.Ceiling(RectangleF.Inflate(line.Bounds,4,4)));
            if (box.Width<8 || box.Height is < 7 or > 40 ||
                result.ProtectedGraphics.Any(b=>b.IntersectsWith(box)) ||
                Crop(source,line,box) is not { } strip ||
                result.Lines.Any(other=>other!=line && other.Bounds.IntersectsWith(strip.Area))) continue;
            using var canvas=new Bitmap(strip.W+32,Cell);
            using var g=Graphics.FromImage(canvas);
            string? confirmed=null;
            bool ambiguous=false;
            foreach (int px in Enumerable.Range(10,18).OrderBy(n=>Math.Abs(n-strip.H*1.1)).Take(8))
            foreach (string family in new[]{"Segoe UI","Calibri","Georgia","Arial","Times New Roman"})
            {
                token.ThrowIfCancellationRequested();
                if (ambiguous || remaining<=0) break;
                using var font=new Font(family,px,GraphicsUnit.Pixel);
                foreach (var candidate in choices.Prepend(line.Text))
                {
                    if (--remaining<0) break;
                    if (!CellMatches(strip,candidate,font,canvas,g)) continue;
                    if (candidate==line.Text || confirmed!=null && candidate!=confirmed) ambiguous=true;
                    confirmed=candidate;
                }
            }
            if (confirmed==null || ambiguous || remaining<=0) continue;
            var words=confirmed.Split(' ');
            if (words.Length!=line.Words.Count) continue;
            line.Text=confirmed;
            for (int i=0;i<words.Length;i++) line.Words[i].Text=words[i];
            result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
        }
    }

    // Chats can have different left margins for incoming and outgoing
    // messages. Require both a separate name/clock pair and a combined
    // pair, each followed by a message on its own colored background.
    private static void SeparateMessageTimes(TextRecognitionResult result, Bitmap source)
    {
        var lines=result.Lines;
        bool Plain(TextLineRegion line)=>line.RecognitionClipBounds.IsEmpty &&
            line.ExcludedGraphicBounds.IsEmpty && line.Words.All(w=>w.Footprint==null) &&
            line.Text==string.Join(" ",line.Words.Select(w=>w.Text));
        bool HasMessage(RectangleF sender,RectangleF time)
        {
            if (time.Left-sender.Right<time.Height || Math.Abs(sender.Top-time.Top)>time.Height*.4 ||
                sender.Left<4 || sender.Top<4 || time.Right>=source.Width-4) return false;
            int x=(int)sender.Left-3, y=(int)sender.Top-3;
            int fill=source.GetPixel(x,y).ToArgb();
            if (fill==source.GetPixel(0,y).ToArgb() ||
                source.GetPixel((int)time.Right+2,y).ToArgb()!=fill) return false;
            return lines.Any(l=>l.Bounds.Top>Math.Max(sender.Bottom,time.Bottom) &&
                l.Bounds.Top-sender.Bottom<time.Height*3 && Math.Abs(l.Bounds.Left-sender.Left)<=3 &&
                l.Bounds.Width>time.Width*2 && l.Bounds.Top<source.Height &&
                source.GetPixel(x,(int)l.Bounds.Top).ToArgb()==fill);
        }
        var stamps=lines.Where(l=>l.Words.Count is >=2 and <=7 && Plain(l) &&
            l.Words[^1].Text is "AM" or "PM" &&
            Regex.IsMatch(l.Words[^2].Text,@"\A(?:0?[1-9]|1[0-2]):[0-5][0-9]\z")).ToArray();
        if (stamps.Length is <2 or >20 || !stamps.Any(t=>t.Words.Count==2 &&
            lines.Any(l=>l.Words.Count is >=1 and <=4 && Plain(l) && HasMessage(l.Bounds,t.Bounds)))) return;
        bool changed=false;
        foreach (var line in stamps.Where(t=>t.Words.Count>2))
        {
            var label=line.Words.Take(line.Words.Count-2).ToList();
            var clock=line.Words.TakeLast(2).ToList();
            if (label.Any(w=>w.Text.Any(char.IsDigit))) continue;
            var name=label.Select(w=>w.Bounds).Aggregate(RectangleF.Union);
            var time=RectangleF.Union(clock[0].Bounds,clock[1].Bounds);
            if (!HasMessage(name,time)) continue;
            var stamp=new TextLineRegion {Text=string.Join(" ",clock.Select(w=>w.Text)),Bounds=time};
            stamp.Words.AddRange(clock);
            line.Words.RemoveRange(label.Count,2);
            line.Text=string.Join(" ",label.Select(w=>w.Text));
            line.Bounds=name;
            lines.Insert(lines.IndexOf(line)+1,stamp);
            changed=true;
        }
        if (!changed) return;
        // A right-aligned delivery receipt can sort after the input box.
        // Move only an out-of-order, disjoint row past the bottom pair.
        var before=lines[^3].Bounds;
        var last=lines[^1].Bounds;
        var between=lines[^2].Bounds;
        if (before.Right<last.Left && before.Top<last.Bottom && last.Top<before.Bottom &&
            between.Bottom<Math.Min(before.Top,last.Top) && between.Left>source.Width/2 &&
            lines.Take(lines.Count-3).All(l=>l.Bounds.Bottom<between.Top))
            (lines[^3],lines[^2])=(lines[^2],lines[^3]);
        result.Text=string.Join(Environment.NewLine,lines.Select(l=>l.Text));
    }

    // A ClearType edge to the left of a label can be classified as its
    // icon even when it is the seconds field of a separate time column.
    // Keep the exclusion unless the complete clock, including the claimed
    // pixels, renders identically in RGB. Never change the recognized text.
    private static void VerifyClockColumnTails(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (result.ProtectedGraphics.Count is 0 or > 512) return;
        var clocks = result.Lines.Where(l => l.Text.Length == 8 && IsClockCell(l.Text) &&
            l.Words.Count == 1 && l.Words[0].Text == l.Text && l.Words[0].Footprint == null &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            l.Bounds.Width is >= 24 and <= 160 && l.Bounds.Height is >= 6 and <= 24).ToArray();
        if (clocks.Length < 3) return;

        var frame = new Rectangle(Point.Empty, source.Size);
        var proven = new List<(TextLineRegion Owner, RectangleF Mark)>();
        int probes = 0;
        foreach (var owner in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            var mark = owner.ExcludedGraphicBounds;
            if (mark.IsEmpty || !result.ProtectedGraphics.Contains(mark) ||
                owner.Bounds.Left - mark.Right < 2 || owner.Bounds.Left - mark.Right > 4 * mark.Height ||
                owner.Bounds.Top >= mark.Bottom || owner.Bounds.Bottom <= mark.Top) continue;
            var clock = clocks.FirstOrDefault(l => l.Bounds.IntersectsWith(mark));
            if (clock == null || Math.Abs(clock.Bounds.Right - mark.Right) > 1 ||
                mark.Width > clock.Bounds.Width * .55f || mark.Width < clock.Bounds.Width * .15f ||
                clocks.Count(l => Math.Abs(l.Bounds.Left - clock.Bounds.Left) <= 2 &&
                    Math.Abs(l.Bounds.Right - clock.Bounds.Right) <= 2 &&
                    !l.Bounds.IntersectsWith(clock.Bounds)) < 2) continue;

            var box = Rectangle.Inflate(Rectangle.Ceiling(clock.Bounds), 3, 3);
            if (!frame.Contains(box) || result.ProtectedGraphics.Any(g => g != mark && g.IntersectsWith(box)) ||
                result.Lines.Any(l => l != clock && l.Bounds.IntersectsWith(box) ||
                    l != owner && l.ExcludedGraphicBounds.IntersectsWith(box)) ||
                Crop(source, clock, box) is not { } strip || strip.Area.Left < 2 ||
                !((RectangleF)strip.Area).Contains(mark) || mark.Right != strip.Area.Right ||
                mark.Top != strip.Area.Top || mark.Bottom != strip.Area.Bottom) continue;
            if (++probes > 12) break;
            using var canvas = new Bitmap(strip.W + 32, Cell);
            using var draw = Graphics.FromImage(canvas);
            draw.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var face = FindCellFont(strip, canvas, draw, token);
            if (face != null && VerifyCellColors(source, strip, clock.Text, face, canvas, draw))
                proven.Add((owner, mark));
        }
        token.ThrowIfCancellationRequested();
        foreach (var (owner, mark) in proven)
        {
            result.ProtectedGraphics.Remove(mark);
            owner.ExcludedGraphicBounds = RectangleF.Empty;
        }
    }

    // A sender and a clock can arrive as one OCR line, sometimes with
    // only the meridiem left. Locate a repeated column from intact clocks.
    // Never infer a time from the sequence of nearby messages.
    private static void RecoverAlignedClocks(TextRecognitionResult result,Bitmap source,CancellationToken token)
    {
        if (result.IsCodeLayout || result.Lines.Count is < 5 or > 100) return;
        VerifyClockColumnTails(result,source,token);
        SeparateMessageTimes(result,source);
        var rows=result.Lines.Where(l=>l.Words.Count is >=2 and <=8 &&
            l.Words[^1].Text is "AM" or "PM" && l.Words.All(w=>w.Footprint==null) &&
            l.RecognitionClipBounds.IsEmpty && l.ExcludedGraphicBounds.IsEmpty &&
            l.Text==string.Join(" ",l.Words.Select(w=>w.Text))).ToArray();
        bool Clock(string text)=>Regex.IsMatch(text,@"\A(?:0?[1-9]|1[0-2]):[0-5][0-9]\z");
        var anchors=rows.Where(l=>l.Words.Count>2 && Clock(l.Words[^2].Text) &&
            l.Words[^2].Bounds.Left-l.Words[^3].Bounds.Right>=l.Words[^2].Bounds.Height).ToArray();
        if (anchors.Length<2 || rows.Length<3 || rows.Length>20 ||
            anchors.Max(l=>l.Words[^2].Bounds.Left)-anchors.Min(l=>l.Words[^2].Bounds.Left)>2 ||
            rows.Max(l=>l.Words[^1].Bounds.Right)-rows.Min(l=>l.Words[^1].Bounds.Right)>2 ||
            rows.Max(l=>l.Bounds.Left)-rows.Min(l=>l.Bounds.Left)>2) return;
        int left=(int)anchors.Min(l=>l.Words[^2].Bounds.Left)-3;
        int right=(int)Math.Ceiling(rows.Max(l=>l.Words[^1].Bounds.Right))+3;
        if (left<0 || right>source.Width || right-left is <24 or >160) return;
        using var canvas=new Bitmap(right-left+32,Cell);
        using var g=Graphics.FromImage(canvas);
        using var fmt=StringFormat.GenericTypographic;
        var replacements=new List<(TextLineRegion row,TextLineRegion sender,TextLineRegion time)>();
        var budget=new WorkBudget();
        foreach (var line in rows)
        {
            var last=line.Words[^1];
            bool intact=anchors.Contains(line);
            int count=line.Words.Count-(intact ? 2 : 1);
            var prefix=line.Words.Take(count).ToArray();
            if (count==0 || prefix[^1].Bounds.Right>left-3 ||
                prefix.Any(w=>!w.Text.All(c=>char.IsLetter(c)||c=='-'||c=='\''))) continue;
            var box=Rectangle.FromLTRB(left,(int)last.Bounds.Top-4,right,(int)Math.Ceiling(last.Bounds.Bottom)+4);
            if (box.Top<0 || box.Bottom>source.Height || box.Height is <10 or >34 ||
                result.ProtectedGraphics.Any(b=>b.IntersectsWith(box)) ||
                result.Lines.Any(l=>l!=line && l.Bounds.IntersectsWith(box)) ||
                Crop(source,line,box) is not { } strip || Math.Abs(strip.Area.Left-left-3)>2) continue;
            foreach (var px in Enumerable.Range(10,11).OrderBy(n=>Math.Abs(n-strip.H*1.3)).Take(5))
            {
                token.ThrowIfCancellationRequested();
                using var font=new Font("Segoe UI",px,GraphicsUnit.Pixel);
                string? value;
                if (intact)
                {
                    value=line.Words[^2].Text+" "+last.Text;
                    if (!CellMatches(strip,value,font,canvas,g)) continue;
                }
                else
                {
                    using var brush=new SolidBrush(Gray(strip.Pen));
                    var atlas=MakeAtlas(font,TextRenderingHint.SystemDefault,strip.Paper,brush,fmt,true);
                    value=Decode(strip,atlas,s=>s.EndsWith(" "+last.Text,StringComparison.Ordinal) &&
                        Clock(s[..^3]) && CellMatches(strip,s,font,canvas,g),budget,token,static (_,_)=>0);
                }
                if (value==null || Words(strip,value,font,g,fmt,true) is not {Count:2} words) continue;
                var sender=new TextLineRegion {Text=string.Join(" ",prefix.Select(w=>w.Text)),
                    Bounds=prefix.Select(w=>w.Bounds).Aggregate(RectangleF.Union)};
                sender.Words.AddRange(prefix);
                var time=new TextLineRegion {Text=value,Bounds=strip.Area};
                time.Words.AddRange(words);
                replacements.Add((line,sender,time));
                break;
            }
        }
        if (replacements.Count<3 || replacements.Count(x=>anchors.Contains(x.row))<2 ||
            !replacements.Any(x=>!anchors.Contains(x.row))) return;
        token.ThrowIfCancellationRequested();
        foreach (var (row,sender,time) in replacements)
        {
            int index=result.Lines.IndexOf(row);
            result.Lines[index]=sender;
            result.Lines.Insert(index+1,time);
        }
        // A far-right header fragment may have been returned as a
        // separate column after all messages. Keep the message order.
        var header=result.Lines.Where(l=>l.Bounds.Bottom<replacements.Min(x=>x.sender.Bounds.Top))
            .OrderBy(l=>l.Bounds.Left).ToArray();
        if (header.Length==2 && result.Lines[0]==header[0] && result.Lines[^1]==header[1] &&
            header[0].Bounds.Right<header[1].Bounds.Left &&
            header[0].Bounds.Bottom>header[1].Bounds.Top && header[1].Bounds.Bottom>header[0].Bounds.Top)
        {
            result.Lines.RemoveAt(result.Lines.Count-1);
            result.Lines.Insert(1,header[1]);
        }
        result.Text=string.Join(Environment.NewLine,result.Lines.Select(l=>l.Text));
    }
}
