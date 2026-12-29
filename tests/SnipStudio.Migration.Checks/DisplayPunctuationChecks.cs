using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckDisplayPunctuation()
    {
        Confirm("Account | Activity", "Account I Activity", "Segoe UI Semibold", 22);
        Confirm("Item | Owner", "Item 1 Owner", "Segoe UI Semibold", 24);
        Confirm("Last “winter,” she said.", "Last \"winter,\" she said.", "Georgia", 25);
        Confirm("One I remember", "One I remember", "Segoe UI Semibold", 22);
        Confirm("Ask \"when?\" again.", "Ask \"when?\" again.", "Georgia", 24);
        Confirm("Account | Activity", "Account I Activity", "Segoe UI Semibold", 22, protect: true);
        Confirm("Fresh “air” today.", "Fresh \"air\" today.", "Georgia", 23, damage: true);

        static void Confirm(string printed, string recognized, string family, int px,
            bool protect = false, bool damage = false)
        {
            using var image = new Bitmap(510, 65);
            using var font = new Font(family, px, GraphicsUnit.Pixel);
            using var format = OcrFontProof.CreateProofFormat(StringFormatFlags.NoWrap);
            using var brush = new SolidBrush(Color.FromArgb(42, 53, 65));
            Color background = Color.FromArgb(254, 252, 244);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(background);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.DrawString(printed, font, brush, 14, 10, format);
            }
            var line = new TextLineRegion { Text = recognized };
            var tokens = recognized.Split(' ');
            var gaps = new List<(int X, int Width)>();
            int last = -1;
            var ink = Rectangle.Empty;
            for (int x = 0; x < image.Width; x++)
            for (int y = 0; y < image.Height; y++)
            {
                if (image.GetPixel(x, y).G == background.G) continue;
                if (last >= 0 && x - last > 1) gaps.Add((last + 1, x - last - 1));
                var dot = new Rectangle(x, y, 1, 1);
                ink = ink.IsEmpty ? dot : Rectangle.Union(ink, dot);
                last = x;
            }
            line.Bounds = ink;
            int left = ink.Left;
            foreach (int right in gaps.OrderByDescending(gap => gap.Width).Take(tokens.Length - 1)
                .Select(gap => gap.X + gap.Width / 2).Order().Append(ink.Right))
            {
                var bounds = Rectangle.Empty;
                for (int x = left; x < right; x++)
                for (int y = ink.Top; y < ink.Bottom; y++)
                    if (image.GetPixel(x, y).G != background.G)
                    {
                        var dot = new Rectangle(x, y, 1, 1);
                        bounds = bounds.IsEmpty ? dot : Rectangle.Union(bounds, dot);
                    }
                line.Words.Add(new TextWordRegion { Text = tokens[line.Words.Count], Bounds = bounds });
                left = right;
            }
            var result = new TextRecognitionResult { Available = true, RawText = recognized, Text = recognized };
            result.Lines.Add(line);
            if (protect) result.ProtectedGraphics.Add(line.Words[1].Bounds);
            if (damage) image.SetPixel(ink.Right - 2, ink.Top + 1, Color.Red);
            var before = line.Words.Select(w => w.Bounds).ToArray();
            OcrFontProof.RecoverDisplayPunctuation(result, image, CancellationToken.None);
            string expected = protect || damage ? recognized : printed;
            Check(result.Text == expected && line.Text == expected && result.RawText == recognized &&
                line.Words.Select(w => w.Text).SequenceEqual(expected.Split(' ')) &&
                line.Words.Select(w => w.Bounds).SequenceEqual(before),
                $"Display punctuation requires unique full-line color evidence ({printed}, protected={protect}, damaged={damage})");
        }
    }
}
