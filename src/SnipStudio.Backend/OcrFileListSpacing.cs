#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace SnipStudio;

internal static class OcrFileListSpacing
{
    // Date columns and file names must repeat on the same physical rows.
    // Context only proposes candidates. Never remove a space on syntax alone.
    internal static void Recover(TextRecognitionResult result, Bitmap source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!result.Available || result.IsCodeLayout || result.DetectedGrid != null ||
            result.Lines.Count is < 4 or > 256 || Math.Abs(result.TextAngle ?? 0) > .25) return;
        var files = result.Lines.Where(l => l.Text.Length is >= 5 and <= 64 && l.Text.Contains('.') &&
            l.Text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ')).ToArray();
        if (files.Length < 2) return;
        var dates = result.Lines.Where(l => l.Text.Length is >= 8 and <= 11 && l.Text.Contains('/') &&
            l.Text.All(c => char.IsAsciiDigit(c) || c is ' ' or '/')).ToArray();
        if (dates.Length < 2 || files.Length * dates.Length > 4096) return;
        var pairs = (from file in files from date in dates
            where file.Bounds.Right + 8 < date.Bounds.Left &&
                Math.Abs(file.Bounds.Top - date.Bounds.Top) <= 4
            select (file, date)).ToList();
        if (pairs.Count is < 2 or > 64) return;
        int remaining = 8;
        foreach (var (file, date) in pairs)
        {
            if (!pairs.Any(p => p.file != file && p.date != date &&
                Math.Abs(p.file.Bounds.Left - file.Bounds.Left) < 7 &&
                Math.Abs(p.date.Bounds.Left - date.Bounds.Left) < 7 &&
                (p.file.Bounds.Bottom < file.Bounds.Top || p.file.Bounds.Top > file.Bounds.Bottom))) continue;
            foreach (var row in new[] { file, date })
            {
                token.ThrowIfCancellationRequested();
                if (remaining == 0) return;
                if (row.Words.Count is < 1 or > 4 || row.Words.Any(w => w.Footprint != null) ||
                    row.Text != string.Join(" ", row.Words.Select(w => w.Text)) ||
                    !row.ExcludedGraphicBounds.IsEmpty || !row.RecognitionClipBounds.IsEmpty ||
                    row.Bounds.Width is < 32 or > 560 || row.Bounds.Height is < 7 or > 24) continue;
                string joined = row.Text.Replace(" ", "");
                var choices = new List<string>();
                if (row == date)
                {
                    if (joined != row.Text && ValidDate(joined)) choices.Add(joined);
                    if (joined.Length >= 8 && joined.Count(c => c == '/') == 1)
                        for (int i = 1; i <= 2; i++)
                            if (joined[i] == '1' && ValidDate(joined.Remove(i, 1).Insert(i, "/")))
                                choices.Add(joined.Remove(i, 1).Insert(i, "/"));
                }
                else
                {
                    if (joined != row.Text) choices.Add(joined);
                    for (int i = 1; i + 1 < joined.Length; i++)
                        if (joined[i - 1] == '.' && joined[i] == 'l' && char.IsAsciiLetterLower(joined[i + 1]))
                            choices.Add(joined[..i] + "I" + joined[(i + 1)..]);
                }
                if (choices.Count is 0 or > 3) continue;
                var crop = Rectangle.Inflate(Rectangle.Round(row.Bounds), 4, 4);
                if (!new Rectangle(Point.Empty, source.Size).Contains(crop) ||
                    result.ProtectedGraphics.Any(b => b.IntersectsWith(crop))) continue;
                remaining--;
                string? match;
                try { match = OcrPrintedToken.Match(source, crop, row.Text, choices, token); }
                catch (Exception ex) when (ex is ArgumentException or ExternalException) { continue; }
                if (match == null) continue;
                row.Words.Clear();
                row.Words.Add(new TextWordRegion { Text = match, Bounds = row.Bounds });
                row.Text = match;
                result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
        }

        static bool ValidDate(string value) => DateTime.TryParseExact(value, "M/d/yyyy",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }
}
