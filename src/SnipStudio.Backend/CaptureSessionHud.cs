#nullable enable
using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SnipStudio.WinUI.Backend;

// Transient native desktop HUDs belong to the capture STA only.
// The editor and options remain WinUI. No legacy MainForm dependency.
internal sealed class CaptureSessionHud : Form
{
    private readonly Rectangle captureRegion;
    private readonly CancellationTokenSource cancellation;
    private readonly Label progress = new();
    private readonly Label status = new();
    private bool closingAllowed;
    internal bool FinishRequested { get; private set; }
    internal bool IsOutsideCapture
    {
        get { Rectangle occupied = Bounds; occupied.Inflate(16, 16); return !occupied.IntersectsWith(captureRegion); }
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var value = base.CreateParams; value.ExStyle |= 0x08000008; return value; } // WS_EX_NOACTIVATE | WS_EX_TOPMOST
    }

    internal CaptureSessionHud(Rectangle region, CancellationTokenSource cancellation)
    {
        captureRegion = region;
        this.cancellation = cancellation;
        Text = "Scrolling capture — Snip Studio";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = SystemFonts.MessageBoxFont;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(440, 160);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        progress.AutoSize = true;
        progress.Text = "Preparing scrolling capture…";
        progress.AccessibleName = "Captured views and image height";
        progress.Margin = new Padding(0, 0, 0, 8);
        status.Dock = DockStyle.Fill;
        status.Text = "Keep the selected window in front. Finish keeps the accepted portion; Esc cancels.";
        status.AccessibleName = "Scrolling capture status";
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty };
        var finish = new Button { Text = "Finish", AutoSize = true, MinimumSize = new Size(112, 32), AccessibleName = "Finish and review captured content" };
        var cancel = new Button { Text = "Cancel (Esc)", AutoSize = true, MinimumSize = new Size(112, 32), AccessibleName = "Cancel scrolling capture" };
        finish.MouseDown += (_, args) => { if (args.Button == MouseButtons.Left) FinishRequested = true; };
        finish.Click += (_, _) => FinishRequested = true;
        cancel.MouseDown += (_, args) => { if (args.Button == MouseButtons.Left) cancellation.Cancel(); };
        cancel.Click += (_, _) => cancellation.Cancel();
        actions.Controls.Add(finish);
        actions.Controls.Add(cancel);
        layout.Controls.Add(progress, 0, 0);
        layout.Controls.Add(status, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout);
        PlaceOutsideRegion();
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        ConfigureCaptureFeedback(Handle);
    }

    internal static void ConfigureCaptureFeedback(nint handle)
    {
        int disabled = 1;
        _ = DwmSetWindowAttribute(handle, 3, ref disabled, sizeof(int));
        // Optional defense in depth. Overlapping HUDs are hidden for every
        // frame regardless of whether this Windows version accepts WDA_EXCLUDEFROMCAPTURE.
        _ = SetWindowDisplayAffinity(handle, 0x11);
    }

    private void PlaceOutsideRegion()
    {
        var target = Screen.FromRectangle(captureRegion);
        foreach (Screen screen in Screen.AllScreens.OrderByDescending(display => display.DeviceName == target.DeviceName))
        {
            Rectangle area = screen.WorkingArea;
            Point[] locations = [new(area.Left + 12, area.Top + 12), new(area.Right - Width - 12, area.Top + 12),
                new(area.Left + 12, area.Bottom - Height - 12), new(area.Right - Width - 12, area.Bottom - Height - 12)];
            foreach (Point location in locations)
            {
                Rectangle occupied = new(location, Size);
                occupied.Inflate(16, 16);
                if (area.Contains(new Rectangle(location, Size)) && !occupied.IntersectsWith(captureRegion))
                { Location = location; return; }
            }
        }
        Rectangle fallback = target.WorkingArea;
        Location = new Point(fallback.Left + 12, fallback.Top + 12);
    }

    internal void UpdateProgress(int frames, int height, string message)
    {
        if (IsDisposed) return;
        progress.Text = $"{frames:N0} view{(frames == 1 ? "" : "s")} · {height:N0} px high";
        status.Text = message + "  Finish keeps the accepted portion; Esc cancels.";
    }
    internal void FinishAndClose() { closingAllowed = true; Close(); }
    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (!closingAllowed && !cancellation.IsCancellationRequested) cancellation.Cancel();
        base.OnFormClosing(args);
    }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}

