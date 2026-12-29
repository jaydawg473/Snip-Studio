using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

public sealed partial class MainWindow
{
    private void InitializeAnnotationMenu() => Viewport.ContextRequested += OnAnnotationContextRequested;

    private void OnAnnotationContextRequested(Microsoft.UI.Xaml.UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || closed || busy || applicationExitPending || !PreviewIsCurrent) return;
        try
        {
            var target = Viewport.AnnotationForMenu(args, out var position);
            if (target is null || !session.IsAnnotationCurrent(target) ||
                target is { Kind: AnnotationKind.Ink, Pen: null, Highlight: null }) return;

            args.Handled = true;
            SetTool(PreviewTool.Select);
            Viewport.SetSelectedAnnotation(target);
            OnViewportAnnotationSelectionChanged(Viewport, target);
            var menu = new MenuFlyout();
            MenuFlyoutItem Command(string label, Func<Task> action)
            {
                var command = new MenuFlyoutItem { Text = label };
                // Let the native menu close before showing another flyout or moving keyboard focus.
                command.Click += (_, _) => DispatcherQueue.TryEnqueue(async () =>
                {
                    if (closed || busy || applicationExitPending || Viewport.IsTextEditing ||
                        selectedTool != PreviewTool.Select || selectedAnnotationIndex != target.Index ||
                        !PreviewIsCurrent || !session.IsAnnotationCurrent(target)) return;
                    try { await action(); }
                    catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
                    {
                        ReportUnexpectedFailure(error);
                    }
                });
                return command;
            }

            if (target.Emoji is null)
                menu.Items.Add(Command("Color", () => ShowAnnotationColorAsync(target)));
            menu.Items.Add(Command("Properties", ShowObjectPropertiesAsync));
            menu.Items.Add(Command("Duplicate", () => ChangeAnnotationLayerAsync(target, null)));

            var arrange = new MenuFlyoutSubItem { Text = "Arrange", IsEnabled = false };
            void AddLayer(string label, LayerOrder order)
            {
                var option = Command(label, () => ChangeAnnotationLayerAsync(target, order));
                option.IsEnabled = session.CanReorderAnnotation(target, order);
                if (option.IsEnabled) arrange.IsEnabled = true;
                arrange.Items.Add(option);
            }
            AddLayer("Bring to front", LayerOrder.Front);
            AddLayer("Bring forward", LayerOrder.Forward);
            AddLayer("Send backward", LayerOrder.Backward);
            AddLayer("Send to back", LayerOrder.Back);
            menu.Items.Add(arrange);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Command("Delete", DeleteSelectedAsync));
            menu.ShowAt(Viewport, position);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            ReportUnexpectedFailure(error);
        }
    }

    private async Task ShowAnnotationColorAsync(AnnotationSnapshot target)
    {
        if (target.Text is null)
        {
            SelectionColorButton.Flyout.ShowAt(SelectionColorButton);
            return;
        }
        await EditSelectedTextAnnotationAsync();
        if (closed || !Viewport.IsTextEditing || selectedTool != PreviewTool.Text) return;
        Viewport.SelectInlineText(0, int.MaxValue);
        ColorButton.Flyout.ShowAt(TextColorButton);
    }

    private Task ChangeAnnotationLayerAsync(AnnotationSnapshot target, LayerOrder? order) =>
        RunActionAsync(order.HasValue ? "Reordering annotation…" : "Duplicating annotation…", async () =>
        {
            selectedAnnotationIndex = order is { } layer
                ? session.ReorderAnnotation(target, layer)
                : session.DuplicateAnnotation(target);
            if (session.Revision == target.Revision) return false;
            await RefreshPreviewAsync(resetView: false);
            UpdateSelection();
            SetStatus(order.HasValue ? "Layer order changed. Ctrl+Z to undo." : "Copy selected. Drag to move it. Ctrl+Z to undo.");
            return true;
        });
}
