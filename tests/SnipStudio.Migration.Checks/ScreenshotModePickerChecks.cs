using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using SnipStudio;

internal static partial class Program
{
    private static void CheckScreenshotModePicker(string output)
    {
        Rectangle desktopBounds = new(-480, -40, 960, 240);
        using Bitmap desktop = new(desktopBounds.Width, desktopBounds.Height, PixelFormat.Format32bppRgb);
        for (int y = 0; y < desktop.Height; y++)
            for (int x = 0; x < desktop.Width; x++)
                desktop.SetPixel(x, y, Color.FromArgb(110 + x / 15, 135 + y / 4, 188 - x / 15));

        Rectangle windowBounds = new(39, 46, 74, 75);
        List<CaptureWindow> windows =
        [
            new() { Bounds = windowBounds, Title = "Top window" },
            new() { Bounds = new Rectangle(8, 30, 133, 140), Title = "Behind the top window" }
        ];
        Rectangle rightMonitor = new(0, -40, 480, 240);
        Rectangle[] displays = [new(-480, -40, 480, 240), rightMonitor];
        Point cursor = new(400, 50);
        Check(CaptureOverlay.IsSelectionCovered(1, desktopBounds, displays, cursor,
                  p => p == new Point(-240, 80) ? 2 : 1),
            "A topmost client covering the negative-coordinate display is detected from the other monitor");
        Check(CaptureOverlay.IsSelectionCovered(1, desktopBounds, displays, cursor, p => p == cursor ? 2 : 1),
            "A partially covered selection is detected under the pointer away from the monitor centers");
        Check(!CaptureOverlay.IsSelectionCovered(1, rightMonitor, displays, cursor,
                  p => p.X < 0 ? 2 : p == cursor ? 0 : 1),
            "The overlay ignores outside displays and missing hit targets when it is already on top");
        List<CaptureWindow> monitors = CaptureService.CreateMonitorTargets(desktopBounds,
            [new Rectangle(-480, -40, 480, 240), rightMonitor], primaryIndex: 1);

        using var overlay = new CaptureOverlay(desktop, desktopBounds, CaptureMode.Rectangle, windows,
            CaptureOverlayPurpose.Screenshot, modeMonitors: monitors);
        Panel toolbar = overlay.Controls.OfType<Panel>().Single(control => control.Name == "CaptureToolbar");
        Button[] buttons = toolbar.Controls.OfType<Button>().ToArray();
        Check(!overlay.Visible && buttons.Length == 6 &&
              buttons.Select(button => button.Name).ToHashSet().SetEquals(
                  ["Rectangle", "Window", "FullScreen", "Freeform", "AllMonitors", "Cancel"]) &&
              buttons.Select(button => button.AccessibleName).ToHashSet().SetEquals(
                  ["Rectangle", "Window", "Full screen", "Freeform", "All monitors", "Cancel snip"]),
            "The hidden capture toolbar offers each screenshot type and an accessible Cancel button");
        CheckSelected(buttons, "Rectangle");
        SaveToolbarPreview(overlay, toolbar, buttons, "capture-toolbar-preview.png");
        Check(new SnipStudio.WinUI.Backend.CaptureRequest().AllowScreenshotModeChange,
            "A normal screenshot request enables the capture toolbar without an entry-point override");

        // Drive the same WinForms events that the live overlay receives. The
        // synthetic fixture keeps the overlay hidden and never moves the mouse.
        var move = MouseHandler("OnMouseMove");
        var press = MouseHandler("OnMouseDown");
        var release = MouseHandler("OnMouseUp");

        move(overlay, Mouse(MouseButtons.None, 110, 150));
        Check(toolbar.Left >= 0 && toolbar.Right <= 480, "The toolbar follows the pointer to the left display");
        move(overlay, Mouse(MouseButtons.None, 630, 150));
        Check(toolbar.Left >= 480 && toolbar.Right <= 960, "The toolbar follows the pointer to the right display");
        press(overlay, Mouse(MouseButtons.Left, 630, 150));
        move(overlay, Mouse(MouseButtons.Left, 110, 150));
        Check(toolbar.Left >= 480, "The toolbar keeps its position during a cross-display drag");
        SelectMode("Window");
        move(overlay, Mouse(MouseButtons.None, 112, 150));
        Check(toolbar.Right <= 480, "The toolbar can follow the pointer again after the selection resets");

        press(overlay, Mouse(MouseButtons.Left, 78, 90));
        CheckCrop(windowBounds, "Window selects the topmost window and copies its exact frozen pixels");

        SelectMode("FullScreen");
        release(overlay, Mouse(MouseButtons.Left, 567, 140));
        Check(overlay.DialogResult == DialogResult.None, "Switching snip type clears an earlier window press");
        move(overlay, Mouse(MouseButtons.None, 571, 142));
        Check(overlay.SelectedScreenBounds == rightMonitor, "Full screen reports the selected monitor's physical screen coordinates");
        CheckCrop(new Rectangle(480, 0, 480, 240), "Full screen uses monitor bounds and copies its exact frozen pixels");

        SelectMode("AllMonitors");
        move(overlay, Mouse(MouseButtons.None, 74, 93));
        move(overlay, Mouse(MouseButtons.None, 79, 94));
        Check(overlay.SelectedScreenBounds == desktopBounds, "All monitors selects the whole virtual screen, including negative coordinates");
        CheckCrop(new Rectangle(Point.Empty, desktop.Size), "All monitors copies the whole frozen desktop");

        SelectMode("Rectangle");
        move(overlay, Mouse(MouseButtons.None, 113, 135));
        using (Bitmap? selection = overlay.CopySelection())
            Check(selection is null && overlay.DialogResult == DialogResult.None,
                "Switching back to Rectangle clears the old whole-desktop selection until a new drag");

        SelectMode("Freeform");
        SelectMode("AllMonitors");
        press(overlay, Mouse(MouseButtons.Left, 78, 90));
        release(overlay, Mouse(MouseButtons.Left, 78, 90));
        Check(overlay.DialogResult == DialogResult.OK, "A click after switching to All monitors completes the selection");
        CheckCrop(new Rectangle(Point.Empty, desktop.Size), "The completed snip still copies the original frozen desktop");

        using var cancelOverlay = new CaptureOverlay(desktop, desktopBounds, CaptureMode.Rectangle, windows,
            CaptureOverlayPurpose.Screenshot, modeMonitors: monitors);
        Panel cancelToolbar = cancelOverlay.Controls.OfType<Panel>().Single(control => control.Name == "CaptureToolbar");
        Click(cancelToolbar.Controls.OfType<Button>().Single(button => button.Name == "Cancel"));
        Check(cancelOverlay.DialogResult == DialogResult.Cancel, "The toolbar Cancel button dismisses the capture");

        // New and Ctrl+N allow the user to switch workflows on the frozen desktop.
        using var interactive = ScreenshotPicker(CaptureMode.Window);
        Panel interactiveToolbar = GetCaptureToolbar(interactive);
        Button[] commands = interactiveToolbar.Controls.OfType<Button>().ToArray();
        Check(commands.Length == 7 && commands.Select(button => button.Name).ToHashSet().SetEquals(
                  ["Rectangle", "Window", "FullScreen", "Freeform", "AllMonitors", "Scrolling", "Cancel"]) &&
              commands.Single(button => button.Name == "Scrolling") is { AccessibleName: "Scrolling capture", TabStop: true },
            "The interactive picker adds a keyboard-accessible scrolling capture button alongside all screenshot modes");
        CheckSelected(commands, "Window");
        press(interactive, Mouse(MouseButtons.Left, 78, 90));
        Click(commands.Single(button => button.Name == "Scrolling"));
        release(interactive, Mouse(MouseButtons.Left, 78, 90));
        CheckSelected(commands, "Scrolling");
        Check(interactive.IsScrolling && interactive.DialogResult == DialogResult.None &&
              interactive.SelectedScreenBounds.Size.IsEmpty && interactive.AccessibleDescription is { } details &&
              details.Contains("fixed headers") && details.Contains("Finish"),
            "Switching to scrolling drops the pending window and explains how to choose the region");
        move(interactive, Mouse(MouseButtons.None, 630, 150));
        Check(interactiveToolbar.Left >= 480 && interactiveToolbar.Right <= 960,
            "The scrolling picker fits on the display under the pointer");
        SaveToolbarPreview(interactive, interactiveToolbar, commands, "scrolling-selection-toolbar-preview.png");
        press(interactive, Mouse(MouseButtons.Left, 700, 90));
        release(interactive, Mouse(MouseButtons.Left, 780, 189));
        Check(interactive.DialogResult == DialogResult.None && interactive.AccessibleName!.Contains("80 × 100"),
            "A short drag after changing modes keeps the picker open with the minimum region size");
        press(interactive, Mouse(MouseButtons.Left, 180, 190));
        move(interactive, Mouse(MouseButtons.Left, 100, 90));
        release(interactive, Mouse(MouseButtons.Left, 100, 90));
        using (Bitmap? still = interactive.CopySelection())
            Check(interactive.IsScrolling && interactive.DialogResult == DialogResult.OK && still is null &&
                  interactive.SelectedScreenBounds == new Rectangle(-380, 50, 80, 100),
                "A valid scrolling retry returns physical bounds on a negative display instead of a still image");

        using var remembered = ScreenshotPicker(CaptureMode.Scrolling);
        Button[] rememberedCommands = GetCaptureToolbar(remembered).Controls.OfType<Button>().ToArray();
        CheckSelected(rememberedCommands, "Scrolling");
        Check(remembered.IsScrolling && remembered.DialogResult == DialogResult.None,
            "A saved scrolling choice opens the picker and waits for a drag");
        Click(rememberedCommands.Single(button => button.Name == "Rectangle"));
        CheckSelected(rememberedCommands, "Rectangle");
        Check(remembered.AccessibleDescription?.Contains("scrolls down") != true,
            "Changing to a still screenshot clears the scrolling instructions");
        press(remembered, Mouse(MouseButtons.Left, 100, 110));
        release(remembered, Mouse(MouseButtons.Left, 120, 123));
        using (Bitmap? still = remembered.CopySelection())
            Check(!remembered.IsScrolling && remembered.DialogResult == DialogResult.OK &&
                  still is { Width: 20, Height: 13 } && still.GetPixel(0, 0) == desktop.GetPixel(100, 110),
                "Switching out of scrolling restores ordinary rectangle sizing and frozen image capture");

        using var canceledScroll = ScreenshotPicker(CaptureMode.Rectangle);
        Button[] cancelCommands = GetCaptureToolbar(canceledScroll).Controls.OfType<Button>().ToArray();
        Click(cancelCommands.Single(button => button.Name == "Scrolling"));
        Click(cancelCommands.Single(button => button.Name == "Cancel"));
        Check(canceledScroll.DialogResult == DialogResult.Cancel && canceledScroll.SelectedScreenBounds.Size.IsEmpty,
            "Cancel after choosing scrolling returns no region");

        using var recording = RecordingPicker(CaptureMode.Rectangle);
        Panel recordingToolbar = GetCaptureToolbar(recording);
        Button[] recordingButtons = recordingToolbar.Controls.OfType<Button>().ToArray();
        Check(!recording.Visible && recording.TopMost &&
              recordingButtons.Select(button => button.Name).SequenceEqual(["Rectangle", "Window", "Cancel"]) &&
              recordingButtons.Select(button => button.AccessibleName).SequenceEqual(
                  ["Draw recording area", "Select window to record", "Cancel recording selection"]) &&
              recordingButtons.All(button => button.TabStop),
            "The floating recording toolbar offers keyboard-reachable area, window, and cancel actions");
        CheckSelected(recordingButtons, "Rectangle");
        move(recording, Mouse(MouseButtons.None, 622, 150));
        Check(recordingToolbar.Left >= 480 && recordingToolbar.Right <= 960,
            "The floating recording toolbar fits within the right display");
        SaveToolbarPreview(recording, recordingToolbar, recordingButtons, "recording-selection-toolbar-preview.png");

        press(recording, Mouse(MouseButtons.Left, 622, 150));
        Click(recordingButtons.Single(button => button.Name == "Window"));
        CheckSelected(recordingButtons, "Window");
        release(recording, Mouse(MouseButtons.Left, 78, 90));
        Check(recording.DialogResult == DialogResult.None,
            "Switching to a recording window clears the previous rectangle press without selecting a window");
        press(recording, Mouse(MouseButtons.Left, 78, 90));
        Check(recording.DialogResult == DialogResult.None, "Pressing a recording window waits for release");
        release(recording, Mouse(MouseButtons.Left, 78, 90));
        Rectangle expectedWindow = windowBounds;
        expectedWindow.Offset(desktopBounds.Location);
        Check(recording.DialogResult == DialogResult.OK && recording.SelectedScreenBounds == expectedWindow,
            "The recording window mode selects the front window and reports its physical screen rectangle");

        using var recordingArea = RecordingPicker(CaptureMode.Window);
        Button[] areaButtons = GetCaptureToolbar(recordingArea).Controls.OfType<Button>().ToArray();
        CheckSelected(areaButtons, "Window");
        press(recordingArea, Mouse(MouseButtons.Left, 78, 90));
        Click(areaButtons.Single(button => button.Name == "Rectangle"));
        CheckSelected(areaButtons, "Rectangle");
        release(recordingArea, Mouse(MouseButtons.Left, 622, 150));
        Check(recordingArea.DialogResult == DialogResult.None && recordingArea.SelectedScreenBounds.Size.IsEmpty,
            "Switching to a recording area discards the highlighted window and waits for a new drag");
        press(recordingArea, Mouse(MouseButtons.Left, 810, 170));
        move(recordingArea, Mouse(MouseButtons.Left, 700, 90));
        release(recordingArea, Mouse(MouseButtons.Left, 700, 90));
        Rectangle expectedArea = new(desktopBounds.Left + 700, desktopBounds.Top + 90, 110, 80);
        Check(recordingArea.DialogResult == DialogResult.OK && recordingArea.SelectedScreenBounds == expectedArea,
            "The recording area mode normalizes a reverse drag and reports the physical screen rectangle");

        using var cancelRecording = RecordingPicker(CaptureMode.Window);
        Click(GetCaptureToolbar(cancelRecording).Controls.OfType<Button>().Single(button => button.Name == "Cancel"));
        Check(cancelRecording.DialogResult == DialogResult.Cancel, "The floating toolbar cancels recording selection");

        using var adjustRecording = new CaptureOverlay(desktop, desktopBounds, CaptureMode.Rectangle, windows,
            CaptureOverlayPurpose.Recording, existingRecordingRegion: windowBounds, modeMonitors: monitors);
        Check(!HasToolbar(adjustRecording) && adjustRecording.SelectedScreenBounds == expectedWindow &&
              adjustRecording.Controls.OfType<Button>().Any(button => button.AccessibleName == "Use recording area"),
            "Adjust area keeps the existing area and its confirmation control without showing a mode toolbar");
        using var scrolling = new CaptureOverlay(desktop, desktopBounds, CaptureMode.Rectangle, windows,
            CaptureOverlayPurpose.Scrolling, modeMonitors: monitors);
        Check(scrolling.AccessibleDescription is { } instructions && instructions.Contains("fixed headers") &&
            instructions.Contains("scrolls down") && instructions.Contains("Finish") && instructions.Contains("Esc"),
            "The scrolling overlay explains selection, automatic movement, review and cancellation");
        // Give the off-screen fixture a known monitor independent of the workstation layout.
        typeof(CaptureOverlay).GetField("instructionMonitor", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(scrolling, new Rectangle(Point.Empty, desktop.Size));
        using (var preview = new Bitmap(desktop.Width, desktop.Height))
        {
            using (var graphics = Graphics.FromImage(preview)) PaintControl(scrolling, graphics);
            preview.Save(Path.Combine(output, "scrolling-instructions.png"), ImageFormat.Png);
        }
        press(scrolling, Mouse(MouseButtons.Left, 100, 50));
        release(scrolling, Mouse(MouseButtons.Left, 179, 150));
        Check(scrolling.DialogResult == DialogResult.None && scrolling.AccessibleName!.Contains("80 × 100"),
            "An undersized scroll selection invites a retry on the same screen");
        press(scrolling, Mouse(MouseButtons.Left, 100, 50));
        move(scrolling, Mouse(MouseButtons.Left, 180, 150));
        release(scrolling, Mouse(MouseButtons.Left, 180, 150));
        Check(scrolling.DialogResult == DialogResult.OK && scrolling.SelectedScreenBounds.Size == new Size(80, 100),
            "A valid retry accepts the minimum scrolling area");
        using var fixedScreenshot = new CaptureOverlay(desktop, desktopBounds, CaptureMode.Rectangle, windows);
        Check(!HasToolbar(scrolling) && !HasToolbar(fixedScreenshot),
            "Legacy fixed-mode scrolling and screenshot overlays have no capture toolbar");

        CaptureOverlay ScreenshotPicker(CaptureMode mode) => new(desktop, desktopBounds, mode, windows,
            CaptureOverlayPurpose.Screenshot, modeMonitors: monitors, allowScrolling: true);

        CaptureOverlay RecordingPicker(CaptureMode mode) => new(desktop, desktopBounds, mode, windows,
            CaptureOverlayPurpose.Recording, modeMonitors: monitors);

        void SelectMode(string name)
        {
            Click(buttons.Single(button => button.Name == name));
            CheckSelected(buttons, name);
        }

        static void CheckSelected(Button[] modeButtons, string name)
        {
            Check(modeButtons.Where(button => (button.AccessibilityObject.State & AccessibleStates.Checked) != 0)
                    .Select(button => button.Name).SequenceEqual([name]),
                $"The capture toolbar announces only {name} as selected");
        }

        void SaveToolbarPreview(CaptureOverlay fixture, Panel fixtureToolbar, Button[] fixtureButtons, string filename)
        {
            using Bitmap rendered = new(desktop.Width, desktop.Height, PixelFormat.Format32bppArgb);
            fixture.DrawToBitmap(rendered, new Rectangle(Point.Empty, rendered.Size));
            // WinForms skips child windows when their parent never becomes
            // visible. Invoke the actual toolbar painters on the fixture.
            using (Graphics graphics = Graphics.FromImage(rendered))
            {
                graphics.TranslateTransform(fixtureToolbar.Left, fixtureToolbar.Top);
                PaintControl(fixtureToolbar, graphics);
                foreach (Button button in fixtureButtons)
                {
                    var state = graphics.Save();
                    graphics.TranslateTransform(button.Left, button.Top);
                    PaintControl(button, graphics);
                    graphics.Restore(state);
                }
            }
            Rectangle previewBounds = Rectangle.Intersect(Rectangle.Inflate(fixtureToolbar.Bounds, 24, 16),
                new Rectangle(Point.Empty, rendered.Size));
            using Bitmap preview = rendered.Clone(previewBounds, PixelFormat.Format32bppArgb);
            foreach (Button button in fixtureButtons)
            {
                Rectangle tile = button.Bounds;
                tile.Offset(fixtureToolbar.Location);
                var visibleColors = new HashSet<int>();
                for (int y = tile.Top + 3; y < tile.Bottom - 3; y++)
                    for (int x = tile.Left + 3; x < tile.Right - 3; x++)
                        visibleColors.Add(rendered.GetPixel(x, y).ToArgb());
                Check(visibleColors.Count > 4, $"The preview includes the painted {button.AccessibleName} icon");
            }
            preview.Save(Path.Combine(output, filename), ImageFormat.Png);
        }

        static void PaintControl(Control control, Graphics graphics)
        {
            using var args = new PaintEventArgs(graphics, control.ClientRectangle);
            control.GetType().GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(control, [args]);
        }

        void CheckCrop(Rectangle expected, string message)
        {
            using Bitmap? actual = overlay.CopySelection();
            Check(actual is not null && actual.Size == expected.Size, message);
            for (int y = 0; y < expected.Height; y++)
                for (int x = 0; x < expected.Width; x++)
                    if (actual!.GetPixel(x, y) != desktop.GetPixel(expected.X + x, expected.Y + y))
                        Check(false, $"{message}: pixel ({x}, {y}) did not match the original.");
        }

        static MouseEventArgs Mouse(MouseButtons buttons, int x, int y) => new(buttons, 1, x, y, 0);

        static void Click(Button button) =>
            typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(button, [EventArgs.Empty]);

        static bool HasToolbar(CaptureOverlay overlay) =>
            overlay.Controls.OfType<Panel>().Any(control => control.Name == "CaptureToolbar");

        static Panel GetCaptureToolbar(CaptureOverlay overlay) =>
            overlay.Controls.OfType<Panel>().Single(control => control.Name == "CaptureToolbar");

        static Action<CaptureOverlay, MouseEventArgs> MouseHandler(string name) =>
            typeof(CaptureOverlay).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<CaptureOverlay, MouseEventArgs>>();
    }
}
