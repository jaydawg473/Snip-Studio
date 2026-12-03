using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckCaptureDelayHud(string output)
    {
        using var hud = new CaptureDelayHud(3);
        Control row = hud.Controls.OfType<TableLayoutPanel>().Single();
        var prompt = (Label)row.Controls["CaptureDelayPrompt"]!;
        var countdown = (Label)row.Controls["CaptureDelayRemaining"]!;
        var cancel = (Button)row.Controls["CaptureDelayCancel"]!;
        Control[] children = [prompt, countdown, cancel];
        // WinForms asks GetClientRect for a native handle before painting a
        // background. Hidden controls do not create their handles recursively.
        _ = hud.Handle;
        _ = row.Handle;
        foreach (Control control in children) _ = control.Handle;
        hud.PerformLayout();
        row.PerformLayout();

        Check(!hud.Visible && !hud.ShowInTaskbar && hud.TopMost && hud.FormBorderStyle == FormBorderStyle.None,
            "The capture countdown is a floating strip without a standard dialog caption");
        Check(hud.ClientSize.Height * 96.0 / hud.DeviceDpi <= 60 &&
              hud.ClientSize.Width * 96.0 / hud.DeviceDpi <= 320,
            "The capture countdown occupies one compact row at the window's DPI");
        Check(row.ClientRectangle.Contains(prompt.Bounds) && row.ClientRectangle.Contains(countdown.Bounds) &&
              row.ClientRectangle.Contains(cancel.Bounds) && prompt.Right <= countdown.Left && countdown.Right <= cancel.Left &&
              cancel.Top < prompt.Bottom && cancel.Bottom > prompt.Top && cancel.Top < countdown.Bottom && cancel.Bottom > countdown.Top,
            "The capture prompt, time, and Cancel button fit on the same row without overlapping");
        Check(prompt.Text == "Capture in" && countdown.Text == "3 s" && countdown.AccessibleName == "3 seconds until capture" &&
              cancel.Text == "Cancel" && cancel.AccessibleName == "Cancel capture" && cancel.TabStop && hud.CancelButton == cancel,
            "The capture countdown and its keyboard-reachable Cancel button have descriptive accessible names");
        hud.SetSeconds(10);
        Size twoDigits = TextRenderer.MeasureText(countdown.Text, countdown.Font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding);
        Check(countdown.Text == "10 s" && countdown.AccessibleName == "10 seconds until capture" &&
              twoDigits.Width <= countdown.ClientSize.Width && twoDigits.Height <= countdown.ClientSize.Height,
            "A two-digit countdown fits its allotted space and updates its accessible name");
        hud.SetSeconds(1);
        Check(countdown.Text == "1 s" && countdown.AccessibleName == "1 second until capture",
            "The last second uses a singular accessible announcement");
        hud.SetSeconds(3);

        using var rendered = new Bitmap(hud.ClientSize.Width, hud.ClientSize.Height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(rendered))
        {
            // Hidden WinForms controls do not reliably composite their HWND
            // backgrounds. Paint each control at its own device origin before
            // compositing, since its text renderer can use the raw GDI context.
            PaintControl(graphics, hud, Point.Empty);
            PaintControl(graphics, row, row.Location);
            foreach (Control control in children)
            {
                Rectangle area = control.Bounds;
                area.Offset(row.Location);
                PaintControl(graphics, control, area.Location);
            }
        }
        using var clipped = new Bitmap(rendered.Width, rendered.Height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(clipped))
        {
            graphics.Clip = hud.Region!;
            graphics.DrawImageUnscaled(rendered, 0, 0);
        }
        clipped.Save(Path.Combine(output, "capture-delay-preview.png"), ImageFormat.Png);
        foreach (Control control in children)
        {
            Rectangle area = control.Bounds;
            area.Offset(row.Location);
            Check(HasDistinctPixels(rendered, area), $"The preview includes rendered content for {control.Name}");
        }
        Point surfacePoint = new(row.Left + row.Padding.Left / 2, row.Top + row.ClientSize.Height / 2);
        Point timerPoint = new(row.Left + countdown.Left + 1, row.Top + countdown.Top + countdown.Height / 2);
        int actualSurface = rendered.GetPixel(surfacePoint.X, surfacePoint.Y).ToArgb();
        int actualTimer = rendered.GetPixel(timerPoint.X, timerPoint.Y).ToArgb();
        int expectedSurface = row.BackColor.ToArgb();
        int expectedTimer = countdown.BackColor.ToArgb();
        Check(actualSurface == expectedSurface,
            $"The preview includes the countdown surface color at {surfacePoint}: expected {expectedSurface:X8}, got {actualSurface:X8}");
        Check(actualTimer == expectedTimer && expectedTimer != expectedSurface,
            $"The countdown badge uses its distinct background color at {timerPoint}: expected {expectedTimer:X8}, got {actualTimer:X8}");

        typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cancel, [EventArgs.Empty]);
        Check(hud.CancelRequested, "Clicking Cancel stops the capture countdown");

        using var escape = new CaptureDelayHud(3);
        Message key = Message.Create(escape.Handle, 0x0100, (nint)Keys.Escape, 0);
        bool handled = (bool)typeof(CaptureDelayHud).GetMethod("ProcessCmdKey", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(escape, [key, Keys.Escape])!;
        Check(handled && escape.CancelRequested, "Escape stops the capture countdown through its keyboard handler");

        using var finished = new CaptureDelayHud(1);
        _ = finished.Handle;
        finished.FinishAndClose();
        Check(finished.IsDisposed && !finished.CancelRequested, "The countdown closes at completion without canceling capture");

        static void PaintControl(Graphics destination, Control control, Point position)
        {
            // Native GDI paints opaque colors without consistently setting an
            // alpha channel. Preserve that raster as RGB until the final clip.
            using var image = new Bitmap(control.ClientSize.Width, control.ClientSize.Height, PixelFormat.Format32bppRgb);
            using (Graphics source = Graphics.FromImage(image))
            using (var paint = new PaintEventArgs(source, control.ClientRectangle))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                control.GetType().GetMethod("OnPaintBackground", flags)!.Invoke(control, [paint]);
                control.GetType().GetMethod("OnPaint", flags)!.Invoke(control, [paint]);
            }
            destination.DrawImageUnscaled(image, position);
        }

        static bool HasDistinctPixels(Bitmap image, Rectangle bounds)
        {
            Rectangle content = Rectangle.Inflate(bounds, -2, -2);
            Color first = image.GetPixel(content.Left, content.Top);
            for (int y = content.Top; y < content.Bottom; y++)
                for (int x = content.Left; x < content.Right; x++)
                    if (image.GetPixel(x, y) != first) return true;
            return false;
        }
    }
}
