using System.Drawing;
using SnipStudio.WinUI.Backend;
using Line = global::SnipStudio.TextLineRegion;
using Result = global::SnipStudio.TextRecognitionResult;

internal static partial class Program
{
    private static void CheckOcrCodeLayout()
    {
        static Line Fragment(int row, params (int Column, string Text)[] tokens)
        {
            var line = new Line { Text = string.Join(" ", tokens.Select(t => t.Text)) };
            foreach (var (column, text) in tokens)
            {
                float inset = text.Length == 1 && char.IsPunctuation(text[0]) ? 3 : 1;
                var bounds = new RectangleF(8 + column * 10 + inset, 10 + 30 * row, text.Length * 10 - 2 * inset, 14);
                line.Bounds = line.Words.Count == 0 ? bounds : RectangleF.Union(line.Bounds, bounds);
                line.Words.Add(new() { Text = text, Bounds = bounds });
            }
            return line;
        }

        var declaration = Fragment(0, (0, "double"), (7, "limit"), (13, "="), (15, "0.875"), (20, ";"));
        var condition = Fragment(1, (0, "while"), (6, "("), (7, "limit"));
        var comparison = Fragment(1, (13, ">"), (15, "0"), (16, ")"), (18, "{"));
        var prefix = Fragment(2, (4, "writer"), (10, "."), (11, "send"), (15, "("));
        var tail = Fragment(2, (16, "'A-01'"), (22, ","), (24, "limit"), (29, ")"), (30, ";"));
        var result = new Result();
        result.Lines.AddRange([comparison, tail, prefix, condition, declaration]);
        var rows = OcrCodeLayout.TryArrange(result);
        Check(rows != null && rows.Select(l => l.Text).SequenceEqual(
            new[] { "double limit = 0.875;", "while (limit > 0) {", "writer.send('A-01', limit);" }),
            "Reassemble code fragments across rows without inventing a missing brace or altering decimal and string punctuation");
        Check(rows is { Count: 3 } && rows[2].Bounds == RectangleF.Union(prefix.Bounds, tail.Bounds) &&
            ReferenceEquals(rows[2].Words[0], prefix.Words[0]) && result.Lines.Count == 5 &&
            prefix.Text == "writer . send (", "Code layout retains original word locations and leaves raw input intact");
        var snapshots = rows!.Select((l, i) => new OcrLineSnapshot(i, l.Text,
            new(l.Bounds.X, l.Bounds.Y, l.Bounds.Width, l.Bounds.Height), l.Words.Select(w =>
                new OcrWordSnapshot(w.Text, new(w.Bounds.X, w.Bounds.Y, w.Bounds.Width, w.Bounds.Height))).ToArray())).ToArray();
        Check(OcrCodeLayout.WithIndentation(snapshots) ==
            "double limit = 0.875;\r\nwhile (limit > 0) {\r\n    writer.send('A-01', limit);",
            "Plain-text copy restores measured indentation without shifting editable glyphs");
        result.ProtectedGraphics.Add(new RectangleF(155, 76, 6, 5));
        Check(OcrCodeLayout.TryArrange(result) == null, "Protect a graphic between adjacent code tokens");
        result.ProtectedGraphics.Clear();
        result.Lines.Add(Fragment(2, (55, "anotherColumn")));
        Check(OcrCodeLayout.TryArrange(result) == null, "Reject code-like text spanning unrelated columns");
        result.Lines.Clear();
        result.Lines.AddRange([Fragment(0, (0, "Hello"), (6, "there.")), Fragment(1, (0, "Goodbye."))]);
        Check(OcrCodeLayout.TryArrange(result) == null, "Preserve normal prose");
    }
}
