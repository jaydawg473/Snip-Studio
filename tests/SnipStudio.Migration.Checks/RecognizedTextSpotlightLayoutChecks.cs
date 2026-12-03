using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckRecognizedTextSpotlightLayout(string output)
    {
        OcrLineSnapshot filename = Row(0, ".camera-viewer-shortcuts", new(39, 5, 138, 10));
        OcrLineSnapshot firstDate = Row(1, "11/23/2026 4:38 PM", new(278, 4, 103, 12));
        OcrLineSnapshot shortLabel = Row(2, "cs", new(39, 43, 13, 6));
        OcrLineSnapshot secondDate = Row(3, "11/23/2026 4:38 PM", new(278, 40, 103, 11));
        OcrLineSnapshot dateMissing = Row(4, "libvlc", new(39, 70, 16, 6));
        OcrLineSnapshot heading = Row(5, "A larger heading", new(39, 109, 170, 24));
        List<OcrBounds> explorer = RecognizedTextSpotlightLayout.CreateAreas(
            [filename, firstDate, shortLabel, secondDate, dateMissing, heading], 404, 160);
        Check(explorer.Count == 6 && explorer.Take(5).All(area => area.Height == 20) && explorer[5].Height == 32,
            "Explorer text uses a larger common reveal height while a larger type size retains its own band");
        Check(explorer[0].Y == explorer[1].Y && explorer[2].Y == explorer[3].Y,
            "Independently recognized file and date cells share exactly one reveal-band baseline");
        Check(explorer[0].X == 36 && explorer[0].X + explorer[0].Width == 180 && explorer[1].X == 275,
            "The original horizontal padding leaves icon pixels and wide column gutters under the scrim");
        Check(filename.Words[0].Bounds == new OcrBounds(39, 5, 138, 10) &&
              shortLabel.Words[0].Bounds == new OcrBounds(39, 43, 13, 6) &&
              secondDate.Words[0].Text == firstDate.Words[0].Text,
            "Reveal padding leaves the word geometry and duplicate recognition intact");

        OcrLineSnapshot file = Row(0, "Sample 0007.dll", new(35, 18, 110, 12));
        OcrLineSnapshot date = Row(1, "12/02/2026", new(358, 18, 59, 12));
        OcrLineSnapshot time = Row(2, "9:56", new(431, 18, 22, 12));
        OcrLineSnapshot period = Row(3, "AM", new(466, 18, 15, 12));
        OcrLineSnapshot nextDate = Row(4, "12/02/2026", new(358, 32, 59, 12));
        OcrLineSnapshot nextTime = Row(5, "2:45", new(431, 32, 22, 12));
        OcrLineSnapshot nextPeriod = Row(6, "PM", new(466, 32, 15, 12));
        OcrLineSnapshot[] fragments = [file, date, time, period, nextDate, nextTime, nextPeriod];

        List<OcrBounds> joined = RecognizedTextSpotlightLayout.CreateAreas(fragments, 738, 60);
        Check(joined.Count == 3 && Reveals(joined, 424, 24) && Reveals(joined, 459, 24) &&
              Reveals(joined, 424, 38) && Reveals(joined, 459, 38),
            "Fragmented date, time, and AM or PM runs make one continuous highlight per Explorer cell");
        Check(!Reveals(joined, 26, 24) && !Reveals(joined, 284, 24) && !Reveals(joined, 424, 31),
            "Highlight joins leave file icons, the status column, and the space between nearby rows dim");
        Check(fragments.All(line => joined.Any(area => Contains(area, line.Words[0].Bounds))) &&
              date.Words[0].Bounds == new OcrBounds(358, 18, 59, 12) &&
              time.Words[0].Bounds == new OcrBounds(431, 18, 22, 12) &&
              nextDate.Text == date.Text,
            "Closing gaps between words keeps recognized ink, original hit bounds, and duplicate dates");

        OcrBounds inlineIcon = new(421, 19, 6, 10);
        List<OcrBounds> protectedAreas = RecognizedTextSpotlightLayout.CreateAreas(fragments, 738, 60, [inlineIcon]);
        Check(!Reveals(protectedAreas, 424, 24) && Reveals(protectedAreas, 459, 24) &&
              Reveals(protectedAreas, 424, 38) &&
              fragments.All(line => protectedAreas.Any(area => Contains(area, line.Words[0].Bounds))),
            "A protected icon blocks only its own gap while nearby text and the next row remain visible");

        List<OcrBounds> tight = RecognizedTextSpotlightLayout.CreateAreas(
            [Row(0, "Top", new(-1, -2, 5, 7)), Row(1, "Middle", new(3, 9, 8, 5)),
             Row(2, "Bottom", new(27, 19, 6, 8)), Row(3, "Outside", new(40, 0, 5, 5)),
             Row(4, "", new(7, 4, 2, 2)), Row(5, "Invalid", new(0, double.NaN, 10, 10))], 30, 25);
        Check(tight.Count == 3 && tight[0].X == 0 && tight[0].Y == 0 &&
              tight[2].X + tight[2].Width == 30 && tight[2].Y + tight[2].Height == 25,
            "The visual padding clips to the image and ignores empty, invalid, and off-image words");
        Check(tight[0].Y + tight[0].Height < tight[1].Y && tight[1].Y + tight[1].Height < tight[2].Y &&
              tight[1].Y <= 9 && tight[1].Y + tight[1].Height >= 14,
            "Crowded rows keep separate reveal bands while their original word pixels stay visible");
        Check(RecognizedTextSpotlightLayout.CreateAreas([filename], 0, 160).Count == 0,
            "A missing image has no recognized-text reveal bands");
        List<OcrBounds> narrowColumns = RecognizedTextSpotlightLayout.CreateAreas(
            [Row(0, "Status", new(220, 7, 34, 12)), Row(1, "Date modified", new(274, 7, 78, 12))], 400, 30);
        Check(narrowColumns.Count == 2 && !Reveals(narrowColumns, 264, 13),
            "Compact neighboring headers keep their column gutter");

        SavePreview(output);

        static OcrLineSnapshot Row(int index, string text, OcrBounds source) =>
            new(index, text, source, [new OcrWordSnapshot(text, source)]);

        static bool Reveals(IEnumerable<OcrBounds> areas, double x, double y) =>
            areas.Any(area => x >= area.X && x < area.X + area.Width && y >= area.Y && y < area.Y + area.Height);

        static bool Contains(OcrBounds area, OcrBounds ink) =>
            area.X <= ink.X && area.Y <= ink.Y &&
            area.X + area.Width >= ink.X + ink.Width && area.Y + area.Height >= ink.Y + ink.Height;

        static void SavePreview(string output)
        {
            const int width = 588, height = 115;
            using var image = new Bitmap(width, height);
            using Graphics graphics = Graphics.FromImage(image);
            using var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
            using var selected = new SolidBrush(Color.FromArgb(212, 231, 252));
            using var ink = new SolidBrush(Color.FromArgb(28, 42, 56));
            using var status = new SolidBrush(Color.FromArgb(16, 110, 194));
            using var edge = new Pen(Color.FromArgb(225, 232, 240));
            var words = new List<OcrLineSnapshot>();

            graphics.Clear(Color.White);
            graphics.FillRectangle(selected, 8, 55, width - 16, 26);
            graphics.DrawLine(edge, 8, 25, width - 8, 25);
            foreach (int x in new[] { 210, 262, 420, 522 })
                graphics.DrawLine(edge, x, 3, x, 22);

            Text("Name", 34, 7, 30);
            Text("Status", 220, 7, 34);
            Text("Date modified", 274, 7, 78);
            Text("Type", 430, 7, 28);
            Text("Size", 535, 7, 25);
            FileRow("Sample 0007.dll", "9:56", "AM", "40 KB", 33);
            FileRow("Preview 0024.dll", "2:45", "PM", "1,023 KB", 61);
            FileRow("Reference 0015.dll", "1:36", "AM", "368 KB", 89);

            using var dimmed = new Region(new Rectangle(0, 0, width, height));
            foreach (OcrBounds band in RecognizedTextSpotlightLayout.CreateAreas(words, width, height))
                dimmed.Exclude(new RectangleF((float)band.X, (float)band.Y, (float)band.Width, (float)band.Height));
            using var scrim = new SolidBrush(Color.FromArgb(72, 7, 16, 38));
            graphics.FillRegion(scrim, dimmed);
            image.Save(Path.Combine(output, "ocr-reveal-preview.png"), ImageFormat.Png);

            void FileRow(string name, string minute, string period, string size, int y)
            {
                graphics.DrawRectangle(edge, 17, y + 2, 8, 11);
                graphics.DrawString("↻", font, status, 233, y);
                Text(name, 34, y, 117);
                Text("12/02/2026", 274, y, 63);
                Text(minute, 351, y, 23);
                Text(period, 388, y, 19);
                Text("Application", 430, y, 75);
                Text(size, 535, y, 41);
            }

            void Text(string value, int x, int y, int span)
            {
                graphics.DrawString(value, font, ink, x, y);
                words.Add(Row(words.Count, value, new OcrBounds(x, y, span, 12)));
            }
        }
    }
}
