using Microsoft.UI.Dispatching;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private static bool taskbarCloseQueued;
    private Task? passiveEditorAction;
    private sealed record TaskbarCloseSnapshot(MainWindow Editor, long Revision, TextEditDraft? Draft, Task? PassiveAction);
    private bool CanDismissPassiveEditorSurface => passiveEditorAction is { IsCompleted: false } &&
        (aboutDialog is not null || activeRedactionReview?.CanCloseWithEditor == true ||
            activeRecentSnipsChooser?.CanCloseWithEditor == true);

    private async Task TrackPassiveEditorActionAsync(Task action)
    {
        passiveEditorAction = action;
        try { await action; }
        finally
        {
            if (ReferenceEquals(passiveEditorAction, action)) passiveEditorAction = null;
        }
    }

    private async Task<bool> DismissPassiveEditorSurfaceAsync()
    {
        if (!busy) return true;
        try
        {
            return await PassiveEditorSurfaceClose.TryDrainAsync(passiveEditorAction, Dismiss, TimeSpan.FromSeconds(2)) && !busy;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        {
            ReportUnexpectedFailure(exception);
            return false;
        }

        bool Dismiss()
        {
            if (aboutDialog is { } dialog)
            {
                dialog.Hide();
                return true;
            }
            if (activeRedactionReview?.TryCloseWithEditor() == true) return true;
            if (activeRecentSnipsChooser?.CanCloseWithEditor != true || actionCancellation is not { } cancellation) return false;
            cancellation.Cancel(); // Recent files closes its own chooser for this action token.
            return true;
        }
    }

    internal static bool QueueTaskbarEditorClose(DispatcherQueue dispatcher, MainWindow? source)
    {
        if (!taskbarCloseQueued)
            taskbarCloseQueued = dispatcher.TryEnqueue(() => _ = AcceptTaskbarEditorCloseAsync(dispatcher, source));
        return taskbarCloseQueued;
    }

    private static async Task AcceptTaskbarEditorCloseAsync(DispatcherQueue dispatcher, MainWindow? source)
    {
        MainWindow? owner = null;
        TaskbarCloseSnapshot[] reviewed = [];
        RecordingWindow[] reviewedSetups = [];
        DesktopSettingsView? reviewedSettings = null;
        bool holdingEditors = false;
        try
        {
            await TaskbarEditorCloseRequest.ReceiveAsync(
                () => OnTaskbarDispatcherAsync(dispatcher, Prepare),
                () => OnTaskbarDispatcherAsync(dispatcher, Recheck),
                () => OnTaskbarDispatcherAsync(dispatcher, DiscardAsync).Unwrap()).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            // A cancelled, unavailable, or expired broker cannot discard work.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        {
            dispatcher.TryEnqueue(() =>
            {
                if ((owner ?? source) is { closed: false } active) active.ReportUnexpectedFailure(exception);
            });
        }
        finally
        {
            dispatcher.TryEnqueue(() =>
            {
                taskbarCloseQueued = false;
                if (!holdingEditors) return;
                applicationExitPending = false;
                foreach (MainWindow editor in editorWindows.ToArray())
                    if (!editor.closed) editor.UpdateCommands();
            });
        }

        TaskbarDiscardStatus Prepare()
        {
            MainWindow[] editors = editorWindows.Where(editor => !editor.closed).ToArray();
            owner = source is { closed: false } ? source : editors.FirstOrDefault();
            if (applicationExitPending || ShowTaskbarCloseBlocker(owner, editors)) return TaskbarDiscardStatus.Blocked;
            reviewedSetups = allRecordingWindows.Where(window => window.IsIdleTaskbarSetup).ToArray();
            if (owner is null && settingsWindow is null && reviewedSetups.Length == 0) return TaskbarDiscardStatus.NoEditors;
            reviewedSettings = settingsWindow;
            reviewed = editors.Select(editor => new TaskbarCloseSnapshot(editor, editor.session.Revision,
                editor.Viewport.CaptureTextDraft(), editor.passiveEditorAction)).ToArray();
            return TaskbarDiscardStatus.Ready;
        }

        bool Recheck()
        {
            if (applicationExitPending || !ReviewStillApplies()) return false;
            applicationExitPending = holdingEditors = true;
            foreach (TaskbarCloseSnapshot item in reviewed)
                if (!item.Editor.closed) item.Editor.UpdateCommands();
            return true;
        }

        async Task<bool> DiscardAsync()
        {
            if (!holdingEditors || !ReviewStillApplies()) return false;
            bool[] drained = await Task.WhenAll(reviewed.Where(item => !item.Editor.closed)
                .Select(item => item.Editor.DismissPassiveEditorSurfaceAsync()));
            if (drained.Any(completed => !completed) || !ReviewStillApplies()) return false;

            foreach (var setup in reviewedSetups)
            {
                if (setup.IsClosed) continue;
                if (!setup.IsIdleTaskbarSetup || !await setup.RequestCloseAsync(silent: true)) return false;
            }
            if (!ReviewStillApplies()) return false;
            settingsWindow?.Close();
            foreach (TaskbarCloseSnapshot item in reviewed)
            {
                MainWindow editor = item.Editor;
                if (editor.closed) continue;
                editor.ocrReviewWindow?.Close();
                editor.translationWindow?.Close();
                bool previousExit = editor.explicitExit, previousAllow = editor.allowClose;
                editor.explicitExit = true;
                editor.allowClose = true;
                try { editor.Close(); }
                finally
                {
                    if (!editor.closed)
                    {
                        editor.explicitExit = previousExit;
                        editor.allowClose = previousAllow;
                    }
                }
            }
            return settingsWindow is null && reviewedSetups.All(window => window.IsClosed) &&
                reviewed.All(item => item.Editor.closed);
        }

        bool ReviewStillApplies()
        {
            MainWindow[] editors = editorWindows.Where(editor => !editor.closed).ToArray();
            MainWindow? active = owner is { closed: false } ? owner : editors.FirstOrDefault();
            if (ShowTaskbarCloseBlocker(active, editors)) return false;
            if ((settingsWindow is not null && !ReferenceEquals(settingsWindow, reviewedSettings)) ||
                reviewedSetups.Any(window => !window.IsClosed && !window.IsIdleTaskbarSetup) ||
                allRecordingWindows.Any(window => window.IsIdleTaskbarSetup && !reviewedSetups.Contains(window)) ||
                editors.Any(editor => !reviewed.Any(item => item.Editor == editor)) ||
                reviewed.Any(item => !item.Editor.closed && (item.Editor.session.Revision != item.Revision ||
                    item.Editor.Viewport.CaptureTextDraft() != item.Draft ||
                    item.Editor.busy && !ReferenceEquals(item.Editor.passiveEditorAction, item.PassiveAction))))
            {
                active?.SetStatus("A snip or Settings changed during the close request. Your windows are still open.");
                return false;
            }
            return true;
        }
    }

    private static Task<T> OnTaskbarDispatcherAsync<T>(DispatcherQueue dispatcher, Func<T> callback)
    {
        var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try { completed.SetResult(callback()); }
            catch (Exception exception) { completed.SetException(exception); }
        }))
            completed.SetException(new OperationCanceledException("The editor has closed."));
        return completed.Task;
    }

    private static bool ShowTaskbarCloseBlocker(MainWindow? owner, IEnumerable<MainWindow> editors)
    {
        if (editors.Any(editor => !editor.closed && ((editor.busy && !editor.CanDismissPassiveEditorSurface) || editor.closePending || editor.closePromptOpen ||
                editor.session.IsSaving)) ||
            allRecordingWindows.Any(recording => !recording.IsClosed && !recording.CanCloseWithoutPrompt))
        {
            owner?.SetStatus("Finish or cancel the current action or recording before closing all snips.");
            return true;
        }
        if (settingsWindow is { CanCloseWithoutPrompt: false } settings)
        {
            settings.ShowPendingExit();
            owner?.SetStatus("Save or cancel Settings before using Close all without saving.");
            return true;
        }
        MainWindow? review = editors.FirstOrDefault(editor => !editor.closed && editor.HasPendingTextToolWork);
        if (review is not null)
        {
            review.ShowPendingTextToolWork();
            owner?.SetStatus("Finish or close the text review before using Close all without saving.");
            return true;
        }
        return false;
    }
}
