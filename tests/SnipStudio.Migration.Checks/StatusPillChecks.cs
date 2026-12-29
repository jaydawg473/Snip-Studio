using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckStatusPills()
    {
        var sample = Read();
        Check(sample.Text == string.Join(Environment.NewLine, "Ready", "Ready", "• Ready") &&
            sample.RawText == "• Ready • Ready • Ready" && sample.RecoveryRawText == "native retry" &&
            sample.ProtectedGraphics.Count == 2 && sample.Lines[2].Words.Count == 2 &&
            sample.Lines[2].ExcludedGraphicBounds.IsEmpty,
            "Only repeated capsule indicators leave the editable text, preserving a plain bullet and raw reads");
        foreach (var line in sample.Lines.Take(2))
            Check(line.Bounds == line.Words.Single().Bounds && line.Bounds.Left == 64 &&
                line.ExcludedGraphicBounds.Width == 9 && sample.ProtectedGraphics.Contains(line.ExcludedGraphicBounds),
                "Retain label coordinates and protect the full light including its antialiased edge");

        foreach (var kept in new[]
        {
            Read((image, _) => image.SetPixel(33, 31, Color.White)),
            Read((image, _) => image.SetPixel(17, 31, Color.Black)),
            Read((image, _) => image.SetPixel(169, 31, Color.Black)),
            Read((_, r) => r.Lines[0].RecognitionClipBounds = new Rectangle(17, 15, 152, 32)),
            Read((_, r) => r.Lines[0].Words[0].Text = "o"),
            Read((_, r) => r.IsCodeLayout = true),
            Read((_, r) => r.TextAngle = 5),
            Read(fontBullet: true),
            Read(noCaps: true)
        })
            Check(kept.Lines.All(l => l.Words.Count == 2 && l.Text == "• Ready") &&
                kept.ProtectedGraphics.Count == 0,
                "A letter, font bullet, rectangular fill, clipped label or damaged graphic preserves the original read");

        var blocked = Read((_, r) => r.ProtectedGraphics.Add(new Rectangle(30, 30, 3, 3)));
        Check(blocked.Lines.All(l => l.Words.Count == 2) && blocked.ProtectedGraphics.Count == 1,
            "A previously claimed status light cannot serve as evidence for its peer");

        static TextRecognitionResult Read(Action<Bitmap, TextRecognitionResult>? change = null,
            bool fontBullet = false, bool noCaps = false)
        {
            using var page = new Bitmap(202, 180);
            var result = new TextRecognitionResult
            {
                Available = true, RawText = "• Ready • Ready • Ready", RecoveryRawText = "native retry"
            };
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                for (int i = 0; i < 3; i++)
                {
                    int y = 15 + i * 56;
                    var paper = i == 1 ? Brushes.MistyRose : Brushes.LightCyan;
                    var ink = i == 1 ? Brushes.Crimson : Brushes.DarkCyan;
                    if (i < 2)
                    {
                        if (noCaps) g.FillRectangle(paper, 17, y, 152, 32);
                        else
                        {
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            g.FillEllipse(paper, 17, y, 32, 32);
                            g.FillEllipse(paper, 137, y, 32, 32);
                            g.SmoothingMode = SmoothingMode.Default;
                            g.FillRectangle(paper, 33, y, 120, 32);
                        }
                    }
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    if (fontBullet) g.DrawString("•", font, ink, 26, y + 5);
                    else g.FillEllipse(ink, 29, y + 12, 8, 8);
                    g.SmoothingMode = SmoothingMode.Default;
                    g.DrawString("Ready", font, ink, 64, y + 5);
                    var dot = new Rectangle(29, y + 12, 9, 9);
                    var label = new Rectangle(64, y + 5, 60, 23);
                    var line = new TextLineRegion { Text = "• Ready", Bounds = Rectangle.Union(dot, label) };
                    line.Words.Add(new TextWordRegion { Text = "•", Bounds = dot });
                    line.Words.Add(new TextWordRegion { Text = "Ready", Bounds = label });
                    result.Lines.Add(line);
                }
            }
            change?.Invoke(page, result);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.ProtectStatusPills(result, page, default);
            OcrFontProof.ProtectStatusPills(result, page, default);
            return result;
        }
    }
}
