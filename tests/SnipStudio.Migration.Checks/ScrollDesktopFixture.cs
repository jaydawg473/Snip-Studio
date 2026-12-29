using System;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

internal static partial class Program
{
    // The controller renders the same reference bitmap in its own process.
    internal static Bitmap CreateScrollDesktopPage()
    {
        var page = new Bitmap(911, 2397);
        using var graphics = Graphics.FromImage(page);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var heading = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var body = new Font("Segoe UI", 17, FontStyle.Regular, GraphicsUnit.Pixel);
        using var incoming = new SolidBrush(Color.FromArgb(236, 241, 246));
        using var outgoing = new SolidBrush(Color.FromArgb(219, 239, 255));
        string[] messages =
        [
            "Can you check the first row of the preview?",
            "The margin looks even on both sides.",
            "I added a longer note below the image.",
            "Which view shows the final line?",
            "The last tab has the full conversation.",
            "I saved a copy with the revised caption.",
            "Please compare the two highlighted rows."
        ];
        int[] gaps = [14, 29, 9, 53, 21, 12, 37, 18, 63];
        for (int i = 0, y = 8; y < page.Height; i++)
        {
            bool right = i % 2 != 0;
            int width = 504 + (i * 83) % 249;
            int x = right ? page.Width - width - 22 : 22;
            int height = 72 + (i * 13) % 21;
            graphics.FillRectangle(right ? outgoing : incoming, x, y, width, height);
            graphics.FillEllipse(right ? Brushes.Teal : Brushes.SteelBlue, x + 14, y + 12, 16, 16);
            string author = right ? "Morgan" : "Sam";
            graphics.DrawString($"{author}    Message {i + 1:D2}", heading, Brushes.MidnightBlue, x + 38, y + 9);
            graphics.DrawString(messages[i % messages.Length], body, Brushes.Black, x + 12, y + 36);
            y += height + gaps[i % gaps.Length];
        }
        return page;
    }

    private static void AddBottomMarker(Bitmap page)
    {
        using var g = Graphics.FromImage(page);
        g.FillRectangle(Brushes.White, 0, page.Height - 94, page.Width, 94);
        using var font = new Font("Segoe UI", 17, FontStyle.Regular, GraphicsUnit.Pixel);
        g.DrawString("Last visible message 0007", font, Brushes.Black, 84, page.Height - 55);
    }

    private static int RunScrollDesktopFixture(int margin, bool atBottom = false)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var page = CreateScrollDesktopPage();
        if (atBottom) AddBottomMarker(page);
        using var form = new ScrollDesktopForm(page, margin, atBottom);
        using var timeout = new System.Windows.Forms.Timer { Interval = 75_000 };
        timeout.Tick += (_, _) => form.Close();
        form.Shown += (_, _) =>
        {
            // Set physical dimensions again after non-client DPI adjustments.
            form.ClientSize = new Size(page.Width + 2 * margin, 794 + 2 * margin);
            Rectangle area = Screen.PrimaryScreen!.WorkingArea;
            form.Location = new Point(area.Left + (area.Width - form.Width) / 2,
                                      area.Top + (area.Height - form.Height) / 2);
            form.Refresh();
            timeout.Start();
            Point origin = form.PointToScreen(new Point(margin, margin));
            Console.WriteLine($"READY {form.Handle} {origin.X} {origin.Y}");
            Console.Out.Flush();
        };
        Application.Run(form);
        return 0;
    }

    private sealed class ScrollDesktopForm : Form
    {
        private readonly Bitmap page;
        private int offset;
        private readonly int margin;

        internal ScrollDesktopForm(Bitmap page, int margin, bool atBottom)
        {
            this.page = page;
            if (atBottom) offset = page.Height - 794;
            this.margin = margin;
            Text = "Snip Studio synthetic scrolling page";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            Location = Screen.PrimaryScreen!.WorkingArea.Location;
            ClientSize = new Size(page.Width + 2 * margin, 794 + 2 * margin);
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SetClip(new Rectangle(margin, margin, page.Width, 794));
            e.Graphics.DrawImageUnscaled(page, margin, margin - offset);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEWHEEL = 0x020A;
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = unchecked((short)(m.WParam.ToInt64() >> 16));
                offset = Math.Clamp(offset - delta, 0, page.Height - 794);
                Invalidate();
                Update();
                m.Result = 0;
                return;
            }
            base.WndProc(ref m);
        }
    }
}
