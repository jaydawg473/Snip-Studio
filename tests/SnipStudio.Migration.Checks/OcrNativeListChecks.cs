using System.Drawing;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckOcrNativeList()
    {
        CheckCompactActivityLog();
        CheckLightEditorList();
        CheckListSpacing();
        string[] rows =
        [
            "19:03:59 [OK] Open rack_188.ini",
            "19:04:00 [OK] Sync 0047 to shelf-12",
            "19:04:01 [WAIT] Read #87 (L2)",
            "19:04:01 [OK] Sync 0048 to shelf-12",
            "19:04:02 [OK] Close rack_188.ini"
        ];
        using var font = new Font("Cascadia Mono", 15, GraphicsUnit.Pixel);
        if (font.Name != "Cascadia Mono") return;
        using var image = new Bitmap(490, 146);
        var paper = Color.FromArgb(32, 35, 40);
        var ink = Color.FromArgb(221, 228, 236);
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine;
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Gray, 0, 0, 489, 145);
            using var brush = new SolidBrush(paper);
            g.FillRectangle(brush, 2, 2, 469, 142);
            g.FillRectangle(Brushes.Gainsboro, 472, 2, 16, 142);
            for (int i = 0; i < rows.Length; i++)
                TextRenderer.DrawText(g, rows[i], font, new Point(4, 2+i*20), ink, paper, flags);
        }
        static TextRecognitionResult Native()
        {
            var read = new TextRecognitionResult { Available = true, Text = "fragmented", RawText = "native" };
            for (int i = 0; i < 5; i++)
                read.Lines.Add(new TextLineRegion { Text = "19:O4.", Bounds = new Rectangle(6, 9+i*20, 47, 9) });
            for (int i = 0; i < 5; i++)
                read.Lines.Add(new TextLineRegion { Text = "[OK]", Bounds = new Rectangle(88, 9+i*20, 30, 9) });
            read.ProtectedGraphics.Add(new Rectangle(6, 49, 12, 8));
            return read;
        }
        var result = Native();
        Check(OcrFontProof.TryReadMonoRows(result, image, default) &&
            result.Text == string.Join(Environment.NewLine, rows) && result.RawText == "native" &&
            result.Lines.Select(l => l.Text).SequenceEqual(rows) && result.ProtectedGraphics.Count == 0 &&
            result.Lines[1].Words.Last().Text == "shelf-12" && result.Lines[1].Words.Last().Bounds.Top >= 22 &&
            result.Lines[1].Words.Last().Bounds.Right <= 471,
            "A framed native log must restore missing text and timestamp fragments in exact row order");
        var protectedRead = Native();
        protectedRead.ProtectedGraphics.Add(new Rectangle(94, 9, 14, 9));
        Check(!OcrFontProof.TryNativeList(protectedRead, image, default) &&
            protectedRead.Text == "fragmented" && protectedRead.ProtectedGraphics.Count == 2,
            "A protected nonnumeric mark cannot be removed by reading a native list");
        var damaged = Native();
        image.SetPixel(440, 54, ink);
        Check(!OcrFontProof.TryNativeList(damaged, image, default) && damaged.Text == "fragmented" &&
            damaged.Lines.Count == 10 && damaged.ProtectedGraphics.Count == 1,
            "A stray mark must reject the complete list proof without partial changes");
    }

    private static void CheckListSpacing()
    {
        using var font = new Font("Consolas", 15, GraphicsUnit.Pixel);
        string[] rows = ["Status: ready", "Log 27: warning", "Found: 203   Lost: 1", "End: ok"];
        using var image = new Bitmap(380, 128);
        var read = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Gray, 0, 0, 379, 127);
            g.FillRectangle(Brushes.LightGray, 362, 2, 16, 124);
            for (int i = 0; i < rows.Length; i++)
            {
                int y = 3 + 18*i;
                TextRenderer.DrawText(g, rows[i], font, new Point(7, y), Color.Black, Color.White,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                read.Lines.Add(new TextLineRegion { Text = rows[i].Replace("   ", " "),
                    Bounds = new Rectangle(8, y+4, rows[i].Length*8-4, 10) });
            }
        }
        var number = new TextWordRegion { Text = "28:", Bounds = new Rectangle(38, 24, 25, 13) };
        read.Lines[1].Words.Add(number);
        read.ProtectedGraphics.Add(new Rectangle(40, 26, 18, 7));
        Check(!OcrFontProof.TryNativeList(read, image, default) && read.ProtectedGraphics.Count == 1,
            "An uncorroborated number cannot override a protected region");
        number.Text = "27:";
        Check(OcrFontProof.TryNativeList(read, image, default) && read.ProtectedGraphics.Count == 0 &&
            read.Lines.Select(l => l.Text).SequenceEqual(rows) && read.Lines[2].Words.Count == 4 &&
            read.Lines[2].Words[2].Bounds.Left >= 110,
            "A verified list retains an isolated multi-space gap and the next word's original position");
    }

    private static void CheckLightEditorList()
    {
        string[] rows = ["# Tasks", "- [x] Start review", "- [ ] Copy notes.txt", "- [ ] Finish indexing"];
        using var font = new Font("Courier New", 16, GraphicsUnit.Pixel);
        if (font.Name != "Courier New") return;
        using var image = new Bitmap(366, 134);
        var read = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Gray, 0, 0, 365, 133);
            g.FillRectangle(Brushes.LightGray, 348, 2, 16, 130);
            for (int i = 0; i < rows.Length; i++)
            {
                int y = i == 0 ? 3 : 3+(i+1)*18;
                TextRenderer.DrawText(g, rows[i], font, new Point(5, y), Color.Black, Color.White,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                read.Lines.Add(new TextLineRegion { Text = rows[i].Replace("[ ]", "[ J"),
                    Bounds = new Rectangle(9, y+4, i == 0 ? 59 : 159, 10) });
            }
        }
        var word = new TextWordRegion { Text = "indexing", Bounds = new Rectangle(135, 78, 80, 14) };
        read.Lines[^1].Words.Add(word);
        read.ProtectedGraphics.Add(new Rectangle(192, 82, 12, 8));
        image.SetPixel(348, 23, Color.Black);
        Check(!OcrFontProof.TryNativeList(read, image, default) && read.ProtectedGraphics.Count == 1,
            "An interrupted scrollbar rail cannot prove where the editor ends");
        image.SetPixel(348, 23, Color.LightGray);
        Check(OcrFontProof.TryReadMonoRows(read, image, default) &&
            read.Lines.Select(l => l.Text).SequenceEqual(rows) && read.ProtectedGraphics.Count == 0,
            "A white editor must preserve checked and unchecked literal brackets and verified word descenders");
    }

    private static void CheckCompactActivityLog()
    {
        using var font = new Font("Consolas", 13, GraphicsUnit.Pixel);
        if (font.Name != "Consolas") return;
        string[] rows =
        [
            "23:59:58.002 GET Fetch /queries/A-02",
            "23:59:59.119 GET Ready for 12 jobs",
            "00:00:00.123 PUT Writing log_001.txt",
            "00:00:01.450 PUT Saved file 1 of 3",
            "00:00:02.731 PUT Saved file 2 of 3",
            "00:00:03.875 PUT Saved file 3 of 3"
        ];
        using var image = new Bitmap(414, 128);
        var native = new TextRecognitionResult { Available = true };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Gray, 0, 0, 413, 127);
            g.FillRectangle(Brushes.Black, 2, 2, 391, 124);
            g.FillRectangle(Brushes.LightGray, 394, 2, 18, 124);
            for (int i = 0; i < rows.Length; i++)
            {
                // A blank physical row separates the midnight rollover.
                int offset = (i < 2 ? i : i+1) * 15;
                TextRenderer.DrawText(g, rows[i], font, new Point(6, 3+offset), Color.White, Color.Black,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                if (i != rows.Length-1)
                    native.Lines.Add(new TextLineRegion { Text = "23:59:5B.", Bounds = new Rectangle(6, 7+offset, 61, 8) });
                native.Lines.Add(new TextLineRegion { Text = rows[i][13..], Bounds = new Rectangle(98, 6+offset, 135, 11) });
            }
        }
        Check(OcrFontProof.TryReadMonoRows(native, image, default) &&
            native.Lines.Select(l => l.Text).SequenceEqual(rows) &&
            native.Lines[^1].Words[0].Text == "00:00:03.875" && native.Lines[^1].Words[0].Bounds.Left >= 5,
            "Compact log rows without code punctuation must retain complete timestamps and exact messages");
    }
}
