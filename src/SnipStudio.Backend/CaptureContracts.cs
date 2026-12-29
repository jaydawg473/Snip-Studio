#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;

namespace SnipStudio.WinUI.Backend;

public enum CaptureKind { Rectangle, Freeform, Window, Monitor, AllMonitors }

/// <summary>One explicit user capture request. Coordinates in results are physical desktop pixels.</summary>
public sealed class CaptureRequest
{
    public nint OwnerWindow { get; init; }
    public bool KeepOwnerVisible { get; init; }
    /// <summary>True for New or Ctrl+N directly in the editor, with no menu or dialog to dismiss.</summary>
    public bool FromEditorNew { get; init; }
    public IReadOnlyList<nint> AdditionalWindowsToHide { get; init; } = Array.Empty<nint>();
    public CaptureKind Kind { get; init; } = CaptureKind.Rectangle;
    /// <summary>Interactive screenshots offer capture modes on the overlay by default.</summary>
    public bool AllowScreenshotModeChange { get; init; } = true;
    public int DelaySeconds { get; init; }
    public bool UseHdrColorCorrection { get; init; }
    public bool HideTaskbars { get; init; }
    public bool KeepPrimaryTaskbarVisible { get; init; } = true;
    public bool ShowScrollStripOutline { get; init; } = true;
    public uint? ScreenshotBorderArgb { get; init; }
    public int ScreenshotBorderWidth { get; init; } = 2;
}

public sealed record CapturedImage(byte[] PngBytes, int Width, int Height,
    int FrameCount = 1, string? Warning = null, bool StoppedEarly = false)
{
    // The floating picker can change the workflow after New was pressed.
    public bool IsScrolling { get; init; }
}

public sealed record CaptureProgress(int FrameCount, int Height, string Status);

public enum ScrollingReviewAppearance { Light, Dark }

public readonly record struct CaptureRectangle(int X, int Y, int Width, int Height)
{
    public Rectangle ToDrawingRectangle() => new(X, Y, Width, Height);
}
