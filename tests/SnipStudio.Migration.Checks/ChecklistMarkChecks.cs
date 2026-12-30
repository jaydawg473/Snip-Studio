using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckChecklistMark()
    {
        const string caption = "• Inspect  bearings";
        static TextRecognitionResult Read(int peers = 2, bool dot = false, bool conflict = false, bool clipped = false)
        {
            using var source = new Bitmap(218, 100);
            var result = new TextRecognitionResult { Available = true };
            using (var g = Graphics.FromImage(source))
            {
                g.Clear(Color.White);
                for (int i = 0; i < 3; i++)
                {
                    int y = 10 + 30 * i;
                    if (i == 2) g.FillRectangle(Brushes.DarkBlue, 23, y - 3, 192, 19);
                    if (i == 2 && dot) g.FillEllipse(Brushes.Black, 11, y + 2, 9, 9);
                    else
                    {
                        g.FillRectangle(Brushes.DimGray, 9, y, 13, 13);
                        g.FillRectangle(Brushes.WhiteSmoke, 10, y + 1, 11, 11);
                    }
                    var label = new RectangleF(26.5f, y, 44, 13);
                    if (i < 2)
                    {
                        var row = InterruptedLine("Review", label, ("Review", label));
                        if (i < peers)
                        {
                            row.ExcludedGraphicBounds = new Rectangle(8, y - 1 + i, 15, 14);
                            result.ProtectedGraphics.Add(row.ExcludedGraphicBounds);
                        }
                        result.Lines.Add(row);
                        continue;
                    }
                    var inset = new RectangleF(10.5f, y + 1.5f, 10, 10);
                    var tail = new RectangleF(81, y, 54, 13);
                    var last = InterruptedLine(caption, RectangleF.Union(RectangleF.Union(inset, label), tail),
                        ("•", inset), ("Inspect", label), ("bearings", tail));
                    if (clipped) last.RecognitionClipBounds = last.Bounds;
                    result.Lines.Add(last);
                }
            }
            if (conflict) source.SetPixel(9, 70, Color.FromArgb(104, 105, 105));
            result.RawText = result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.ProtectFormChoices(result, source, CancellationToken.None);
            return result;
        }

        var corrected = Read();
        var last = corrected.Lines[^1];
        Check(last.Text == "Inspect  bearings" && last.Words.Select(w => w.Text).SequenceEqual(new[] { "Inspect", "bearings" }) &&
            last.Bounds == RectangleF.Union(last.Words[0].Bounds, last.Words[1].Bounds) &&
            last.ExcludedGraphicBounds == new RectangleF(8, 69, 15, 15) &&
            corrected.ProtectedGraphics.Count == 3 && corrected.ProtectedGraphics.Contains(last.ExcludedGraphicBounds) &&
            corrected.RawText.EndsWith(caption, StringComparison.Ordinal) && corrected.Text.EndsWith(last.Text, StringComparison.Ordinal),
            "A selected checklist caption retains word boxes and spacing when its repeated checkbox is protected");
        foreach (var (reason, result) in new[] {
            ("genuine text bullet", Read(dot: true)),
            ("single reference", Read(peers: 1)),
            ("conflicting red channel", Read(conflict: true)),
            ("clipped caption", Read(clipped: true)) })
        {
            var row = result.Lines[^1];
            Check(result.Text == result.RawText && row.Text == caption && row.Words[0].Text == "•" &&
                row.Words.Count == 3 && row.ExcludedGraphicBounds.IsEmpty && result.ProtectedGraphics.Count <= 2,
                $"Preserve the original checklist text and marks for a {reason}");
        }
    }
}
