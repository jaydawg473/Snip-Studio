#nullable enable
using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using NativeStyle = SnipStudio.SourceTextStyle;

namespace SnipStudio.WinUI.Backend;

public sealed partial class EditorSession
{
    private static Task<NativeStyle> RefineSourceStyleAsync(Bitmap source, Rectangle bounds, string text,
        Color foreground, Color background, NativeStyle style, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<NativeStyle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                NativeStyle refined;
                try
                {
                    refined = global::SnipStudio.SourceTextMatcher.RefineSizeOnUi(source, bounds, text,
                        foreground, background, style, token);
                }
                finally { global::SnipStudio.RichTextLayout.ReleaseProjectThreadEditor(); }
                completion.SetResult(refined);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.SetCanceled(token); }
            catch (Exception error) { completion.SetException(error); }
        })
        {
            IsBackground = true,
            Name = "Snip Studio source text matcher"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }
}
