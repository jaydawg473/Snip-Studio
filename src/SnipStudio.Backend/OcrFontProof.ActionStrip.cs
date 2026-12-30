#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace SnipStudio;

internal static partial class OcrFontProof
{
    // Windows can join independent commands into a sentence, even placing
    // some of the intervening icons into that sentence as letters. Require
    // a complete row of individually rendered labels and evidence of the
    // controls separating them. Do not change the underlying OCR readings.
    internal static void RecoverActionStrip(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        if (!result.Available || result.DetectedGrid != null || result.HasUncertainClippedText ||
            Math.Abs(result.TextAngle ?? 0) > 1 || result.Lines.Count is < 2 or > 256 ||
            source.Width is < 160 or > 4096 || source.Height < 90) return;
        var frame = new Rectangle(Point.Empty, source.Size);
        foreach (var line in result.Lines.Take(8).ToArray())
        {
            if (line.Words.Count is < 2 or > 20 || line.Bounds.Top is < 6 or > 76 ||
                line.Bounds.Height is < 7 or > 24 || line.Bounds.Left > 320 ||
                line.Text.Length > 160 || !line.RecognitionClipBounds.IsEmpty ||
                !line.ExcludedGraphicBounds.IsEmpty || !string.IsNullOrEmpty(line.AlternativeSpelling) ||
                line.Words.Any(w => w.Footprint != null || !line.Bounds.Contains(w.Bounds)) ||
                !line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(line.Words.Select(w=>w.Text)))
                continue;
            token.ThrowIfCancellationRequested();
            var labels = line.Words.Where(w => w.Text.Length >= 2 && w.Text.Any(char.IsLetter)).ToArray();
            if (labels.Length < 2 || labels.Any(w => w.Text.Length > 42 || w.Bounds.Width is < 8 or > 300 ||
                w.Bounds.Height < 6 || Math.Abs(w.Bounds.Top - labels[0].Bounds.Top) > 4) ||
                labels.Zip(labels.Skip(1)).Any(p => p.Second.Bounds.Left - p.First.Bounds.Right < 1.4 * line.Bounds.Height) ||
                line.Words.Zip(line.Words.Skip(1)).Any(p => p.First.Bounds.Right > p.Second.Bounds.Left)) continue;
            bool tabs = labels.Length != line.Words.Count;
            if (tabs && (line.Bounds.Left > 64 || labels.Any(w => !w.Text.Contains('.')))) continue;
            var icons = new List<Rectangle>();
            var parts = new List<TextLineRegion>();
            using var canvas = new Bitmap(384, Cell);
            using var g = Graphics.FromImage(canvas);
            if (!(tabs ? TabIcons() : CommandIcons() || Menu()) || !ReadLabels()) continue;
            token.ThrowIfCancellationRequested();
            int index = result.Lines.IndexOf(line);
            result.Lines.RemoveAt(index);
            result.Lines.InsertRange(index, parts);
            foreach (var icon in icons) result.ProtectedGraphics.Add(icon);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            return;

            bool Isolated(Rectangle box) => frame.Contains(box) &&
                !result.Lines.Any(l => l != line && l.Bounds.IntersectsWith(box)) &&
                !result.ProtectedGraphics.Any(p => p.IntersectsWith(box));

            // Stock Windows command glyphs (document, code, close, arrows,
            // clipboard and file actions). Never suppress an OCR token on
            // the basis of its resemblance to a symbol or its width alone.
            bool Symbol(Rectangle box, string glyphs)
            {
                if (box.Width is < 8 or > 48 || !Isolated(box) ||
                    Crop(source,line,box) is not { } run || run.H is < 8 or > 26 || run.W is < 6 or > 26)
                    return false;
                int extent = Math.Max(run.W,run.H);
                for (int size=extent; size<=extent+3; size++)
                {
                    token.ThrowIfCancellationRequested();
                    using var font = new Font("Segoe MDL2 Assets",size,GraphicsUnit.Pixel);
                    if (font.Name != "Segoe MDL2 Assets") return false;
                    foreach (char glyph in glyphs)
                    {
                        string value = glyph.ToString();
                        bool match = VerifyNativeInk(source,run,value,font,canvas,g,box);
                        // Thin, curved outlines can lack a fully covered
                        // green pixel. Keep both other channels fixed.
                        if (!match && glyph == '\uE943')
                            for (int d=1; d<=32 && !match; d++)
                            {
                                int green = run.Pen + d * Math.Sign(run.Pen - run.Paper);
                                if ((uint)green > 255) break;
                                match = VerifyNativeInk(source,run with { Pen=(byte)green },value,font,canvas,g,box);
                            }
                        if (!match) continue;
                        icons.Add(run.Area);
                        return true;
                    }
                }
                return false;
            }

            bool TabIcons()
            {
                int leads = 0;
                for (int i=0; i<line.Words.Count; i++)
                {
                    var word = line.Words[i];
                    if (labels.Contains(word)) continue;
                    if (word.Text.Length > 2) return false;
                    var bounds = word.Bounds;
                    if (i+1<line.Words.Count && line.Words[i+1].Text.Length == 1 &&
                        line.Words[i+1].Bounds.Left - bounds.Right < 5)
                        bounds = RectangleF.Union(bounds,line.Words[++i].Bounds);
                    bool lead = i+1<line.Words.Count && labels.Contains(line.Words[i+1]) &&
                        line.Words[i+1].Bounds.Left - bounds.Right is >= 5 and <= 24;
                    if (!Symbol(Rectangle.Inflate(Rectangle.Ceiling(bounds),3,3),
                        lead ? "\uE8A5\uE7C3\uE943" : "\uE8BB")) return false;
                    if (lead) leads++;
                }
                return leads == labels.Length;
            }

            bool CommandIcons()
            {
                if (labels[0].Bounds.Left > 76) return false;
                int previous = 0;
                foreach (var word in labels)
                {
                    int x = (int)word.Bounds.Left;
                    var box = Rectangle.FromLTRB(Math.Max(previous,x-40),Math.Max(0,(int)line.Bounds.Top-8),
                        x-4,(int)Math.Ceiling(line.Bounds.Bottom)+8);
                    if (!Symbol(box,"\uE72A\uE72B\uE74D\uE77F\uE8C6\uE8C8\uE97A\uE74E\uE710"))
                    {
                        icons.Clear();
                        return false;
                    }
                    previous = (int)Math.Ceiling(word.Bounds.Right)+3;
                }
                return true;
            }

            // A menu can have some independently detected entries and
            // some joined ones. Require even gutters ending in a vertical
            // divider, whether or not the next control was recognized.
            bool Menu()
            {
                var row = result.Lines.Where(l => l.Bounds.Right < line.Bounds.Left && l.Words.Count == 1 &&
                    Math.Abs(l.Bounds.Top-line.Bounds.Top)<2 && Math.Abs(l.Bounds.Height-line.Bounds.Height)<2)
                    .Select(l => l.Words[0]).OrderBy(w=>w.Bounds.Left).Concat(labels).ToArray();
                if (row.Length is < 3 or > 12 || row[0].Bounds.Left > 48 ||
                    row.Any(w=>!w.Text.All(char.IsLetter))) return false;
                var gaps = row.Zip(row.Skip(1),(a,b)=>b.Bounds.Left-a.Bounds.Right).ToArray();
                if (gaps.Min() < line.Bounds.Height*1.4 || gaps.Max()-gaps.Min()>5) return false;
                int top=(int)line.Bounds.Top-3, bottom=(int)line.Bounds.Bottom+3;
                for (int x=(int)(line.Bounds.Right+gaps.Min()*.7); x<line.Bounds.Right+gaps.Max()*1.6; x++)
                {
                    if (x>=source.Width-1 || bottom>=source.Height) return false;
                    var paper=source.GetPixel(x-1,top);
                    var rule=source.GetPixel(x,top);
                    if (paper==rule) continue;
                    int y=top;
                    for (; y<bottom; y++)
                        if (source.GetPixel(x,y)!=rule || source.GetPixel(x-1,y)!=paper ||
                            source.GetPixel(x+1,y)!=paper) break;
                    if (y==bottom) return true;
                }
                return false;
            }

            bool ReadLabels()
            {
                var alternatives = result.RecoveryRawText is { Length: >0 and <=16384 } raw
                    ? raw.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Take(256).Distinct().ToArray()
                    : Array.Empty<string>();
                foreach (var word in labels)
                {
                    var box = Rectangle.Inflate(Rectangle.Ceiling(word.Bounds),4,4);
                    if (!Isolated(box) || Crop(source,line,box) is not { } run) return false;
                    var choices = alternatives.Where(s => s.Length == word.Text.Length && s != word.Text &&
                        s.All(char.IsAsciiLetter) && s.Zip(word.Text).Count(p=>p.First!=p.Second)<=2 &&
                        KeepsIdenticalLetters(s,word.Text)).Take(4).Prepend(word.Text).ToArray();
                    string? winner = null;
                    for (int size=10;size<=20;size++)
                    {
                        token.ThrowIfCancellationRequested();
                        using var font = new Font("Segoe UI",size,GraphicsUnit.Pixel);
                        foreach (string value in choices)
                        {
                            if (!VerifyNativeInk(source,run,value,font,canvas,g,box)) continue;
                            if (winner != null && winner != value) return false;
                            winner = value;
                        }
                    }
                    if (winner == null) return false;
                    var part = new TextLineRegion { Text=winner, Bounds=word.Bounds };
                    part.Words.Add(new TextWordRegion { Text=winner, Bounds=word.Bounds });
                    parts.Add(part);
                }
                return true;
            }
        }
    }
}
