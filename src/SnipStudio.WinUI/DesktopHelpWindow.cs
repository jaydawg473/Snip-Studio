using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace SnipStudio.WinUI;

internal sealed class DesktopHelpWindow : Window
{
    private readonly DesktopWindowSizing sizing;
    private readonly Grid layout;

    internal DesktopHelpWindow(WindowId placementOwner)
    {
        Title = "Snip Studio — User Guide";
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "SnipStudio.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);

        layout = new Grid { Padding = new Thickness(24, 16, 24, 16), RowSpacing = 12 };
        layout.Style = App.SecondaryWindowRootStyle;
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock
        {
            Text = "User Guide",
            FontSize = 22,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        StackPanel guide = BuildGuide();
        var scroll = new ScrollViewer
        {
            Content = guide,
            IsTabStop = true,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(scroll, "Snip Studio User Guide");
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);

        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 88 };
        close.Click += (_, _) => Close();
        Grid.SetRow(close, 2);
        layout.Children.Add(close);

        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) => { args.Handled = true; Close(); };
        layout.KeyboardAccelerators.Add(escape);
        scroll.Loaded += (_, _) => scroll.Focus(FocusState.Programmatic);

        Content = layout;
        sizing = new DesktopWindowSizing(this, placementOwner, 820, 650, 420, 320);
    }

    internal void Show(WindowId owner, ElementTheme theme)
    {
        layout.RequestedTheme = theme;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        sizing.EnsureVisibleOn(owner);
        AppWindow.Show();
        Activate();
        AppWindow.MoveInZOrderAtTop();
    }

    private static StackPanel BuildGuide()
    {
        var guide = new StackPanel { Spacing = 16, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        AddSection("Capture a screenshot", """
            1. Select photo mode and choose New.
            2. Select a shape in the floating toolbar. For example, select Window to snip an entire app without dragging, or Rectangle to draw around part of it.
            3. Select the window or draw the rectangle. The new snip opens in the editor. Escape cancels selection and keeps the previous snip.

            Turn off “Open each new screenshot in a separate window” and save Settings to reuse the current editor for New and Ctrl+N. From Settings, press Ctrl+N to snip the settings page without closing it or saving changes.

            The photo toolbar also offers a capture delay. For a long page, scroll to where you want to start, then choose Scrolling capture in the capture shape menu. Select New or press Ctrl+N. This choice stays selected until you pick another shape. You can also switch to Scrolling capture on the floating toolbar for just this snip. Drag around the visible content that moves, leaving out fixed headers, sidebars and scrollbars. Release to start automatic scrolling. Keep the page in front and let Snip Studio scroll. A blue outline marks each new strip for 0.4 seconds. For faster capture, turn off Show new strip outline under Settings > Screenshots > Scrolling capture. Select Finish to review the captured portion, then Use capture to open it in the editor. Your box sets the starting line and width. When the same pane is visible below it, Snip Studio uses that extra height for each view, even when the box contains only white space. Only newly revealed rows are added at each join. When scrolling stops, review any extra text below the final view. Clear “Include visible text below selection” to omit it. To capture earlier lines, scroll up before starting. Press Esc during capture to cancel.

            Drag one image or editable snip from File Explorer onto Snip Studio, or press Ctrl+O to open it. Drop a video to review it in a separate window. Ctrl+V pastes an image from the clipboard. Settings controls whether screenshots and edits are copied automatically. A green checkmark confirms when an image, text, or a table reaches the clipboard.
            """, ("capture-mode.png", "The floating toolbar lets you change the mode for the current snip."));
        AddSection("Record and review video", """
            Select video mode and choose New. Choose a rectangle or window, check the audio options, and select Start recording. Stop and save opens the recording for review, trimming, or export. Recordings are saved as MP4 files in the folder set in Settings. Open video review in the file menu opens an existing video.

            Right-click the Snip Studio taskbar icon for an immediate screenshot, a screenshot with a three-second countdown, a recording, or a recording with a three-second countdown after you select Start.
            """);
        AddSection("Annotate and crop", """
            Draw with Pen, Highlighter, Line, Arrow, Rectangle, or Ellipse. Click an existing pen stroke with Pen or Move to change its color or width. Use Properties to adjust opacity. Choose Freehand to draw, Snap to text for words, or Block to highlight several rows in one drag without OCR. Hold Shift to draw freely in any mode.

            Click an existing highlight with Highlighter or Move. Color keeps its opacity. Use Properties to adjust opacity or freehand width. Drag the corners of a block to resize it. Snip Studio remembers the highlighter mode, drawing widths, opacity and eraser choices when you reopen the app.

            Right-click an annotation to change its properties, duplicate it or delete it. Use Arrange to move it in front of or behind another mark. Hover over an object's outline or stroke until the four-way arrow appears, then drag to move it. Use Move to select interiors and access the resize and rotation handles. Click a shape's edge with Pen, Highlighter, Shapes, or Move to show its controls. Choose Color and click a swatch, or pick a custom color and click outside the picker. Ctrl+Z undoes the color change. Use Properties for fill and opacity. Select a drawing tool again to return to its defaults.

            Drag the round handle or use Rotate left and Rotate right to turn a shape or sticker. The color picker previews the stroke width and opacity. Choose an emoji to add it to the snip.

            Text creates or edits an annotation on the canvas. Select text in the editor to change font, size, color, bold, italic, or underline. Ctrl+Enter applies the draft and Escape cancels it. Crop starts with the entire image selected. Drag an edge or corner and choose Apply crop. Choose Round or Square in Eraser. Use the Size slider, number, or − and + buttons to adjust the diameter or side length. Whole removes each touched annotation. Partial clears only the area under the tip across annotations. Reopening a project with partial erasures requires a version that supports them. Use Undo to restore an edit.
            """);
        AddSection("Recognize and edit text", """
            1. Open Text actions to recognize the text. The light areas show where Snip Studio found text.
            2. Click a recognized line such as Sample 0007.dll, make the correction, and choose Done in the text editor. You can also press F2 when a line is selected.
            3. The Text tool stays active after the edit. Hover over another recognized line to find the outline, then click to edit it. You can also click your first edit to reopen it.

            Open Text actions again to select or copy recognized words. Drag across words and choose Copy selection, or use Copy all text to copy in reading order. Copy as table uses aligned text from at least two rows. Review identifiers, quantities, and duplicate rows against the image.

            After recognition, Snip Studio checks the image again. Yellow marks possible misreads and areas where text may be missing. Choose Review recognized text to see the exact characters and any suggested words. Some mistakes and missing text may go unmarked. Copy all text keeps the current reading. The yellow marks never appear in copied text or the saved image.

            When captions sit side by side, you can copy them on one line. In process and file lists, common software abbreviations take priority when a capital I and a lowercase L look identical. Check the filename against the original file and choose the other spelling if needed. Review choices affect only this copy. You can still edit each caption separately.

            When you edit a recognized line, the box grows into available space on the right as you type. Drag either side handle to set the width yourself. Use Edit text together to correct selected rows or all recognized text and apply the changes to your snip. Translation runs offline by default. If you configure a translation server, text is sent to it when you select the server and choose Translate. Review the translated rows before applying them.
            """, ("ocr-reveal.png", "Recognized file names, dates, types, and sizes show as light highlights in a sample file list."));
        AddSection("Save, redact, and share", """
            Use Save editable snip to reopen the cropped image with its annotations. Standard PNG, JPEG, BMP, and PDF exports flatten annotations.

            1. Open Redact for sharing from the file menu.
            2. Drag over a detail such as an email address. Check that the black mask covers the full address. Repeat for any other details to hide.
            3. Choose Copy PNG to paste the redacted image, or Save PNG to keep a redacted file. Close returns to the original.

            Quick redact in Text actions can suggest masks for recognized email addresses and phone numbers. Review each mask before exporting. Share and Print are also in the file menu.
            """, ("inline-redaction.png", "A black mask covers the email address in this sample report. Copy PNG and Save PNG are below the snip."));
        AddSection("View and recover", """
            Fit centers the image in the canvas. At 100%, one image pixel maps to one physical display pixel. Use Move view or the middle mouse button to pan. Wheel scrolls and Ctrl+wheel zooms unless you change that behavior in Settings.

            When a preview cannot render, use Retry preview. If an action fails, read the message above the image before retrying. Check the file location and available space if a save fails. Help is available offline through the file menu or F1.
            """);
        AddSection("Keyboard shortcuts", """
            Ctrl+N — New screenshot or recording, depending on the selected mode
            Ctrl+Shift+N — Choose a recording area
            Ctrl+O — Open an image or editable snip
            Ctrl+V — Paste an image
            Ctrl+C — Copy selected text or image
            Ctrl+Shift+C — Recognize and copy all text
            Ctrl+S / Ctrl+Shift+S — Save / Save image as
            Ctrl+P — Print
            Ctrl+Z / Ctrl+Y or Ctrl+Shift+Z — Undo / Redo
            Ctrl+F / Ctrl+0 — Fit / 100%
            Ctrl+plus or minus — Zoom
            Delete — Remove selection
            F11 — Full screen
            F1 — User Guide

            Optional system-wide shortcuts, when enabled in Settings, are Ctrl+Alt+Shift+S for screenshots and Ctrl+Alt+Shift+R for recording.
            """);
        return guide;

        void AddSection(string heading, string instructions, (string File, string Caption)? screenshot = null)
        {
            var section = new StackPanel { Spacing = 5 };
            section.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 17,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            section.Children.Add(new TextBlock
            {
                Text = instructions,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });
            if (screenshot is { } example)
            {
                var image = new Image
                {
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/Guide/" + example.File)),
                    MaxWidth = 620,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                AutomationProperties.SetName(image, example.Caption);
                section.Children.Add(image);
                section.Children.Add(new TextBlock { Text = example.Caption, TextWrapping = TextWrapping.Wrap });
            }
            guide.Children.Add(section);
        }
    }
}
