using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? copyConfirmationTimer;

    private long BeginEditorCopy()
    {
        HideCopyConfirmation();
        return DesktopImageActions.BeginClipboardWrite();
    }

    // Keep this independent of the action status. Completing an edit or autosave
    // updates the status line immediately after copying the rendered image.
    private void ConfirmClipboardCopy(string message)
    {
        if (closed) return;
        HideCopyConfirmation();
        CopyConfirmation.Text = "✓ " + message;
        CopyConfirmation.Visibility = Visibility.Visible;
        UpdateCopyFeedbackWidth(Root.ActualWidth);
        copyConfirmationTimer = DispatcherQueue.CreateTimer();
        copyConfirmationTimer.Interval = TimeSpan.FromSeconds(2);
        copyConfirmationTimer.IsRepeating = false;
        copyConfirmationTimer.Tick += OnCopyConfirmationExpired;
        copyConfirmationTimer.Start();
        FrameworkElementAutomationPeer.FromElement(CopyConfirmation)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnCopyConfirmationExpired(DispatcherQueueTimer sender, object args)
    {
        if (ReferenceEquals(sender, copyConfirmationTimer)) HideCopyConfirmation();
    }

    private void HideCopyConfirmation()
    {
        if (copyConfirmationTimer is null) return;
        copyConfirmationTimer.Stop();
        copyConfirmationTimer.Tick -= OnCopyConfirmationExpired;
        copyConfirmationTimer = null;
        if (closed) return;
        CopyConfirmation.Visibility = Visibility.Collapsed;
        UpdateCopyFeedbackWidth(Root.ActualWidth);
    }

    private void UpdateCopyFeedbackWidth(double width)
    {
        double available = width - (width < 560 ? 64 : 340);
        if (CopyConfirmation?.Visibility == Visibility.Visible)
        {
            CopyConfirmation.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            available -= CopyConfirmation.DesiredSize.Width + StatusInfo.Spacing;
        }
        StatusText.MaxWidth = Math.Max(0, available);
    }
}
