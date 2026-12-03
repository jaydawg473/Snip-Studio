namespace SnipStudio.WinUI;

internal static class PassiveEditorSurfaceClose
{
    internal static async Task<bool> TryDrainAsync(Task? settled, Func<bool> dismiss, TimeSpan timeout)
    {
        if (settled is null || settled.IsCompleted || !dismiss()) return false;
        try
        {
            await settled.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