// Only the rim is a window. Leave the captured content unobstructed and
// hide the rim before the next target check, scroll or pixel read.
internal sealed class CaptureStripOutline : Form
{
    internal CaptureStripOutline()
    {
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.FromArgb(0, 120, 215);
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var value = base.CreateParams;
            // Form.TopMost replays an activating SetWindowPos during handle creation.
            // Set native styles instead, including on any DPI-driven recreation.
            value.ExStyle |= 0x08000000 | 0x00000020 | 0x00000008; // NOACTIVATE | TRANSPARENT | TOPMOST
            value.Style |= 0x08000000; // WS_DISABLED: the rim never accepts input.
            return value;
        }
    }

    protected override void OnHandleCreated(EventArgs args)
    {
        base.OnHandleCreated(args);
        CaptureSessionHud.ConfigureCaptureFeedback(Handle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (ClientSize.Height > 6)
            e.Graphics.DrawRectangle(Pens.White, 2, 2, ClientSize.Width - 5, ClientSize.Height - 5);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    internal bool IsShowing => IsHandleCreated && IsWindowVisible(Handle);

    internal async System.Threading.Tasks.Task FlashAsync(Rectangle strip, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Complete handle creation on the capture monitor before applying a
        // physical-pixel region. A later DPI transition can resize the window.
        Location = strip.Location;
        _ = Handle;
        Bounds = strip;
        var rim = new Region(ClientRectangle);
        var center = Rectangle.Inflate(ClientRectangle, -3, -3);
        if (center.Width > 0 && center.Height > 0) rim.Exclude(center);
        Region = rim;
        // Form.Show can promote a window when the app is in the background.
        // Explicitly preserve activation on both transitions.
        const uint noActivate = 0x0010, show = 0x0040, hide = 0x0080;
        const uint keepPosition = 0x0001 | 0x0002 | 0x0004; // NOSIZE | NOMOVE | NOZORDER
        try
        {
            if (!SetWindowPos(Handle, -1, strip.X, strip.Y, strip.Width, strip.Height, noActivate | show)) return;
            Update();
            await System.Threading.Tasks.Task.Delay(global::SnipStudio.ScrollingCaptureService.StripFeedbackMilliseconds, token);
        }
        finally
        {
            if (IsHandleCreated && !SetWindowPos(Handle, 0, 0, 0, 0, 0, keepPosition | noActivate | hide))
                DestroyHandle();
        }
    }
}

internal sealed class CaptureDelayHud : Form
{
    private readonly Screen display;
    private readonly Font countdownFont = new(SystemFonts.MessageBoxFont?.FontFamily ?? Control.DefaultFont.FontFamily, 11f, FontStyle.Bold);
    private readonly Label countdown = new();
    private bool closingAllowed;
    internal bool CancelRequested { get; private set; }

    internal CaptureDelayHud(int seconds)
    {
        display = Screen.FromPoint(Cursor.Position);
        bool highContrast = SystemInformation.HighContrast;
        Color surface = highContrast ? SystemColors.Window : Color.FromArgb(24, 35, 51);
        Color textColor = highContrast ? SystemColors.WindowText : Color.FromArgb(242, 246, 250);
        Color timerColor = highContrast ? SystemColors.HighlightText : Color.FromArgb(230, 242, 255);

        Text = "Capture countdown — Snip Studio";
        AccessibleName = "Capture countdown";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = SystemFonts.MessageBoxFont;
        ShowInTaskbar = false;
        TopMost = true;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(244, 48);
        BackColor = highContrast ? SystemColors.WindowText : Color.FromArgb(83, 103, 129);
        ForeColor = textColor;
        Padding = new Padding(1);
        DoubleBuffered = true;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = surface,
            Padding = new Padding(14, 5, 5, 5),
            ColumnCount = 3,
            RowCount = 1
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 55));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 67));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var prompt = new Label
        {
            Name = "CaptureDelayPrompt",
            Text = "Capture in",
            TextAlign = ContentAlignment.MiddleLeft,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        countdown.Name = "CaptureDelayRemaining";
        countdown.Dock = DockStyle.Fill;
        countdown.Margin = new Padding(0, 3, 7, 3);
        countdown.TextAlign = ContentAlignment.MiddleCenter;
        countdown.Font = countdownFont;
        countdown.BackColor = highContrast ? SystemColors.Highlight : Color.FromArgb(38, 65, 94);
        countdown.ForeColor = timerColor;
        SetSeconds(seconds);

        var cancel = new Button
        {
            Name = "CaptureDelayCancel",
            Text = "Cancel",
            AccessibleName = "Cancel capture",
            AccessibleDescription = "Escape cancels the countdown.",
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            FlatStyle = highContrast ? FlatStyle.System : FlatStyle.Flat,
            UseVisualStyleBackColor = highContrast,
            BackColor = highContrast ? SystemColors.Control : Color.FromArgb(36, 51, 70)
        };
        cancel.FlatAppearance.BorderSize = 0;
        cancel.Click += (_, _) => CancelCapture();
        CancelButton = cancel;

        layout.Controls.Add(prompt, 0, 0);
        layout.Controls.Add(countdown, 1, 0);
        layout.Controls.Add(cancel, 2, 0);
        Controls.Add(layout);
        PlaceCountdown();
    }

    internal void SetSeconds(int seconds)
    {
        string label = $"{seconds} s";
        if (countdown.Text == label) return;
        countdown.Text = label;
        countdown.AccessibleName = seconds == 1 ? "1 second until capture" : $"{seconds} seconds until capture";
    }

    internal void FinishAndClose()
    {
        closingAllowed = true;
        Close();
    }

    protected override void OnShown(EventArgs args)
    {
        base.OnShown(args);
        PlaceCountdown();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs args)
    {
        base.OnDpiChanged(args);
        UpdateWindowRegion();
        PlaceCountdown();
    }

    protected override void OnSizeChanged(EventArgs args)
    {
        base.OnSizeChanged(args);
        UpdateWindowRegion();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessCmdKey(ref message, keyData);
        CancelCapture();
        return true;
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (!closingAllowed) CancelRequested = true;
        base.OnFormClosing(args);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) countdownFont.Dispose();
    }

    private void CancelCapture()
    {
        CancelRequested = true;
        Close();
    }

    private void PlaceCountdown()
    {
        Rectangle area = display.WorkingArea;
        int topInset = Math.Min(Math.Max(0, area.Height - Height), 14 * DeviceDpi / 96);
        Location = new Point(area.Left + Math.Max(0, (area.Width - Width) / 2), area.Top + topInset);
    }

    private void UpdateWindowRegion()
    {
        int diameter = Math.Min(20 * DeviceDpi / 96, Math.Min(Width, Height));
        if (diameter <= 1) return;

        using var outline = new System.Drawing.Drawing2D.GraphicsPath();
        outline.AddArc(0, 0, diameter, diameter, 180, 90);
        outline.AddArc(Width - diameter, 0, diameter, diameter, 270, 90);
        outline.AddArc(Width - diameter, Height - diameter, diameter, diameter, 0, 90);
        outline.AddArc(0, Height - diameter, diameter, diameter, 90, 90);
        outline.CloseFigure();
        Region = new Region(outline);
    }
}
