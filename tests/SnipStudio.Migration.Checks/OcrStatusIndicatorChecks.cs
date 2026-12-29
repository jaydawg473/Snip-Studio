using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrStatusIndicators()
    {
        foreach (int diameter in new[] { 15, 20 })
        {
            var read = Sample(diameter);
            Check(read.Text == string.Join(Environment.NewLine, "Valve", "Ready", "Valve", "Ready") &&
                read.Lines.Select(l => l.Words.Single().Text).SequenceEqual(["Valve", "Ready", "Valve", "Ready"]) &&
                read.RawText == "Valve O Ready Valve o Ready" && read.RecoveryRawText == "alternate" &&
                read.ProtectedGraphics.Count == 2 && read.ProtectedGraphics[0].Contains(13, 18) &&
                read.ProtectedGraphics[1].Contains(13 + diameter - 1, 82 + diameter - 1),
                "Protect repeated drawn rings, retain duplicate labels and native evidence across two passes");
        }

        foreach (var kept in new[]
        {
            Sample(change: (image, _) => image.SetPixel(21, 19, Color.FromArgb(0, 128, 129))),
            Sample(change: (image, _) => image.SetPixel(21, 26, Color.Teal)),
            Sample(change: (_, r) => r.Lines[1].RecognitionClipBounds = new Rectangle(10, 14, 22, 21)),
            Sample(change: (_, r) => r.Lines[2].ExcludedGraphicBounds = new Rectangle(3, 5, 7, 8)),
            Sample(change: (_, r) => r.Lines[0].Bounds = new Rectangle(44, 17, 52, 12)),
            Sample(change: (_, r) => r.Lines[5].Bounds = new Rectangle(51, 93, 52, 11)),
            Sample(change: (_, r) => r.IsCodeLayout = true),
            Sample(change: (_, r) => r.TextAngle = 8),
            Sample(change: (_, r) => r.Lines[1].Text = r.Lines[1].Words[0].Text = "0"),
            Sample(change: (_, r) => r.Lines[1].Text = r.Lines[1].Words[0].Text = "[ ]"),
            Sample(change: (image, _) =>
            {
                using var g = Graphics.FromImage(image);
                using var font = new Font("Segoe UI", 19, GraphicsUnit.Pixel);
                foreach (int y in new[] { 18, 82 })
                {
                    g.FillRectangle(Brushes.White, 10, y - 3, 23, 22);
                    g.DrawString("O", font, Brushes.Teal, 10, y - 5);
                }
            }),
            Sample(change: (image, _) =>
            {
                using var g = Graphics.FromImage(image);
                foreach (int y in new[] { 18, 82 })
                {
                    g.FillRectangle(Brushes.Teal, 13, y, 15, 15);
                    g.FillRectangle(Brushes.White, 15, y + 2, 11, 11);
                }
            })
        })
            Check(kept.Lines.Count == 6 && kept.ProtectedGraphics.Count == 0 &&
                kept.Text == string.Join(Environment.NewLine, kept.Lines.Select(l => l.Text)),
                "An isolated, damaged, clipped or misaligned indicator cannot authorize dropping a letter or checkbox");

        var protectedRead = Sample(change: (_, r) => r.ProtectedGraphics.Add(new Rectangle(14, 21, 5, 6)));
        Check(protectedRead.Lines.Count == 6 && protectedRead.ProtectedGraphics.Count == 1,
            "Existing protected graphics prevent reuse of their pixels as ring evidence");

        static TextRecognitionResult Sample(int diameter = 15, Action<Bitmap, TextRecognitionResult>? change = null)
        {
            using var page = new Bitmap(192, 132);
            var result = new TextRecognitionResult
            {
                Available = true, RawText = "Valve O Ready Valve o Ready", RecoveryRawText = "alternate"
            };
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                foreach (int y in new[] { 18, 82 })
                {
                    g.FillEllipse(Brushes.Teal, 13, y, diameter, diameter);
                    g.FillEllipse(Brushes.White, 15, y + 2, diameter - 4, diameter - 4);
                    g.DrawString("Valve", font, Brushes.Black, 44, y - 9);
                    g.DrawString("Ready", font, Brushes.Gray, 44, y + diameter - 7);
                    Add("Valve", new(44, y - 6, 52, 11));
                    Add(y == 18 ? "O" : "o", new(13.5f, y + .5f, diameter, diameter));
                    Add("Ready", new(44, y + diameter - 4, 52, 11));
                }
            }
            change?.Invoke(page, result);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.ProtectStatusIndicators(result, page, default);
            OcrFontProof.ProtectStatusIndicators(result, page, default);
            return result;

            void Add(string text, RectangleF box)
            {
                var line = new TextLineRegion { Text = text, Bounds = box };
                line.Words.Add(new TextWordRegion { Text = text, Bounds = box });
                result.Lines.Add(line);
            }
        }
    }
}
