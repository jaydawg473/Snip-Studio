using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace SnipStudio.WinUI;

internal sealed class DesktopWindowSizing
{
    private readonly Window window;
    private readonly FrameworkElement content;
    private readonly int minimumWidth;
    private readonly int minimumHeight;
    private XamlRoot? root;

    internal DesktopWindowSizing(Window window, WindowId placementOwner, int suggestedWidth, int suggestedHeight,
        int minimumWidth, int minimumHeight)
    {
        this.window = window;
        content = (FrameworkElement)window.Content;
        this.minimumWidth = minimumWidth;
        this.minimumHeight = minimumHeight;
        WindowId placement = placementOwner.Value == 0 ? window.AppWindow.Id : placementOwner;
        nint anchor = Win32Interop.GetWindowFromWindowId(placement);
        if (TryGetWorkArea(anchor, out RectInt32 work))
        {
            double scale = WindowScale(anchor);
            Center(work, Scale(suggestedWidth, scale), Scale(suggestedHeight, scale));
        }
        UpdateMinimums();
        content.Loaded += ContentLoaded;
        window.AppWindow.Changed += WindowChanged;
        window.Closed += WindowClosed;
    }

    internal void EnsureVisibleOn(WindowId placementOwner)
    {
        WindowId placement = placementOwner.Value == 0 ? window.AppWindow.Id : placementOwner;
        if (!TryGetWorkArea(Win32Interop.GetWindowFromWindowId(placement), out RectInt32 work)) return;

        PointInt32 position = window.AppWindow.Position;
        SizeInt32 size = window.AppWindow.Size;
        if (position.X >= work.X && position.Y >= work.Y && position.X + size.Width <= work.X + work.Width &&
            position.Y + size.Height <= work.Y + work.Height) return;
        Center(work, size.Width, size.Height);
    }

    private void Center(RectInt32 work, int desiredWidth, int desiredHeight)
    {
        int width = Math.Clamp(desiredWidth, 1, work.Width);
        int height = Math.Clamp(desiredHeight, 1, work.Height);
        // Win32 rcWork and this AppWindow overload both use virtual-screen coordinates.
        window.AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2, width, height));
    }

    private void ContentLoaded(object sender, RoutedEventArgs args)
    {
        if (root is not null) root.Changed -= RootChanged;
        root = content.XamlRoot;
        if (root is not null) root.Changed += RootChanged;
        UpdateMinimums();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateMinimums();

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidPresenterChange) UpdateMinimums();
    }

    private void UpdateMinimums()
    {
        if (window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
        nint handle = Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        double scale = WindowScale(handle);
        int width = Scale(minimumWidth, scale), height = Scale(minimumHeight, scale);
        if (TryGetWorkArea(handle, out RectInt32 work))
        {
            width = Math.Min(width, work.Width);
            height = Math.Min(height, work.Height);
        }
        if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
        if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        if (root is not null) root.Changed -= RootChanged;
        content.Loaded -= ContentLoaded;
        window.AppWindow.Changed -= WindowChanged;
        window.Closed -= WindowClosed;
    }

    private static int Scale(int size, double scale) => (int)Math.Ceiling(size * scale);

    private static double WindowScale(nint window) => Math.Max(96u, GetDpiForWindow(window)) / 96d;

    internal static bool TryGetWorkArea(nint window, out RectInt32 work)
    {
        work = default;
        if (window == 0) return false;
        nint monitor = MonitorFromWindow(window, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return false;
        work = new RectInt32(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        return work.Width > 0 && work.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
