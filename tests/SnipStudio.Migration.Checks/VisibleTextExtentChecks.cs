using System.Drawing;
using System.Drawing.Imaging;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckVisibleTextExtent()
    {
        foreach (bool dark in new[] { false, true })
        {
            using var image = new Bitmap(807, 760, dark ? PixelFormat.Format32bppRgb : PixelFormat.Format32bppArgb);
            using var font = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
            var background = dark ? Color.FromArgb(24, 28, 31) : Color.White;
            var ink = dark ? Brushes.White : Brushes.Black;
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(background);
                g.DrawString("Starts in the selected 807 x 180 strip", font, ink, 12, 24);
                g.DrawLine(Pens.Gray, 797, 10, 797, 748);
                g.DrawLine(Pens.Gray, 12, 285, 760, 285);
                g.FillRectangle(ink, 150, 354, 2, 16);
            }
            Check(VisibleTextExtent.FindBottom(image, 180) == 180,
                "A blank remainder with horizontal and vertical edges and a caret keeps the original height");
            using (var g = Graphics.FromImage(image))
            {
                g.DrawString("Second paragraph", font, ink, 12, 312);
                g.DrawString("A line after another paragraph gap", font, ink, 12, 400);
                g.DrawString("Last visible line 0007", font, ink, 403, 510);
                g.DrawLine(Pens.Gray, 6, 636, 780, 636);
                g.DrawString("Compose a message", font, ink, 50, 674);
            }
            int bottom = VisibleTextExtent.FindBottom(image, 180);
            Check(bottom is >= 528 and <= 550, "Include the final paragraph with a margin but exclude the separated input area");
            Check(VisibleTextExtent.FindBottom(image, 520) == bottom,
                "A selection ending inside the last line includes the rest of that line");
            Check(VisibleTextExtent.FindBottom(image, 580) == 580 && VisibleTextExtent.FindBottom(image, 760) == 760,
                "Neither a separated footer nor a full-height selection causes expansion");
        }

        using var chat = new Bitmap(890, 848);
        using (var g = Graphics.FromImage(chat))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.LightGray, 22, 690, 740, 60);
            for (int x = 32; x < 330; x += 10)
                g.FillRectangle(Brushes.Black, x, 804, 3, 14);
        }
        Check(VisibleTextExtent.FindBottom(chat, 411) == 825,
            "A wide message near the bottom does not cut off the next line as a footer");
        using var large = new Bitmap(1960, 1536);
        using (var g = Graphics.FromImage(large))
        {
            g.Clear(Color.White);
            // Exact stroke coordinates check the exclusive bottom and bounds,
            // independent of the installed fonts and rasterizer.
            for (int y = 340; y <= 1370; y += 32)
                for (int x = 1750; x <= 1900; x += 9)
                    g.FillRectangle(Brushes.DarkBlue, x, y, 3, 18);
        }
        Check(VisibleTextExtent.FindBottom(large, 300) == 1364 + 18 + 9,
            "A large page preserves the last right-aligned text band and its lower margin");
        using (var g = Graphics.FromImage(large))
            for (int x = 30; x <= 170; x += 10) g.FillRectangle(Brushes.Black, x, 1526, 3, 10);
        Check(VisibleTextExtent.FindBottom(large, 300) == 1536,
            "A last line touching the pane edge is included without extending past the image");
        Expect<ArgumentOutOfRangeException>(() => VisibleTextExtent.FindBottom(large, 1537),
            "Reject a selection taller than the supplied pane");
    }
}
