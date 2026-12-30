using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SnipStudio.WinUI.Backend;
using ScrollingCaptureService = SnipStudio.ScrollingCaptureService;

internal static partial class Program
{
    private static int assertions;
    private static readonly List<string> completedGroups = new();
    private static readonly List<object> performance = new();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--scroll-review-smoke"]) return CheckScrollReviewWindow();
        if (args.Length == 2 && args[0] == "--scroll-overlay-replay") return CheckOverlayReplay(args[1]);
        if (args.Length == 2 && args[0] == "--chat-card-replay") return CheckChatCardReplay(args[1]);
        if (args.Length == 2 && args[0] == "--long-list-replay") return CheckLongListReplay(args[1]);
        if (args is ["--scroll-speed"]) return CheckScrollSpeed();
        if (args is ["--scroll-motion-check"])
        {
            int failures = 0;
            foreach (Func<Task> check in new Func<Task>[] { CheckSparseChatJoinAsync, CheckChatFadeAsync,
                CheckChatMotionAsync, CheckFloatingFooterAsync, CheckScrollReliabilityAsync })
            {
                try
                {
                    check().GetAwaiter().GetResult();
                    Console.WriteLine(check.Method.Name + " passed");
                }
                catch (InvalidOperationException error)
                {
                    failures++;
                    Console.Error.WriteLine(check.Method.Name + " failed. " + error.Message);
                }
            }
            return failures == 0 ? 0 : 1;
        }
        if (args.Length == 5 && args[0] == "--scroll-replay" &&
            int.TryParse(args[3], out int xShift) && int.TryParse(args[4], out int yShift))
            return CheckScrollReplay(args[1], args[2], xShift, yShift);
        if (args is ["--scroll-edge-fixture"]) return RunScrollDesktopFixture(0);
        if (args is ["--scroll-edge-check"]) return CheckScrollDesktop(edge: true);
        if (args is ["--scroll-desktop-fixture"]) return RunScrollDesktopFixture(12);
        if (args is ["--scroll-desktop-check"]) return CheckScrollDesktop();
        if (args is ["--scroll-bottom-fixture"]) return RunScrollDesktopFixture(12, atBottom: true);
        if (args is ["--scroll-bottom-check"]) return CheckScrollDesktop(atBottom: true);
        if (args.Length == 3 && args[0] == "--ocr-worker-checks" && args[1] == "--output")
        {
            try { return CheckWorkerLifecycle(args[2]).GetAwaiter().GetResult(); }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Length == 3 && args[0] == "--replace-baseline" && args[1] == "--output") return RunReplaceBaseline(args[2]);
        if (args.Length == 3 && args[0] == "--settings-recovery" && args[1] == "--output") return RunSettingsRecoveryChecks(args[2]);
        if (args.Length == 4 && args[0] == "--translation-smoke" && args[2] == "--output") return RunTranslationSmoke(args[1], args[3]);
        if (args.Length == 3 && args[0] == "--recording-media" && args[1] == "--output") return RunRecordingMediaChecks(args[2]);
        if (args.Length == 3 && args[0] == "--recording-export-speed" && args[1] == "--output") return RunRecordingExportSpeedChecks(args[2]);
        if (args.Length == 3 && args[0] == "--capture-paint-speed" && args[1] == "--output") return RunCapturePaintSpeedChecks(args[2]);
        if (args.Length == 3 && args[0] == "--capture-ready-speed" && args[1] == "--output") return RunCaptureReadySpeedChecks(args[2]);
        if (args is ["--explorer-line-edit", "--output", var folder])
        {
            string path = Path.GetFullPath(folder);
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()) return 2;
            Directory.CreateDirectory(path);
            using StaContext sta = new();
            SynchronizationContext.SetSynchronizationContext(sta);
            try
            {
                sta.Run(CheckExplorerLineEditAsync(path));
                Console.WriteLine($"Explorer filename edit passed {assertions} assertions.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }
        if (args.Length == 4 && args[0] == "--video-smoke" && args[2] == "--output") return RunVideoSmoke(args[1], args[3]);
        if (args.Length == 4 && args[0] == "--ocr-replay")
        {
            using var pump = new StaContext();
            SynchronizationContext.SetSynchronizationContext(pump);
            return pump.RunWithResult(RunOcrReplayAsync(args[1], args[2], args[3]));
        }
        if (args.Length == 4 && args[0] == "--ocr-fixtures" && args[2] == "--output") return RunOcrFixtures(args[1], args[3]);
        if ((args.Length == 4 || (args.Length == 6 && args[4] == "--replay")) &&
            args[0] == "--ocr-benchmark" && int.TryParse(args[2], out int seed) &&
            int.TryParse(args[3], out int count) && count is >= 1 and <= 1000)
            return RunOcrBenchmarkAsync(args[1], seed, count, args.Length == 6 ? args[5] : null).GetAwaiter().GetResult();
        if (args.Length == 4 && args[0] == "--update-installer-smoke" && args[2] == "--output")
            return RunUpdateInstallerSmokeAsync(args[1], args[3]).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--settings-worker") return RunSettingsWorker(args[1]);
        if (args.Length == 2 && args[0] == "--verify-settings-workers") return VerifySettingsWorkers(args[1]);
        if (args.Length != 2 || args[0] != "--output")
        {
            Console.Error.WriteLine("Usage: SnipStudio.Migration.Checks --output <empty evidence directory>");
            return 2;
        }
        string output = Path.GetFullPath(args[1]);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            Console.Error.WriteLine("Use an empty evidence directory; these checks never replace existing evidence.");
            return 2;
        }
        Directory.CreateDirectory(output);
        using StaContext context = new();
        SynchronizationContext.SetSynchronizationContext(context);
        Stopwatch clock = Stopwatch.StartNew();
        string? failure = null;
        bool passed = false;
        try
        {
            context.Run(CheckWorkflowsAsync(output));
            passed = true;
            return 0;
        }
        catch (Exception exception)
        {
            failure = exception.ToString();
            Console.Error.WriteLine(failure);
            return 1;
        }
        finally
        {
            clock.Stop();
            var evidence = new
            {
                CheckedUtc = DateTimeOffset.UtcNow,
                Passed = passed,
                Assertions = assertions,
                CompletedGroups = completedGroups,
                Performance = performance,
                ElapsedMilliseconds = clock.ElapsedMilliseconds,
                Scope = "Public editing backend on an STA context, exact values, rendered pixels/history, a hidden-control message loop, OCR ownership and cancellation, capture validation, synthetic scrolling partial-result and taskbar restoration checks, and atomic video copy with opaque fixtures. No native WinUI interaction, live OCR accuracy, live capture/scrolling, recording/audio/playback, installation, or physical monitor acceptance.",
                Failure = failure
            };
            string json = JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(output, "migration-checks.json"), json, new UTF8Encoding(false));
            Console.WriteLine(json);
            SynchronizationContext.SetSynchronizationContext(null);
        }
    }

    private static async Task CheckWorkflowsAsync(string output)
    {
        CheckSavedCaptureBaseline();
        completedGroups.Add("Autosave marks only the exact captured revision and rejects stale image identity");
        await CheckShapeSelectionAndMovementAsync();
        completedGroups.Add("Shape pixels, selection, movement and history");
        await CheckAnnotationDragPreviewAsync();
        completedGroups.Add("Detached object drag layers preserve stacking, transparency and history");
        CheckObjectGestureGeometry();
        completedGroups.Add("Object drag threshold, rotation, anchored resize, arrow preview, and visible placement point");
        CheckCropFrameGeometry();
        await CheckCropAndSourceRemovalAsync(output);
        await CheckBoundImageOpenAndFinalPublicationAsync(output);
        completedGroups.Add("Crop, source-area removal, atomic export and reopening");
        await CheckTextFidelityAsync();
        completedGroups.Add("Exact text values, source style values, edits and history");
        CheckTextEditorContrast();
        completedGroups.Add("Light, dark, and mixed rich-text foregrounds get a readable editor background");
        await CheckIndependentMessageLoopLifecycleAsync();
        completedGroups.Add("Rich-text editing survives another STA's bounded message-loop startup and exit");
        await CheckEmojiAndEraseAsync();
        await CheckPartialEraserAsync(output);
        completedGroups.Add("Round and square partial erasing, history, editable projects and movement");
        await CheckPenEditingAsync(output);
        completedGroups.Add("Pen color, size, tip geometry, preserved cutouts and project round trips");
        await CheckHighlightBlockAsync(output);
        completedGroups.Add("Single rectangular highlight across multiple rows without OCR, undo and persistence");
        await CheckHighlightEditingAsync(output);
        completedGroups.Add("Editing block, freehand and multi-band highlights, undo and persistence");
        await CheckLayerCommandsAsync(output);
        completedGroups.Add("Duplicate and layer ordering, stale selections, undo and project persistence");
        CheckEmojiClickPlacement();
        completedGroups.Add("Emoji artwork, topmost erasing, delete and erase-all history");
        await CheckSelectionOwnershipAndContinuousEraseAsync();
        completedGroups.Add("Stale selection ownership, resize and continuous eraser transaction");
        await CheckClippedAndLinePropertiesAsync();
        completedGroups.Add("Horizontal/vertical line and partially cropped object properties preserve geometry");
        await CheckEndpointPropertiesAsync();
        completedGroups.Add("Line and arrow endpoints plus styling commit as one undoable edit");
        await CheckCaptureReadyAsync();
        using var originalTextFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
        CheckOcrDtoOwnership();
        CheckOcrVerticalReadingOrder();
        CheckOcrProgressReadingOrder();
        CheckNativeAlternates();
        CheckNativeCode();
        CheckNativeOrder();
        CheckNativeCells();
        CheckNativeFiles();
        CheckNativePaths();
        CheckTreeLabels();
        CheckRadioControls();
        CheckEditFields();
        CheckInterfaceRows();
        CheckCommandGlyphs();
        CheckButtonRows();
        CheckActionStrip();
        CheckEndControls();
        CheckSyntaxRows();
        CheckStyleCoverage();
        CheckCardOrder();
        CheckTextPane();
        CheckNumericControls();
        CheckItalicRuns();
        CheckMailHeader();
        CheckTaggedLabels();
        CheckOcrFieldLabels();
        CheckOcrInlineIntervals();
        CheckPairedReadouts();
        CheckOcrGreenPlanes();
        CheckPrintedIdentifiers();
        CheckOcrPrintedSeparators();
        CheckMoneyRuns();
        CheckViewerHeader();
        CheckClosingPunctuation();
        CheckOcrCopyRowOrder();
        CheckOcrBinaryGlyphs();
        CheckOcrUncertainty();
        CheckFinalImageComparison();
        CheckFieldReview();
        CheckFinalBoundaries();
        CheckInlineTime();
        CheckSparseReview();
        CheckNumericRead();
        CheckFormGap();
        CheckInlinePathGap();
        CheckSplitCaption();
        CheckProseRuns();
        CheckTableOmissions();
        CheckOcrNativeList();
        CheckOcrMissingWord();
        CheckOcrFormOrder();
        CheckOcrCodePanel();
        CheckOcrCheckbox();
        CheckOcrInitials();
        CheckOcrNativeStops();
        CheckOcrRichTerminal();
        CheckOcrShortCells();
        CheckBitmapGrid();
        CheckMonoColumns();
        CheckRepeatedRowIcons();
        CheckMonoPane();
        CheckConsoleWindow();
        CheckDisplayPunctuation();
        CheckStatusPills();
        CheckGridOrder();
        CheckWordSpacing();
        CheckCountColumn();
        CheckFlushCaption();
        CheckCopyReview();
        CheckNativeLabels();
        CheckOcrIncompleteCells();
        CheckOcrStatusIndicators();
        CheckOcrTerminalTable();
        using var afterOcr = StringFormat.GenericTypographic;
        Check(afterOcr.Alignment == originalTextFormat.Alignment && afterOcr.LineAlignment == originalTextFormat.LineAlignment &&
            afterOcr.FormatFlags == originalTextFormat.FormatFlags, "OCR does not mutate the shared text layout defaults for later snips");
        CheckOcrFieldLayout();
        CheckOcrChatGraphics();
        completedGroups.Add("Public OCR line and word ownership and exact strings");
        CheckNativeOcrSelectionIndex();
        completedGroups.Add("OCR selection preserves original row indices and duplicate-word character offsets");
        CheckOcrBlankStartSelection();
        completedGroups.Add("Blank-start OCR drags select an area without pulling in neighboring text");
        CheckRecognizedTextSpotlightLayout(output);
        completedGroups.Add("Recognized-text reveal bands preserve original ink and dense Explorer spacing");
        await CheckTaskbarDiscardProtocolAsync();
        completedGroups.Add("Taskbar discard protocol requires a commit and rechecks each target");
        CheckRecognizedTable();
        CheckDiskUsageTable();
        CheckNumericHeadings();
        completedGroups.Add("OCR table geometry, exact cells, and safe clipboard formats");
        CheckDarkOcrPreparation();
        completedGroups.Add("Dark OCR preparation preserves pixel positions and leaves light, mixed, and blank frames intact");
        await CheckRuledGridRecoveryAsync();
        await CheckInlineLinkRecoveryAsync();
        await CheckPathRecoveryAsync();
        CheckShortWords();
        CheckInlineNumbers();
        CheckIdentifierGlyphs();
        CheckOcrFontProof();
        CheckFileListSpacing();
        CheckChatGraphics();
        CheckOcrRegionDetector();
        CheckOcrConsensus();
        CheckOcrEnsemble();
        CheckOcrCodeLayout();
        CheckOcrPanelSymbols();
        CheckOcrCodeGlyphs();
        CheckOcrMonospace();
        CheckOcrNumericPunctuation();
        await CheckDirectCaptureAsync();
        completedGroups.Add("Ruled table OCR recovers missed cells and preserves existing identifiers and blank cells");
        await CheckFileDropAsync(output);
        completedGroups.Add("Windows file drop data, validation, cancellation and image readback");
        CheckOfflineOcrRecovery();
        CheckOcrFilenameSpacing();
        CheckOcrPunctuationRecovery();
        await CheckColoredCaretRecoveryAsync();
        CheckOcrExtensionFootprint();
        CheckTerminalOcrRecovery();
        CheckTerminalOcrPathReview();
        CheckTerminalOcrSwitchReview();
        CheckTerminalOcrPromptRecovery();
        CheckTerminalOcrSideLabels();
        CheckSparseOcrColumnRecovery();
        await CheckSparseOcrBatchesAsync();
        CheckHighlightedFilenameRecovery();
        CheckMissingFileSizeRecovery();
        CheckFileSizeAmountRecovery();
        CheckCaptionIcons();
        CheckOcrClockBounds();
        CheckSparseTableRecovery();
        CheckCorroboratedFileSizeUnits();
        CheckVerifiedDllSuffixes();
        CheckCorroboratedFilenameLetters();
        CheckClippedTableLabelRecovery();
        await CheckOcrTextResizeAsync();
        await CheckOcrBatchStylesAsync();
        await CheckOcrNavigationAfterLineEditAsync();
        CheckCorroboratedInteriorOcrRecovery();
        CheckGraphicAdjacentOcrRecovery();
        await CheckCorroboratedOcrTimestampRecoveryAsync();
        await CheckSplitOcrColonRecoveryAsync();
        CheckClippedEdgeOcrRecovery();
        CheckInterruptedLineOcrRecovery();
        await CheckFragmentedOcrRowsAsync();
        CheckOcrRichTextStability();
        CheckAngledOcrSelection();
        await CheckAngledOcrEraseAsync();
        CheckOfflinePrivacyBoundaries();
        completedGroups.Add("Independent OCR row, timestamp, terminal and clipped-edge agreement, reading order and protected geometry");
        CheckDocumentIconRaster();
        completedGroups.Add("OCR excludes raster-proven icons and preserves original text and source clipping");
        await CheckOcrNoteEditRoutingAsync();
        completedGroups.Add("Editable note ink takes priority over another note's frame and ambiguous OCR overlaps preserve the image");
        await CheckOcrLineColorAtPanelBoundaryAsync();
        completedGroups.Add("Recognized text preserves the ink and panel colors at a contrasting panel boundary");
        CheckOcrTextWeight();
        completedGroups.Add("Source text formatting preserves regular and bold characters on light and dark snips");
        await CheckReviewedTranslationWritebackAsync();
        completedGroups.Add("Reviewed translation updates eligible notes and raster text together with one Undo");
        await CheckRecognizedTextReviewAsync();
        completedGroups.Add("Batch OCR editing and selected-word translation preserve surrounding pixels and undo together");
        await CheckInkOpacityAsync(output);
        completedGroups.Add("Shapes and freehand or snapped highlights preserve chosen opacity");
        await CheckNativeOcrCancellationAsync();
        completedGroups.Add("Windows OCR cancellation and completion return independently before cleanup");
        await CheckCancellationAndInvalidEditsAsync();
        completedGroups.Add("Pre-canceled OCR and invalid edits preserve current work");
        await CheckCaptureRequestCancellationAsync();
        completedGroups.Add("Capture request rejection and pre-canceled calls without desktop input");
        CheckScreenshotModePicker(output);
        completedGroups.Add("Screenshot mode picker switches capture targets and preserves frozen pixels");
        CheckVisibleTextExtent();
        CheckVisibleExtensionReview();
        await CheckStationaryPageAsync();
        await CheckMultipleViewTailAsync();
        await CheckBackgroundReferenceAsync();
        await CheckSparseChatJoinAsync();
        await CheckScrollReliabilityAsync();
        await CheckFullPaneCaptureAsync();
        await CheckFloatingFooterAsync();
        await CheckChatMotionAsync();
        await CheckChatFadeAsync();
        Check(ScrollingCaptureService.ValidatedBottom(411, 900, edge => edge <= 842) == 842 &&
            ScrollingCaptureService.ValidatedBottom(-510, -30, edge => edge <= -86) == -86 &&
            ScrollingCaptureService.ValidatedBottom(411, 900, _ => false) == 411 &&
            ScrollingCaptureService.ValidatedBottom(411, 900, _ => true) == 900,
            "Keep every verified row above a footer or covering window, including on a negative-coordinate screen");
        CheckCaptureDelayHud(output);
        completedGroups.Add("Compact capture countdown layout, timer and cancellation");
        await CheckWindowsShareAttachmentAsync();
        completedGroups.Add("Windows Share carries a readable PNG attachment and bitmap");
        await CheckCaptureFailureRecoveryAsync();
        CheckRecordingAdjustmentRepaint();
        completedGroups.Add("Recording area moves and resizes repaint the same desktop pixels as a clean render");
        await CheckRecordingReliabilityAsync(output);
        completedGroups.Add("Recorder startup cancellation, retry and signed stereo PCM mixing");
        await CheckVideoCopyAsync(output);
        completedGroups.Add("Video-copy file transaction, exact bytes, cancellation and failure preservation (non-video fixture)");
        await CheckPreferencesAsync(output);
        CheckLegacySettingsImport(output);
        completedGroups.Add("Settings stale per-field merges, parallel recent writes, recovery and unknown JSON preservation");
        CheckDesktopShellContracts();
        await CheckInstallerTransferAsync(output);
        completedGroups.Add("Verified in-app installer download, release integrity, publisher trust, and safe file publication");
        completedGroups.Add("Taskbar capture arguments and exact repository installer links");
        PrepareSettingsWorkerFixture(output);
        await MeasureLargeImageWorkAsync(output);
        completedGroups.Add("Controlled large-image operation timings and sampled process memory");
    }

    private static void CheckSavedCaptureBaseline()
    {
        using EditorSession session = new();
        byte[] source = CreateImage(160, 100);
        session.OpenImageBytes(source);
        var baseline = session.GetCaptureBaseline();
        Check(session.IsDirty, "A new capture starts without a saved baseline");
        Check(session.TryRecordSavedCapture(baseline) && !session.IsDirty && session.Revision == baseline.Revision,
            "Completing the save of the exact original marks it clean without changing history");

        session.OpenImageBytes(source);
        baseline = session.GetCaptureBaseline();
        Check(session.AddShape(AnnotationShape.Rectangle, new(20, 20), new(100, 70), 0xFFFF0000, 2),
            "An annotation can be added while the original is saving");
        long editedRevision = session.Revision;
        Check(session.TryRecordSavedCapture(baseline) && session.IsDirty && session.Revision == editedRevision,
            "The original still belongs to the edited capture and its newer changes stay dirty");

        session.OpenImageBytes(source);
        Check(!session.TryRecordSavedCapture(baseline) && session.IsDirty,
            "Identical replacement bytes are a distinct document and cannot inherit a stale autosave");
    }

    private static async Task CheckShapeSelectionAndMovementAsync()
    {
        byte[] source = CreateImage(360, 240);
        using EditorSession session = new();
        session.OpenImageBytes(source);
        Check(session.AnnotationCount == 0 && session.HitTest(new(50, 50)) == -1, "Source pixels are not editable annotations");
        long initialRevision = session.Revision;
        Check(session.AddShape(AnnotationShape.Rectangle, new(120, 90), new(24, 20), 0xFFFF0000, 4, 0xFF123456), "Reverse rectangle drag commits");
        Check(session.AnnotationCount == 1 && session.Revision > initialRevision, "One shape creates one annotation and revision");
        var shape = session.GetAnnotation(0) ?? throw new InvalidOperationException("Missing rectangle snapshot");
        Check(shape.Shape?.Shape == AnnotationShape.Rectangle && shape.Text is null && shape.Emoji is null, "Detached annotation identifies its concrete shape");
        Check(shape.Shape!.FillArgb == 0xFF123456 && shape.Shape.OutlineArgb == 0xFFFF0000 && shape.Shape.OutlineWidth == 4, "Shape stores exact chosen colors and width");
        Check(shape.Bounds.X <= 24 && shape.Bounds.Y <= 20 && shape.Bounds.Width >= 96 && shape.Bounds.Height >= 70, "Reverse drag keeps source geometry");
        Check(session.HitTest(new(60, 50), 1) == 0, "Filled interior is selectable");
        byte[] rectangle = (await session.RenderPreviewAsync()).PngBytes;
        Check(Pixel(rectangle, 60, 50) == 0xFF123456, "Filled shape renders the requested source color");
        Check(Pixel(rectangle, 10, 10) == Pixel(source, 10, 10), "Shape preserves source pixels outside its bounds");
        Check(session.MoveAnnotation(0, new(130, 0)), "Moving a selected annotation commits");
        var moved = session.GetAnnotation(0)!;
        Check(moved.Bounds.X == shape.Bounds.X + 130 && moved.Bounds.Y == shape.Bounds.Y, "Move keeps exact source-pixel translation");
        Check(shape.Bounds.X != moved.Bounds.X && shape.Revision < moved.Revision, "Prior snapshot remains detached from a move");
        byte[] movedPixels = (await session.RenderPreviewAsync()).PngBytes;
        Check(Pixel(movedPixels, 60, 50) == Pixel(source, 60, 50), "Moving reveals original pixels at the old location");
        Check(Pixel(movedPixels, 190, 50) == 0xFF123456, "Moved object renders at the destination");
        session.Undo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(rectangle), "Undo move restores exact previous pixels");
        session.Redo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(movedPixels), "Redo move restores exact destination pixels");
        long beforeNoOp = session.Revision;
        Check(!session.MoveAnnotation(0, new(0, 0)) && session.Revision == beforeNoOp, "Zero-distance move creates no history");

        foreach (AnnotationShape kind in new[] { AnnotationShape.Line, AnnotationShape.Arrow, AnnotationShape.Ellipse })
        {
            using EditorSession drawing = new();
            drawing.OpenImageBytes(source);
            Check(drawing.AddShape(kind, new(30, 30), new(220, 160), 0xFF008000, 4, kind == AnnotationShape.Ellipse ? 0xFFFF8000 : null), "Shape commits: " + kind);
            Check(drawing.GetAnnotation(0)?.Shape?.Shape == kind, "Shape snapshot preserves kind: " + kind);
            byte[] rendered = (await drawing.RenderPreviewAsync()).PngBytes;
            Check(PixelHash(rendered) != PixelHash(source), "Shape changes rendered pixels: " + kind);
            if (kind == AnnotationShape.Ellipse) Check(Pixel(rendered, 125, 95) == 0xFFFF8000, "Ellipse center uses the requested fill color");
            drawing.Undo();
            Check(PixelHash((await drawing.RenderPreviewAsync()).PngBytes) == PixelHash(source), "Undo shape restores every source pixel: " + kind);
            drawing.Redo();
            Check(PixelHash((await drawing.RenderPreviewAsync()).PngBytes) == PixelHash(rendered), "Redo shape reproduces every rendered pixel: " + kind);
        }
    }

    private static async Task CheckCropAndSourceRemovalAsync(string output)
    {
        byte[] source = CreateImage(360, 240);
        using EditorSession session = new();
        session.OpenImageBytes(source);
        session.AddShape(AnnotationShape.Rectangle, new(90, 80), new(160, 140), 0xFF000000, 2, 0xFF804020);
        var before = session.GetAnnotation(0)!;
        byte[] original = (await session.RenderPreviewAsync()).PngBytes;
        Check(session.Crop(new(290, 200), new(40, 30)), "Reverse crop drag commits");
        Check(session.ImageWidth == 250 && session.ImageHeight == 170, "Crop keeps the requested source dimensions");
        var after = session.GetAnnotation(0)!;
        Check(after.Bounds.X == before.Bounds.X - 40 && after.Bounds.Y == before.Bounds.Y - 30, "Crop translates annotation geometry with the image");
        byte[] cropped = (await session.RenderPreviewAsync()).PngBytes;
        Check(PixelHash(cropped) == CropPixelHash(original, new Rectangle(40, 30, 250, 170)), "Crop preserves every retained rendered pixel");
        session.Undo();
        Check(session.ImageWidth == 360 && session.ImageHeight == 240 && PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(original), "Undo crop restores original size and pixels");
        session.Redo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(cropped), "Redo crop restores retained pixels");
        long revision = session.Revision;
        Check(!session.Crop(new(0, 0), new(250, 170)) && session.Revision == revision, "Cropping to the entire image adds no undo step");
        Expect<ArgumentException>(() => session.Crop(new(10, 10), new(11, 11)), "Sub-two-pixel crop is rejected");
        Check(session.Revision == revision && session.ImageWidth == 250, "Rejected crop preserves size and history");
        string saved = Path.Combine(output, "cropped.png");
        SaveSnapshotResult savedResult = await session.SaveAsync(saved);
        Check(savedResult.SavedCurrentRevision && !session.IsDirty, "Saving cropped work records its current revision");
        using EditorSession reopened = new();
        reopened.Open(saved);
        Check(reopened.ImageWidth == 250 && reopened.ImageHeight == 170 && reopened.AnnotationCount == 0, "Flattened export reopens as an image of the correct dimensions");
        Check(PixelHash((await reopened.RenderPreviewAsync()).PngBytes) == PixelHash(cropped), "Export and reopen retain every cropped rendered pixel");

        using EditorSession removing = new();
        removing.OpenImageBytes(source);
        Check(removing.RemoveArea(new(100, 100), new(20, 20), 0x00000000), "Removing a source area accepts a reverse drag and transparent background");
        byte[] removed = (await removing.RenderPreviewAsync()).PngBytes;
        Check(Pixel(removed, 50, 50) == 0x00000000, "Remove area writes the requested transparent pixel");
        Check(Pixel(removed, 15, 15) == Pixel(source, 15, 15) && Pixel(removed, 110, 110) == Pixel(source, 110, 110), "Source-area removal preserves pixels outside the region");
        removing.Undo();
        Check(PixelHash((await removing.RenderPreviewAsync()).PngBytes) == PixelHash(source), "Undo source-area removal restores every source pixel");
        removing.Redo();
        Check(PixelHash((await removing.RenderPreviewAsync()).PngBytes) == PixelHash(removed), "Redo source-area removal preserves alpha and pixels");
    }

    private static async Task CheckTextFidelityAsync()
    {
        const string text = "T0000DEMO0000A0O1lI_Example_Details.pdf\r\nDEMO0000000001AaBb00_Example_Details (1).pdf\r\n00001234 A0O1lI\r\n00001234 A0O1lI";
        using EditorSession session = new();
        byte[] source = CreateImage(640, 240);
        session.OpenImageBytes(source);
        int index = session.AddText(text, new(12, 15), 0xFF175AA0, 12, 610, minimumHeight: 90);
        Check(index == 0 && session.AnnotationCount == 1, "Text creates an editable annotation");
        var original = session.GetAnnotation(index)!;
        Check(original.Text is not null && original.Shape is null && original.Emoji is null, "Text snapshot has the expected type");
        Check(original.Text!.Text == text, "Plain text preserves identifiers, leading zeros, case, whitespace and duplicate lines exactly");
        Check(original.Text.Argb == 0xFF175AA0 && original.Text.FontSize == 12 && original.Text.LayoutWidth == 610 && original.Text.MinimumHeight == 90, "Text keeps chosen color, source-pixel font size, width and height");
        Check(!string.IsNullOrWhiteSpace(original.Text.Rtf) && !string.IsNullOrWhiteSpace(original.Text.FontFamily), "Text exposes detached formatting for continued editing");
        Check(original.Bounds.X == 12 && original.Bounds.Y == 15, "Text starts at its requested source location");
        byte[] firstPixels = (await session.RenderPreviewAsync()).PngBytes;
        Check(PixelHash(firstPixels) != PixelHash(source), "Text produces visible rendered output");
        Check(session.MoveAnnotation(index, new(8, 5)), "Text can be moved as an object");
        var moved = session.GetAnnotation(index)!;
        Check(moved.Text!.Text == text && moved.Text.Rtf == original.Text.Rtf && moved.Text.FontSize == 12 && moved.Text.Argb == 0xFF175AA0, "Moving text preserves exact content and source style");
        Check(moved.Bounds.X == 20 && moved.Bounds.Y == 20, "Text move changes only the location");
        const string edited = "00000042_Aa-01.pdf\r\n00000042_Aa-01.pdf\r\nQuantity 0007";
        Check(session.UpdateText(index, edited, 0xFF8B008B, 16, 600, minimumHeight: 85), "Text edit commits");
        var updated = session.GetAnnotation(index)!;
        Check(updated.Text!.Text == edited && updated.Text.Argb == 0xFF8B008B && updated.Text.FontSize == 16 && updated.Text.LayoutWidth == 600 && updated.Text.MinimumHeight == 85, "Text edit retains exact user changes and formatting values");
        Check(original.Text.Text == text && original.Text.FontSize == 12, "Older text snapshot remains unchanged after editing");
        byte[] editedPixels = (await session.RenderPreviewAsync()).PngBytes;
        Check(PixelHash(editedPixels) != PixelHash(firstPixels), "Edited text is reflected in rendered output");
        session.Undo();
        var undone = session.GetAnnotation(index)!;
        Check(undone.Text!.Text == text && undone.Text.Argb == 0xFF175AA0 && undone.Text.FontSize == 12 && undone.Bounds.X == 20, "Undo text edit restores content and formatting while retaining the preceding move");
        session.Undo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(firstPixels), "Undo text move restores exact prior pixels");
        session.Redo(); session.Redo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(editedPixels), "Redo text movement and edit restore exact rendered pixels");
        long beforeFailure = session.Revision;
        Expect<ArgumentException>(() => session.UpdateText(index, "different plain value", 0xFF000000, 16, 600, original.Text.Rtf), "Mismatched rich text is rejected");
        Check(session.Revision == beforeFailure && session.GetAnnotation(index)!.Text!.Text == edited, "Failed rich-text replacement preserves the user's current edit and history");
    }

    private static void CheckEmojiClickPlacement()
    {
        using EditorSession session = new();
        session.OpenImageBytes(CreateImage(62, 34));
        Check(session.PlaceEmoji("smile", new(0, 0)), "A single image point places the chosen emoji");
        var first = session.GetAnnotation(0)?.Emoji;
        Check(first is { Key: "smile", Frame: { X: 0, Y: 0, Width: > 0 and <= 62, Height: > 0 and <= 34 } },
            "Click placement keeps the sticker inside a small image at the top-left corner");
        Check(session.PlaceEmoji("smile", new(61, 33)), "The same sticker can be placed again without reselecting it");
        var last = session.GetAnnotation(1)?.Emoji;
        Check(last is not null && Math.Abs(last.Frame.X + last.Frame.Width - 62) < 0.01 &&
            Math.Abs(last.Frame.Y + last.Frame.Height - 34) < 0.01, "Far-edge placement clamps the entire sticker to the image");
        session.Undo();
        Check(session.AnnotationCount == 1, "Undo removes only the most recent sticker");
    }

    private static async Task CheckEmojiAndEraseAsync()
    {
        byte[] source = CreateImage(360, 240);
        using EditorSession session = new();
        session.OpenImageBytes(source);
        Check(session.AddEmoji("smile", new(40, 40), new(120, 120), 25), "Embedded emoji artwork commits");
        var emoji = session.GetAnnotation(0)!;
        Check(emoji.Emoji?.Key == "smile" && emoji.Emoji.RotationDegrees == 25 && emoji.Emoji.Frame.Width == 80 && emoji.Emoji.Frame.Height == 80, "Emoji snapshot preserves catalog identity and geometry");
        byte[] sticker = (await session.RenderPreviewAsync()).PngBytes;
        Check(PixelHash(sticker) != PixelHash(source), "Emoji artwork renders without a font substitution");
        Check(session.RemoveAnnotation(0) && session.AnnotationCount == 0, "Selected-object delete removes the emoji");
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(source), "Deleting the annotation reveals every original source pixel");
        session.Undo();
        Check(session.AnnotationCount == 1 && PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(sticker), "Undo delete restores exact artwork and placement");
        Check(!session.RemoveAnnotation(-1) && session.GetAnnotation(-1) is null, "Missing selected object is not mistaken for the first annotation");
        session.AddShape(AnnotationShape.Rectangle, new(150, 40), new(260, 130), 0xFF000000, 2, 0xFFFF0000);
        session.AddShape(AnnotationShape.Ellipse, new(170, 60), new(240, 120), 0xFF000000, 2, 0xFF008000);
        byte[] layered = (await session.RenderPreviewAsync()).PngBytes;
        Check(session.HitTest(new(205, 90), 1) == 2, "Selection chooses the visible topmost overlapping annotation");
        Check(session.EraseAt(new(205, 90), 1) && session.AnnotationCount == 2, "Eraser removes one topmost object per operation");
        Check(Pixel((await session.RenderPreviewAsync()).PngBytes, 205, 90) == 0xFFFF0000, "Erasing the top object preserves the underlying annotation");
        session.Undo();
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(layered), "Undo erasing restores the exact layered render");
        Check(session.EraseAllAnnotations() && session.AnnotationCount == 0, "Erase-all removes every annotation in one action");
        Check(PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(source), "Erase-all retains every captured source pixel");
        long revision = session.Revision;
        Check(!session.EraseAllAnnotations() && session.Revision == revision, "Repeated erase-all on an empty annotation set creates no history");
        session.Undo();
        Check(session.AnnotationCount == 3 && PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(layered), "Single Undo restores all erased annotations");

        // The same click lands ten pixels from the center of a two-pixel line.
        Check(session.AddShape(AnnotationShape.Line, new(80, 190), new(250, 190), 0xFF000000, 2),
            "Create an isolated line for eraser diameter checks");
        ImagePoint[] nearLine = [new(160, 200)];
        long beforeMiss = session.Revision;
        var withLine = PixelHash((await session.RenderPreviewAsync()).PngBytes);
        Check(!session.ErasePath(nearLine, 6) && session.Revision == beforeMiss && session.AnnotationCount == 4,
            "A 12-pixel eraser misses the line without creating an undo entry");
        Check(session.ErasePath(nearLine, 12) && session.AnnotationCount == 3 &&
            PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(layered),
            "A 24-pixel eraser at the same point removes only the nearby line");
        session.Undo();
        Check(session.AnnotationCount == 4 && PixelHash((await session.RenderPreviewAsync()).PngBytes) == withLine,
            "Undo restores the exact pixels before the larger eraser click");

        using EditorSession square = new();
        square.OpenImageBytes(CreateImage(240, 160));
        square.AddShape(AnnotationShape.Rectangle, new(20, 20), new(220, 140), 0xFF000000, 2);
        var frameOnly = PixelHash((await square.RenderPreviewAsync()).PngBytes);
        square.AddShape(AnnotationShape.Line, new(109, 89), new(160, 89), 0xFF000000, 1);
        var both = PixelHash((await square.RenderPreviewAsync()).PngBytes);
        long unchanged = square.Revision;
        // The endpoint is within the square in both axes, but over 12 pixels away radially.
        ImagePoint[] corner = [new(100, 80)];
        Check(!square.ErasePath(corner, 10, square: false) && square.Revision == unchanged,
            "Round eraser misses a fine line just inside the square corner");
        Check(!square.ErasePath([new(98, 80)], 10, square: true) && square.Revision == unchanged,
            "Square eraser misses a fine line one pixel beyond its edge and preserves hollow interiors");
        Check(square.ErasePath(corner, 10, square: true) && square.AnnotationCount == 1 &&
            PixelHash((await square.RenderPreviewAsync()).PngBytes) == frameOnly,
            "Square corner removes the fine line while preserving the surrounding hollow frame");
        square.Undo();
        Check(square.AnnotationCount == 2 && PixelHash((await square.RenderPreviewAsync()).PngBytes) == both,
            "Undo restores the square corner hit exactly");
        Check(square.ErasePath([new(60, 80), new(190, 80)], 10, square: true) &&
            PixelHash((await square.RenderPreviewAsync()).PngBytes) == frameOnly,
            "Square drag hits the line between sparse samples without erasing a hollow frame");
        square.Undo();
        Check(square.AnnotationCount == 2 && PixelHash((await square.RenderPreviewAsync()).PngBytes) == both,
            "Single Undo restores the complete square drag");
    }

    private static async Task CheckPartialEraserAsync(string output)
    {
        byte[] source = CreateImage(240, 160);
        foreach (bool square in new[] { false, true })
        {
            string tip = square ? "Square" : "Round";
            using EditorSession editor = new();
            editor.OpenImageBytes(source);
            editor.AddShape(AnnotationShape.Rectangle, new(20, 20), new(130, 120), 0xFF008000, 2, 0xFF008000);
            editor.AddStroke([new(28, 70), new(125, 70)], 0xFF0000FF, 4, false);
            byte[] original = (await editor.RenderPreviewAsync()).PngBytes;
            Check(Pixel(original, 70, 70) == 0xFF0000FF && Pixel(original, 78, 78) == 0xFF008000,
                $"{tip} partial eraser fixture has a blue stroke over a green fill");
            ImagePoint[] path = [new(70, 70)];
            Check(editor.ErasePath(path, 10, square: square, partial: true) && editor.AnnotationCount == 2,
                $"{tip} partial erase retains both editable annotations");
            byte[] cut = (await editor.RenderPreviewAsync()).PngBytes;
            Check(Pixel(cut, 70, 70) == Pixel(source, 70, 70) &&
                  Pixel(cut, 78, 78) == (square ? Pixel(source, 78, 78) : 0xFF008000),
                $"{tip} tip reveals the source through both layers with the correct corner geometry");
            Check(Pixel(cut, 45, 70) == 0xFF0000FF && Pixel(cut, 45, 80) == 0xFF008000,
                $"{tip} partial erase leaves untouched stroke and fill intact");
            long revision = editor.Revision;
            Check(!editor.ErasePath(path, 10, square: square, partial: true) && editor.Revision == revision,
                $"{tip} repeated partial erase creates no history");
            editor.Undo();
            Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(original),
                $"{tip} single Undo restores both layers exactly");
            editor.Redo();
            Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(cut),
                $"{tip} Redo restores the exact partial erasure");

            string file = Path.Combine(output, $"partial-{tip}{EditorSession.EditableProjectExtension}");
            await editor.SaveEditableProjectAsync(editor.PrepareEditableProjectSaveTarget(file));
            using EditorSession reopened = new();
            await reopened.OpenEditableProjectAsync(file);
            Check(reopened.AnnotationCount == 2 && PixelHash((await reopened.RenderPreviewAsync()).PngBytes) == PixelHash(cut),
                $"{tip} editable project preserves both partially erased layers");
            Check(reopened.MoveAnnotation(0, new(80, 0)), $"{tip} partially erased shape remains movable");
            byte[] moved = (await reopened.RenderPreviewAsync()).PngBytes;
            Check(Pixel(moved, 150, 70) == Pixel(source, 150, 70) && Pixel(moved, 125, 80) == 0xFF008000 &&
                  Pixel(moved, 70, 70) == Pixel(source, 70, 70) && Pixel(moved, 45, 70) == 0xFF0000FF,
                $"{tip} shape cutout moves with its fill while the stroke cutout stays in place");
        }
    }

    private static async Task CheckPenEditingAsync(string output)
    {
        byte[] source = CreateImage(240, 160);
        ImagePoint[] path = [new(50, 70), new(170, 70)];
        const uint blue = 0xFF0000FF, green = 0xFF008000;
        using EditorSession editor = new();
        editor.OpenImageBytes(source);
        editor.AddStroke(path, blue, 20, false);
        Check(editor.GetAnnotation(0)?.Pen is { Argb: blue, Width: 20, Tip: PenTip.Round },
            "Default pen is round and exposes the original color and width");
        Check(editor.ErasePath([new(100, 70)], 8, square: false, partial: true),
            "A partial erasure cuts the middle of the pen stroke");
        Check(!editor.ErasePath([new(100, 70)], 3, square: false),
            "Whole eraser ignores a gap without visible pixels");
        Check(editor.ErasePath([new(100, 70)], 12, square: false) && editor.AnnotationCount == 0,
            "Whole eraser reaches ink outside a smaller gap");
        editor.Undo();
        byte[] cut = (await editor.RenderPreviewAsync()).PngBytes;
        var selected = editor.GetAnnotation(0)!;
        long revision = editor.Revision;
        Check(!editor.UpdatePenStyle(selected, blue, 20) && editor.Revision == revision,
            "Applying the current pen style creates no history");
        Expect<ArgumentOutOfRangeException>(() => editor.UpdatePenStyle(selected, 0, 20), "Transparent pen color is rejected");
        Expect<ArgumentOutOfRangeException>(() => editor.UpdatePenStyle(selected, blue, float.NaN), "Nonfinite pen width is rejected");
        Expect<ArgumentOutOfRangeException>(() => editor.UpdatePenStyle(selected, blue, 20, (PenTip)99), "Unknown pen tip is rejected");
        Check(editor.Revision == revision && editor.UpdatePenStyle(selected, green, 32),
            "A valid style change still commits after invalid edits");
        Expect<InvalidOperationException>(() => editor.UpdatePenStyle(selected, blue, 20), "Stale pen selection is rejected");
        byte[] wider = (await editor.RenderPreviewAsync()).PngBytes;
        Check(Pixel(cut, 75, 70) == blue && Pixel(cut, 75, 83) == Pixel(source, 75, 83) &&
              Pixel(wider, 75, 70) == green && Pixel(wider, 75, 83) == green &&
              Pixel(wider, 100, 70) == Pixel(source, 100, 70),
            "Recoloring and widening the stroke preserves its erased center");
        editor.Undo();
        Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(cut),
            "Undo pen restyle restores the exact partially erased stroke");
        editor.Redo();
        Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(wider),
            "Redo pen restyle restores the wider stroke with its cutout");

        foreach (PenTip tip in new[] { PenTip.Square, PenTip.Chisel, PenTip.Round })
        {
            Check(editor.UpdatePenStyle(editor.GetAnnotation(0)!, green, 32, tip), $"Existing stroke changes to {tip}");
            byte[] styled = (await editor.RenderPreviewAsync()).PngBytes;
            // The -45 degree chisel reaches the lower-left diagonal only. A square
            // also fills the far corner outside the circle of radius 16.
            Check(Pixel(styled, 41, 79) == green &&
                  Pixel(styled, 41, 61) == (tip == PenTip.Chisel ? Pixel(source, 41, 61) : green) &&
                  Pixel(styled, 36, 56) == (tip == PenTip.Square ? green : Pixel(source, 36, 56)) &&
                  Pixel(styled, 100, 70) == Pixel(source, 100, 70),
                $"{tip} has the correct endpoint geometry and retains the erased center");
            using EditorSession fresh = new();
            fresh.OpenImageBytes(source);
            fresh.AddStroke(path, green, 32, false, tip: tip);
            Check(fresh.ErasePath([new(100, 70)], 8, square: false, partial: true) &&
                  PixelHash((await fresh.RenderPreviewAsync()).PngBytes) == PixelHash(styled),
                $"{tip} drawing directly and changing the tip produce identical cut strokes");
            string file = Path.Combine(output, $"pen-{tip}{EditorSession.EditableProjectExtension}");
            await editor.SaveEditableProjectAsync(editor.PrepareEditableProjectSaveTarget(file));
            using EditorSession reopened = new();
            await reopened.OpenEditableProjectAsync(file);
            var saved = reopened.GetAnnotation(0)!;
            Check(saved.Pen is { Argb: green, Width: 32 } && saved.Pen.Tip == tip &&
                  PixelHash((await reopened.RenderPreviewAsync()).PngBytes) == PixelHash(styled),
                $"{tip} tip, style, cutout and pixels survive an editable project round trip");
            Check(reopened.UpdatePenStyle(saved, blue, 20) && reopened.GetAnnotation(0)?.Pen?.Tip == tip,
                $"Recoloring the reopened stroke preserves its {tip} tip");
        }
        editor.AddStroke(path, blue, 20, true);
        var highlight = editor.GetAnnotation(1)!;
        Check(highlight.Pen is null, "A highlighter has no editable pen properties");
        Expect<ArgumentException>(() => editor.UpdatePenStyle(highlight, green, 20), "Pen style cannot change a highlight");
        Expect<ArgumentException>(() => editor.AddStroke(path, blue, 20, true, tip: PenTip.Chisel),
            "Highlighter rejects a nonround pen tip");
    }

    private static async Task CheckHighlightBlockAsync(string output)
    {
        // Two opaque black rows separated by white space. A 40% yellow overlay
        // produces (102,102,0) on black and (255,255,153) on white.
        using Bitmap bitmap = new(180, 120, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Black, 10, 25, 160, 10);
            graphics.FillRectangle(Brushes.Black, 10, 75, 160, 10);
        }
        using MemoryStream encoded = new();
        bitmap.Save(encoded, ImageFormat.Png);
        byte[] source = encoded.ToArray();
        const uint yellow = 0x66FFFF00;
        ImagePoint start = new(30, 15), end = new(150, 95);
        using EditorSession editor = new();
        editor.OpenImageBytes(source);
        long revision = editor.Revision;
        Check(!editor.AddHighlightBlock(start, new(30, 95), yellow) &&
              !editor.AddHighlightBlock(start, new(150, 15), yellow) &&
              !editor.AddHighlightBlock(start, end, 0x00FFFF00),
            "Zero-width, zero-height and transparent highlight blocks are ignored");
        Expect<ArgumentOutOfRangeException>(() => editor.AddHighlightBlock(new(-5, 15), end, yellow),
            "An out-of-bounds highlight block is rejected");
        Check(editor.Revision == revision && editor.AnnotationCount == 0, "Invalid blocks leave no history or annotations");
        Check(editor.AddHighlightBlock(end, start, yellow) && editor.AnnotationCount == 1,
            "A reverse drag creates a single highlight block without text recognition");
        byte[] block = (await editor.RenderPreviewAsync()).PngBytes;
        Check(Pixel(block, 50, 30) == 0xFF666600 && Pixel(block, 135, 80) == 0xFF666600 &&
              Pixel(block, 90, 50) == 0xFFFFFF99, "The translucent highlight spans both rows and the white gap");
        Check(Pixel(block, 15, 30) == 0xFF000000 && Pixel(block, 160, 80) == 0xFF000000 &&
              Pixel(block, 90, 10) == 0xFFFFFFFF && Pixel(block, 90, 100) == 0xFFFFFFFF,
            "All four sides of the block preserve outside pixels");
        editor.Undo();
        Check(editor.AnnotationCount == 0 && PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(source),
            "A single Undo clears the entire block and restores the original pixels");
        Check(editor.AddHighlightBlock(start, end, yellow) &&
              PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(block),
            "Forward and reverse drags produce the same block");
        string file = Path.Combine(output, $"highlight-block{EditorSession.EditableProjectExtension}");
        await editor.SaveEditableProjectAsync(editor.PrepareEditableProjectSaveTarget(file));
        using EditorSession reopened = new();
        await reopened.OpenEditableProjectAsync(file);
        Check(reopened.AnnotationCount == 1 && reopened.HitTest(new(90, 50), 1) == 0 &&
              PixelHash((await reopened.RenderPreviewAsync()).PngBytes) == PixelHash(block),
            "The reopened block retains its alpha, editable gap and exact pixels");
    }

    private static async Task CheckHighlightEditingAsync(string output)
    {
        using Bitmap paper = new(220, 170, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(paper)) graphics.Clear(Color.White);
        using MemoryStream source = new();
        paper.Save(source, ImageFormat.Png);
        using EditorSession editor = new();
        editor.OpenImageBytes(source.ToArray());
        const uint yellow = 0x66FFFF00, blue = 0x990000FF, red = 0x66FF0000;
        editor.AddHighlightBlock(new(20, 20), new(80, 50), yellow);
        AnnotationSnapshot block = editor.GetAnnotation(0)!;
        Check(block.Highlight is { IsBlock: true, Argb: yellow, Width: null } && block.Pen is null &&
              editor.HitTestAnnotationOutline(new(40, 35), 1)?.Index == 0,
            "A rectangular highlight exposes its editable fill and can be selected by its interior");
        long revision = editor.Revision;
        Check(!editor.UpdateHighlightStyle(block, yellow) && !editor.ResizeHighlightBlock(block, block.Bounds),
            "Applying the current block color or bounds is a no-op");
        Expect<ArgumentOutOfRangeException>(() => editor.UpdateHighlightStyle(block, 0x00FFFFFF),
            "Transparent highlight edits are rejected");
        Expect<ArgumentOutOfRangeException>(() => editor.ResizeHighlightBlock(block, new(10, 15, double.NaN, 20)),
            "Nonfinite block dimensions are rejected");
        Expect<ArgumentOutOfRangeException>(() => editor.ResizeHighlightBlock(block, new(10, 15, 20, 0)),
            "An empty block cannot replace an existing one");
        Check(editor.Revision == revision && editor.AnnotationCount == 1, "Rejected block edits do not alter history");
        string before = PixelHash((await editor.RenderPreviewAsync()).PngBytes);
        ImageRectangle larger = new(40, 30, 90, 45);
        Check(editor.UpdateHighlightStyle(block, blue, bounds: larger), "Color, opacity and bounds change in one transaction");
        Expect<InvalidOperationException>(() => editor.ResizeHighlightBlock(block, larger), "A stale block cannot resize a newer revision");
        byte[] updated = (await editor.RenderPreviewAsync()).PngBytes;
        Check(editor.GetAnnotation(0)!.Bounds == larger && Pixel(updated, 25, 25) == 0xFFFFFFFF &&
              Pixel(updated, 50, 42) == 0xFF6666FF && Pixel(updated, 120, 70) == 0xFF6666FF &&
              Pixel(updated, 131, 74) == 0xFFFFFFFF,
            "A 60 percent blue block covers only the new bounds and reveals the original paper");
        editor.Undo();
        Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == before,
            "A single undo reverses the combined highlight edit");
        editor.Redo();
        Check(PixelHash((await editor.RenderPreviewAsync()).PngBytes) == PixelHash(updated),
            "Redo restores every edited highlight pixel");
        Check(editor.ResizeHighlightBlock(editor.GetAnnotation(0)!, new(35, 35, 70, 20)) &&
              editor.GetAnnotation(0)!.Highlight?.Argb == blue && editor.HitTest(new(115, 46), 1) == -1,
            "Resizing alone retains opacity and removes the old hit area");

        editor.AddStroke([new(30, 95), new(160, 95)], yellow, 6, highlighter: true, highlighterAlpha: 102);
        AnnotationSnapshot freehand = editor.GetAnnotation(1)!;
        Check(freehand.Highlight is { IsBlock: false, Argb: yellow, Width: 6 } && freehand.Pen is null,
            "Freehand highlights retain an editable width separate from pen strokes");
        Expect<ArgumentOutOfRangeException>(() => editor.UpdateHighlightStyle(freehand, red, float.NaN),
            "A nonfinite freehand width is rejected");
        Expect<ArgumentException>(() => editor.ResizeHighlightBlock(freehand, larger),
            "A freehand highlight cannot be resized as a block");
        Check(editor.UpdateHighlightStyle(freehand, red, 18) && editor.GetAnnotation(1)!.Highlight?.Width == 18,
            "An existing highlighter stroke accepts a new color and width");
        byte[] wide = (await editor.RenderPreviewAsync()).PngBytes;
        Check(Pixel(wide, 100, 102) == 0xFFFF9999 && Pixel(wide, 100, 106) == 0xFFFFFFFF,
            "Widening applies the new translucent red color only inside the new stroke");

        // Two distant recognized words produce a single multi-band mark with a clear gap.
        var left = new global::SnipStudio.TextWordRegion { Text = "Left", Bounds = new(40, 130, 50, 10) };
        var right = new global::SnipStudio.TextWordRegion { Text = "Right", Bounds = new(142, 130, 42, 10) };
        var line = new global::SnipStudio.TextLineRegion { Text = "Left Right", Bounds = RectangleF.Union(left.Bounds, right.Bounds) };
        line.Words.Add(left);
        line.Words.Add(right);
        var recognition = new global::SnipStudio.TextRecognitionResult { Available = true, Text = line.Text };
        recognition.Lines.Add(line);
        var baseline = editor.GetCaptureBaseline();
        var snapshot = new OcrSnapshot(editor, baseline.ImageIdentity, baseline.Revision, recognition);
        Check(editor.ApplySnappedHighlight(snapshot, new(25, 135), new(199, 135), 8, yellow, 102) is not null &&
              editor.GetAnnotation(2)?.Highlight is { IsBlock: false, Width: null },
            "Separate snapped bands expose color without a fictitious stroke width");
        Check(editor.UpdateHighlightStyle(editor.GetAnnotation(2)!, blue), "A multi-band mark accepts a single color change");
        byte[] rendered = (await editor.RenderPreviewAsync()).PngBytes;
        Check(Pixel(rendered, 48, 135) == 0xFF6666FF && Pixel(rendered, 155, 135) == 0xFF6666FF &&
              Pixel(rendered, 110, 135) == 0xFFFFFFFF, "Snapped style edits retain the gap between columns");

        string path = Path.Combine(output, "edited-highlights" + EditorSession.EditableProjectExtension);
        await editor.SaveEditableProjectAsync(editor.PrepareEditableProjectSaveTarget(path));
        using EditorSession reopened = new();
        await reopened.OpenEditableProjectAsync(path);
        Check(reopened.AnnotationCount == 3 && reopened.GetAnnotation(0)?.Highlight is { IsBlock: true, Argb: blue } &&
              reopened.GetAnnotation(1)?.Highlight is { Width: 18, Argb: red } &&
              reopened.GetAnnotation(2)?.Highlight is { IsBlock: false, Argb: blue, Width: null } &&
              PixelHash((await reopened.RenderPreviewAsync()).PngBytes) == PixelHash(rendered),
            "Reopened project preserves the three highlight styles and exact rendered pixels");
    }

    private static async Task CheckLayerCommandsAsync(string output)
    {
        const uint red = 0xFFFF0000, green = 0xFF008000, blue = 0xFF0000FF;
        using EditorSession editor = new();
        editor.OpenImageBytes(CreateImage(220, 150));
        foreach (uint color in new[] { red, green, blue })
            editor.AddShape(AnnotationShape.Rectangle, new(20, 15), new(95, 75), color, 2, color);

        uint[] Order() => Enumerable.Range(0, editor.AnnotationCount)
            .Select(i => editor.GetAnnotation(i)!.Shape!.FillArgb!.Value).ToArray();
        AnnotationSnapshot top = editor.GetAnnotation(2)!;
        long revision = editor.Revision;
        Check(!editor.CanReorderAnnotation(top, LayerOrder.Forward) &&
              !editor.CanReorderAnnotation(top, LayerOrder.Front) &&
              editor.CanReorderAnnotation(top, LayerOrder.Backward) &&
              editor.ReorderAnnotation(top, LayerOrder.Forward) == 2 && editor.Revision == revision,
            "The topmost object cannot move forward or create empty history");
        Expect<ArgumentOutOfRangeException>(() => editor.ReorderAnnotation(top, (LayerOrder)99),
            "Unknown stacking commands are rejected");
        Check(editor.ReorderAnnotation(top, LayerOrder.Backward) == 1 && Order().SequenceEqual([red, blue, green]) &&
              Pixel((await editor.RenderPreviewAsync()).PngBytes, 55, 40) == green,
            "Send backward crosses exactly one object and reveals the new foreground");
        Expect<InvalidOperationException>(() => editor.DuplicateAnnotation(top), "Duplicate rejects a stale layer index");
        Expect<InvalidOperationException>(() => editor.ReorderAnnotation(top, LayerOrder.Back),
            "Reordering rejects a stale layer index");
        editor.Undo();
        Check(Order().SequenceEqual([red, green, blue]) && Pixel((await editor.RenderPreviewAsync()).PngBytes, 55, 40) == blue,
            "Undo restores both layer ordering and the visible top color");
        editor.Redo();
        Check(Order().SequenceEqual([red, blue, green]), "Redo restores the previous reorder");
        Check(editor.ReorderAnnotation(editor.GetAnnotation(0)!, LayerOrder.Forward) == 1 &&
              Order().SequenceEqual([blue, red, green]), "Bring forward crosses exactly one object");
        Check(editor.ReorderAnnotation(editor.GetAnnotation(2)!, LayerOrder.Back) == 0 &&
              Order().SequenceEqual([green, blue, red]) && !editor.CanReorderAnnotation(editor.GetAnnotation(0)!, LayerOrder.Backward),
            "Send to back keeps other objects in their relative order");
        Check(editor.ReorderAnnotation(editor.GetAnnotation(0)!, LayerOrder.Front) == 2 &&
              Order().SequenceEqual([blue, red, green]), "Bring to front keeps other objects in their relative order");

        Check(editor.DuplicateAnnotation(editor.GetAnnotation(0)!) == 3 && Order().SequenceEqual([blue, red, green, blue]) &&
              editor.GetAnnotation(3)?.Shape?.GeometryBounds == new ImageRectangle(32, 27, 75, 60) &&
              editor.HitTest(new(55, 40), 1) == 3, "Duplicate creates a distinct offset topmost object with the same style");
        editor.Undo();
        Check(editor.AnnotationCount == 3 && editor.HitTest(new(55, 40), 1) == 2,
            "Undo duplicate removes only the copied object");
        editor.Redo();
        Check(editor.MoveAnnotation(editor.GetAnnotation(3)!, new(90, 0)) &&
              editor.GetAnnotation(0)?.Shape?.GeometryBounds == new ImageRectangle(20, 15, 75, 60),
            "Moving the copy does not alter the original geometry");
        string file = Path.Combine(output, "layers" + EditorSession.EditableProjectExtension);
        await editor.SaveEditableProjectAsync(editor.PrepareEditableProjectSaveTarget(file));
        using EditorSession reopened = new();
        await reopened.OpenEditableProjectAsync(file);
        byte[] result = (await reopened.RenderPreviewAsync()).PngBytes;
        Check(reopened.AnnotationCount == 4 &&
              Enumerable.Range(0, 4).Select(i => reopened.GetAnnotation(i)!.Shape!.FillArgb!.Value)
                  .SequenceEqual([blue, red, green, blue]) &&
              Pixel(result, 55, 40) == green && Pixel(result, 140, 45) == blue &&
              PixelHash(result) == PixelHash((await editor.RenderPreviewAsync()).PngBytes),
            "Editable project restores exact stacking, independent copy position and resulting pixels");
    }

    private static void CheckOcrDtoOwnership()
    {
        const string identifier = "00001234_Aa0O1lI.pdf";
        var word = new OcrWordSnapshot(identifier, new OcrBounds(10, 20, 160, 14));
        var words = new List<OcrWordSnapshot> { word, new(identifier, new(180, 20, 160, 14)) };
        var line = new OcrLineSnapshot(7, identifier + " " + identifier, new(10, 20, 330, 14), words);
        words.Clear();
        Check(line.Index == 7 && line.Text == identifier + " " + identifier, "OCR line DTO retains its source index, leading zeros, case and duplicate text");
        Check(line.Words.Count == 2 && line.Words[0].Text == identifier && line.Words[1].Text == identifier, "OCR line owns a copy and retains duplicate words in source order");
        Check(line.Words[0].Bounds.X == 10 && line.Words[1].Bounds.X == 180 && line.Bounds.Width == 330, "OCR DTO preserves word and line geometry without merging");
        if (line.Words is IList<OcrWordSnapshot> mutableView)
        {
            Expect<NotSupportedException>(() => mutableView.Clear(), "OCR read-only word collection rejects caller mutation");
            Check(line.Words.Count == 2, "Rejected OCR collection mutation preserves recognized words");
        }

        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(360, 120));
        var baseline = session.GetCaptureBaseline();
        const string firstRow = identifier + "  0042";
        const string raw = firstRow + " " + identifier + " " + identifier;
        var result = new global::SnipStudio.TextRecognitionResult { Available = true, Text = raw, RawText = raw };
        result.Lines.Add(new() { Text = firstRow });
        result.Lines.Add(new() { Text = identifier });
        result.Lines.Add(new() { Text = identifier });
        var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        Check(snapshot.Text == firstRow + "\r\n" + identifier + "\r\n" + identifier,
            "Copy-all text preserves Windows line breaks, exact spacing, leading zeros and repeated rows even when the provider aggregate is flat");
        Check(snapshot.RawText == raw, "Formatting copy-all text retains the original provider output for diagnostics");

        result.Lines.Clear();
        result.Text = "first\nsecond\rthird";
        var textOnly = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, result);
        Check(textOnly.Text == "first\r\nsecond\r\nthird", "Copy-all preserves line breaks in text-only recognition without word geometry");
    }

    private static void CheckOcrVerticalReadingOrder()
    {
        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(760, 300));
        var baseline = session.GetCaptureBaseline();
        var heading = Row("First in the image", 220, 16);
        var timestamp = Row("4:16 PM", 645, 44, 54);
        var body = Row("Details  0008", 10, 80);
        var duplicate = Row("Details  0008", 24, 111);
        var fragment = Row("Separate run on the same row", 655, 109, 95);
        var next = Row("Next row", 28, 147);
        var detail = Row("Another row", 10, 183);
        var indented = Row("Label after two icons", 51, 217);
        var beforeLast = Row("A second body row", 10, 250);
        var last = Row("End", 10, 280);
        var source = new global::SnipStudio.TextRecognitionResult { Available = true, RawText = "Unchanged provider result" };
        source.Lines.AddRange([timestamp, heading, body, duplicate, fragment, next, detail, indented, beforeLast, last]);

        OcrSnapshot snapshot = Snapshot(source);
        string expected = string.Join("\r\n", new[] { heading, timestamp, body, duplicate, fragment, next, detail, indented, beforeLast, last }.Select(line => line.Text));
        Check(snapshot.Text == expected && snapshot.RawText == source.RawText && ReferenceEquals(source.Lines[0], timestamp),
            "A timestamp no longer jumps above the heading in a single vertical flow, while row fragments and OCR output remain intact");
        var selection = session.SelectRecognizedText(snapshot, new(230, 20), new(20, 285));
        Check(selection.Text == expected && selection.LineIndices.SequenceEqual(Enumerable.Range(0, 10)) &&
            snapshot.Lines[1].Bounds.X == 645, "Copy and on-image selection use the same line order and preserve duplicate text and positions");

        foreach (int offset in new[] { 0, 7 })
        {
            var left = new[] { Row("A", 10, 32), Row("B", 10, 68), Row("C", 10, 104), Row("D", 10, 140) };
            var right = new[] { Row("E", 240, 68 + offset), Row("F", 240, 104 + offset) };
            source.Lines.Clear();
            source.Lines.AddRange(left.Concat(right));
            Check(Snapshot(source).Text == "A\r\nB\r\nC\r\nD\r\nE\r\nF",
                offset == 0 ? "Aligned table columns keep provider order" : "Staggered columns keep provider order");
        }

        // Mixed label/value rows and a detached footer should read across,
        // even when the engine returned all of the right-hand text last.
        var controls = new[] {
            Row("Options", 24, 12), Row("A", 24, 46), Row("B", 24, 74),
            Row("More details", 24, 106), Row("OK", 410, 178, 42),
            Row("0007", 228, 45, 47), Row("0008", 228, 75, 47), Row("Close", 545, 178, 51)
        };
        source.Lines.Clear();
        source.Lines.AddRange(controls);
        Check(Snapshot(source).Text == "Options\r\nA\r\n0007\r\nB\r\n0008\r\nMore details\r\nOK\r\nClose",
            "Keep paired labels, values and actions in row order without rewriting numbers");
        source.Lines.Insert(4, Row("Next run at 14:00", 24, 178, 200));
        Check(Snapshot(source).Text == "Options\r\nA\r\n0007\r\nB\r\n0008\r\nMore details\r\nNext run at 14:00\r\nOK\r\nClose",
            "A wide status beside two compact actions stays on its footer row");
        source.Lines[5] = Row("A second paragraph", 280, 178, 200);
        Check(Snapshot(source).Lines[2].Text == "B",
            "Two wide text columns do not qualify as an action footer");
        controls[4] = Row("C", 24, 178);
        controls[7] = Row("0009", 228, 178, 47);
        source.Lines.Clear();
        source.Lines.AddRange(controls);
        Check(Snapshot(source).Text == "Options\r\nA\r\nB\r\nMore details\r\nC\r\n0007\r\n0008\r\n0009",
            "Regular parallel columns with unequal lengths stay in provider order");

        var form = new[] {
            Row("Inventory", 16, 8), Row("Area 7", 585, 9, 54),
            Row("Review the inventory before saving", 16, 42, 351),
            Row("Bin", 16, 84, 39), Row("Part", 282, 84, 30), Row("Lot", 524, 84, 29),
            Row("01", 16, 111, 21), Row("070", 282, 113, 37), Row("0001", 524, 111, 45),
            Row("Save", 430, 206, 46), Row("Back", 640, 207, 45)
        };
        source.Lines.Clear();
        source.Lines.AddRange(form.OrderBy(line => line.Bounds.X));
        var fieldOrder = Snapshot(source);
        string expectedFields = string.Join("\r\n", form.Select(line => line.Text));
        Check(fieldOrder.Text == expectedFields && session.PrepareRecognizedTextForCopy(fieldOrder) == expectedFields,
            "Mixed headings, columns and detached buttons stay separate in reading order and copied text");
        source.Lines.Clear();
        source.Lines.AddRange(form);
        Check(session.PrepareRecognizedTextForCopy(Snapshot(source)) == expectedFields,
            "Already ordered controls do not get reinterpreted as a spreadsheet on copy");
        source.Lines.Clear();
        source.Lines.AddRange(form.OrderBy(line => line.Bounds.X));
        source.IsCodeLayout = true;
        Check(!Snapshot(source).HasFormControls, "Form grouping cannot override code layout");
        source.IsCodeLayout = false;
        source.Lines.Clear();
        var file = Row("Manual_v2.1.docx", 60, 92);
        var reply = Row("Reply below", 30, 138);
        var bytes = Row("1,032 KB", 400, 93, 56);
        source.Lines.AddRange([heading, file, reply, bytes]);
        var attachment = Snapshot(source);
        Check(attachment.Text == "First in the image\r\nManual_v2.1.docx\r\n1,032 KB\r\nReply below" &&
            session.PrepareRecognizedTextForCopy(attachment) == attachment.Text &&
            source.Lines[2] == reply, "One detached attachment size precedes the reply without mutating source order");
        source.Lines[1] = Row("An unrelated note", 60, 92);
        Check(Snapshot(source).Lines[2].Text == reply.Text, "A body line alone is insufficient to relocate an isolated size");
        source.Lines[1] = file;
        source.Lines[3] = Row("1,032 KB", 400, 119, 56);
        Check(Snapshot(source).Lines[2].Text == reply.Text, "Keep unaligned sizes in provider order");
        source.Lines.Clear();
        source.Lines.AddRange([next, body, last]);
        source.TextAngle = 15;
        Check(Snapshot(source).Text == "Next row\r\nDetails  0008\r\nEnd",
            "Angled text keeps provider order");
        source.TextAngle = null;
        source.Lines.Add(Row("Missing bounds", float.NaN, 22));
        Check(Snapshot(source).Lines[0].Text == next.Text, "Invalid geometry keeps provider order");

        OcrSnapshot Snapshot(global::SnipStudio.TextRecognitionResult result) =>
            new(session, baseline.ImageIdentity, baseline.Revision, result);

        static global::SnipStudio.TextLineRegion Row(string text, float x, float y, float width = 130)
        {
            RectangleF bounds = new(x, y, width, 12);
            var row = new global::SnipStudio.TextLineRegion { Text = text, Bounds = bounds };
            row.Words.Add(new global::SnipStudio.TextWordRegion { Text = text, Bounds = bounds });
            return row;
        }
    }

    private static void CheckNativeOcrSelectionIndex()
    {
        const string identifier = "00007_Aa.pdf";
        var blank = new global::SnipStudio.TextLineRegion { Text = "", Bounds = new RectangleF(0, 0, 1, 1) };
        var invalid = new global::SnipStudio.TextLineRegion { Text = "not selectable", Bounds = new RectangleF(0, 10, 100, 10) };
        invalid.Words.Add(new global::SnipStudio.TextWordRegion { Text = "not selectable", Bounds = new RectangleF(float.NaN, 10, 100, 10) });
        var duplicated = new global::SnipStudio.TextLineRegion { Text = identifier + "\t" + identifier, Bounds = new RectangleF(10, 30, 240, 14) };
        duplicated.Words.Add(new global::SnipStudio.TextWordRegion { Text = identifier, Bounds = new RectangleF(10, 30, 100, 14) });
        duplicated.Words.Add(new global::SnipStudio.TextWordRegion { Text = identifier, Bounds = new RectangleF(150, 30, 100, 14) });
        var next = new global::SnipStudio.TextLineRegion { Text = identifier, Bounds = new RectangleF(10, 60, 100, 14) };
        next.Words.Add(new global::SnipStudio.TextWordRegion { Text = identifier, Bounds = new RectangleF(10, 60, 100, 14) });
        var selection = new global::SnipStudio.TextOverlaySelection(new List<global::SnipStudio.TextLineRegion> { blank, invalid, duplicated, next });
        Check(selection.Count == 3, "OCR selection excludes blank and invalid-geometry words without creating selectable placeholders");
        selection.Select(selection.HitTest(new PointF(30, 35), 0), selection.HitTest(new PointF(30, 35), 0));
        Check(selection.SelectedLineIndex == 2 && selection.SelectedText == identifier, "First selectable word retains original line index after skipped rows");
        selection.Select(1, 1);
        Check(selection.SelectedLineIndex == 2 && selection.TryGetSelectedCharacterRange(duplicated.Text, out int start, out int length) && start == identifier.Length + 1 && length == identifier.Length,
            "Selecting the second duplicate word uses its actual character offset");
        selection.Select(0, 1);
        Check(selection.SelectedText == duplicated.Text, "Selection preserves the exact native tab between duplicate words");
        selection.Select(2, 2);
        Check(selection.SelectedLineIndex == 3 && selection.SelectedText == identifier, "Following row retains its original index rather than a filtered-list index");
        selection.Select(2, 0);
        Check(selection.SelectedLineIndex == -1 && selection.SelectedText == duplicated.Text + Environment.NewLine + identifier, "Reverse multi-row selection preserves reading order and duplicate rows");
    }

    private static async Task CheckClippedAndLinePropertiesAsync()
    {
        byte[] source = CreateImage(360, 240);
        foreach (bool vertical in new[] { false, true })
        {
            using EditorSession session = new();
            session.OpenImageBytes(source);
            session.AddShape(AnnotationShape.Line, new(30, 40), vertical ? new(30, 180) : new(220, 40), 0xFF000000, 3);
            var line = session.GetAnnotation(0)!;
            long revision = session.Revision;
            Check(!session.UpdateAnnotationProperties(line, line.Shape!.GeometryBounds) && session.Revision == revision,
                "Unchanged " + (vertical ? "vertical" : "horizontal") + " line frame is a no-op");
            Check(session.UpdateAnnotationProperties(line, line.Shape.GeometryBounds, new ShapeStyleEdit(null, 0xFF8B008B, 4)),
                "A " + (vertical ? "vertical" : "horizontal") + " line accepts a style-only edit with its zero-span frame");
            var changed = session.GetAnnotation(0)!;
            Check(changed.Shape!.GeometryBounds == line.Shape.GeometryBounds && changed.Shape.Endpoints.SequenceEqual(line.Shape.Endpoints) && changed.Shape.OutlineArgb == 0xFF8B008B,
                "Style-only line editing preserves exact endpoints and direction");
        }

        using EditorSession cropped = new();
        cropped.OpenImageBytes(source);
        cropped.AddShape(AnnotationShape.Rectangle, new(10, 10), new(100, 100), 0xFF000000, 2, 0xFFFF0000);
        cropped.Crop(new(40, 40), new(200, 180));
        var clipped = cropped.GetAnnotation(0)!;
        Check(clipped.Shape!.GeometryBounds == new ImageRectangle(-30, -30, 90, 90), "Crop retains partially visible object geometry beyond the new image edge");
        byte[] before = (await cropped.RenderPreviewAsync()).PngBytes;
        Check(cropped.UpdateAnnotationProperties(clipped, clipped.Shape.GeometryBounds, new ShapeStyleEdit(0xFF008000, 0xFF000000, 2)),
            "Partially cropped object accepts a style-only edit without moving its hidden portion");
        var styled = cropped.GetAnnotation(0)!;
        Check(styled.Shape!.GeometryBounds == clipped.Shape.GeometryBounds && Pixel((await cropped.RenderPreviewAsync()).PngBytes, 10, 10) == 0xFF008000,
            "Cropped object preserves geometry while its visible fill changes");
        cropped.Undo();
        Check(PixelHash((await cropped.RenderPreviewAsync()).PngBytes) == PixelHash(before), "Undo style-only editing retains the crop and exact prior clipped render");
    }

    private static async Task CheckSelectionOwnershipAndContinuousEraseAsync()
    {
        byte[] source = CreateImage(360, 240);
        using EditorSession first = new();
        using EditorSession second = new();
        first.OpenImageBytes(source);
        second.OpenImageBytes(source);
        first.AddShape(AnnotationShape.Rectangle, new(30, 30), new(80, 80), 0xFF000000, 2, 0xFF0000FF);
        second.AddShape(AnnotationShape.Rectangle, new(30, 30), new(80, 80), 0xFF000000, 2, 0xFF008000);
        var foreign = second.GetAnnotation(0)!;
        Check(first.Revision == second.Revision, "Ownership fixture uses independently equal revision values");
        Check(!first.IsAnnotationCurrent(foreign), "An equal revision in another editor does not identify this editor's selected object");
        Expect<InvalidOperationException>(() => first.RemoveAnnotation(foreign), "Cross-session selected-object deletion is rejected");
        Check(first.AnnotationCount == 1 && first.GetAnnotation(0)!.Shape!.FillArgb == 0xFF0000FF, "Rejected foreign selection preserves the local annotation");
        var selected = first.GetAnnotation(0)!;
        Check(first.IsAnnotationCurrent(selected), "A fresh local selection is current");
        Check(first.ResizeAnnotation(0, new(100, 80, 70, 50)), "Selected closed shape can be resized");
        var resized = first.GetAnnotation(0)!;
        Check(resized.Shape!.GeometryBounds == new ImageRectangle(100, 80, 70, 50), "Resize keeps exact requested closed-shape geometry");
        Check(!first.IsAnnotationCurrent(selected), "Prior selection becomes stale after an edit");
        long revision = first.Revision;
        Expect<InvalidOperationException>(() => first.MoveAnnotation(selected, new(1, 1)), "Stale selected-object move is rejected");
        Check(first.Revision == revision && first.GetAnnotation(0)!.Bounds == resized.Bounds, "Rejected stale move preserves current object geometry and revision");
        byte[] beforeProperties = (await first.RenderPreviewAsync()).PngBytes;
        Check(first.UpdateAnnotationProperties(resized, new(190, 100, 80, 60), new ShapeStyleEdit(0xFFFF8000, 0xFF8B008B, 5, 65, 90)),
            "Geometry and shape styling can be applied together");
        var properties = first.GetAnnotation(0)!;
        Check(properties.Shape!.GeometryBounds == new ImageRectangle(190, 100, 80, 60) && properties.Shape.FillArgb == 0xFFFF8000 &&
            properties.Shape.OutlineArgb == 0xFF8B008B && properties.Shape.OutlineWidth == 5 && properties.Shape.FillOpacity == 65 && properties.Shape.OutlineOpacity == 90,
            "Combined properties retain exact reviewed geometry, colors, widths and opacity values");
        byte[] afterProperties = (await first.RenderPreviewAsync()).PngBytes;
        first.Undo();
        Check(first.GetAnnotation(0)!.Shape!.GeometryBounds == resized.Shape!.GeometryBounds && first.GetAnnotation(0)!.Shape!.FillArgb == 0xFF0000FF &&
            PixelHash((await first.RenderPreviewAsync()).PngBytes) == PixelHash(beforeProperties), "One Undo restores both geometry and style from the properties action");
        first.Redo();
        Check(PixelHash((await first.RenderPreviewAsync()).PngBytes) == PixelHash(afterProperties), "Redo restores the complete combined properties render");

        using EditorSession emojiSession = new();
        emojiSession.OpenImageBytes(source);
        emojiSession.AddEmoji("smile", new(30, 30), new(100, 100), 10);
        var emojiBefore = emojiSession.GetAnnotation(0)!;
        byte[] emojiPixels = (await emojiSession.RenderPreviewAsync()).PngBytes;
        Check(emojiSession.UpdateAnnotationProperties(emojiBefore, new(160, 80, 90, 100), rotationDegrees: 50), "Emoji geometry and rotation can be applied together");
        var emojiAfter = emojiSession.GetAnnotation(0)!;
        Check(emojiAfter.Emoji!.Frame == new ImageRectangle(160, 80, 90, 100) && emojiAfter.Emoji.RotationDegrees == 50 && emojiAfter.Emoji.Key == "smile",
            "Combined emoji properties retain identity, exact geometry and rotation");
        emojiSession.Undo();
        Check(emojiSession.GetAnnotation(0)!.Emoji!.Frame == emojiBefore.Emoji!.Frame && emojiSession.GetAnnotation(0)!.Emoji!.RotationDegrees == 10 &&
            PixelHash((await emojiSession.RenderPreviewAsync()).PngBytes) == PixelHash(emojiPixels), "One Undo restores both emoji geometry and rotation");

        using EditorSession erasing = new();
        erasing.OpenImageBytes(source);
        erasing.AddShape(AnnotationShape.Rectangle, new(30, 90), new(60, 120), 0xFF000000, 2, 0xFFFF0000);
        erasing.AddShape(AnnotationShape.Rectangle, new(150, 90), new(180, 120), 0xFF000000, 2, 0xFF008000);
        erasing.AddShape(AnnotationShape.Rectangle, new(270, 90), new(300, 120), 0xFF000000, 2, 0xFF0000FF);
        byte[] three = (await erasing.RenderPreviewAsync()).PngBytes;
        Check(erasing.ErasePath(new[] { new ImagePoint(10, 105), new ImagePoint(330, 105) }, 3), "Continuous eraser intersects objects between sparse pointer samples");
        Check(erasing.AnnotationCount == 0 && PixelHash((await erasing.RenderPreviewAsync()).PngBytes) == PixelHash(source), "Continuous eraser removes all touched objects and preserves source pixels");
        erasing.Undo();
        Check(erasing.AnnotationCount == 3 && PixelHash((await erasing.RenderPreviewAsync()).PngBytes) == PixelHash(three), "One Undo restores the entire continuous eraser gesture");
        long beforeBadGesture = erasing.Revision;
        Expect<ArgumentOutOfRangeException>(() => erasing.ErasePath(new[] { new ImagePoint(10, 105), new ImagePoint(double.NaN, 105) }, 3), "A malformed later eraser point rejects the whole gesture");
        Check(erasing.Revision == beforeBadGesture && erasing.AnnotationCount == 3, "Invalid continuous eraser input cannot partially erase objects");
    }

    private static async Task CheckCancellationAndInvalidEditsAsync()
    {
        using EditorSession session = new();
        session.OpenImageBytes(CreateImage(360, 240));
        session.AddText("0007 Aa-01", new(20, 20), 0xFF000000, 14);
        long revision = session.Revision;
        byte[] before = (await session.RenderPreviewAsync()).PngBytes;
        Expect<ArgumentOutOfRangeException>(() => session.AddShape(AnnotationShape.Arrow, new(double.NaN, 1), new(20, 30), 0xFF000000, 3), "Nonfinite shape coordinates are rejected");
        Expect<ArgumentOutOfRangeException>(() => session.MoveAnnotation(0, new(double.PositiveInfinity, 1)), "Nonfinite move delta is rejected");
        Expect<ArgumentOutOfRangeException>(() => session.AddText("must not replace", new(1, 1), 0xFF000000, float.NaN), "Nonfinite text size is rejected");
        Expect<ArgumentOutOfRangeException>(() => session.EraseAt(new(20, 20), 0), "Zero eraser radius is rejected");
        Check(session.Revision == revision && session.AnnotationCount == 1 && session.GetAnnotation(0)!.Text!.Text == "0007 Aa-01", "Invalid mutations retain current text, count and revision");
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => session.RecognizeTextAsync(canceled.Token), "Pre-canceled OCR does not begin recognition");
        Check(session.Revision == revision && PixelHash((await session.RenderPreviewAsync()).PngBytes) == PixelHash(before), "Canceled OCR preserves all document content and rendered pixels");
    }

    private static async Task MeasureLargeImageWorkAsync(string output)
    {
        // This deliberately bounded fixture is a grid of opaque colored panels,
        // not a photograph or a UI screenshot. Encoding characteristics differ
        // from those inputs, so its timings cannot establish all-image speed.
        const int width = 4096, height = 2160, editCount = 8;
        byte[] source;
        using (Bitmap bitmap = new(width, height, PixelFormat.Format32bppArgb))
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.White);
                for (int row = 0; row < 12; row++)
                    for (int column = 0; column < 16; column++)
                    {
                        using Brush brush = new SolidBrush(Color.FromArgb(255, (column * 31 + row * 17) % 256,
                            (column * 13 + row * 41) % 256, (column * 7 + row * 29) % 256));
                        graphics.FillRectangle(brush, column * 256 + 5, row * 180 + 5, 246, 170);
                    }
            }
            using MemoryStream encoded = new();
            bitmap.Save(encoded, ImageFormat.Png);
            source = encoded.ToArray();
        }

        List<object> samples = new();
        samples.Add(SampleMemory("Before session"));
        using (EditorSession session = new())
        {
            Stopwatch clock = Stopwatch.StartNew();
            session.OpenImageBytes(source);
            clock.Stop();
            performance.Add(new { Operation = "OpenImageBytes", Input = "Opaque 16×12 colored-panel PNG grid", Width = width, Height = height,
                InputBytes = source.Length, ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds });
            Check(session.ImageWidth == width && session.ImageHeight == height, "Large fixture opens at its original dimensions");
            samples.Add(SampleMemory("After open"));

            clock.Restart();
            PreviewSnapshot preview = await session.RenderPreviewAsync();
            clock.Stop();
            performance.Add(new { Operation = "RenderPreviewAsync", Width = width, Height = height, OutputBytes = preview.PngBytes.Length,
                ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds });
            Check(preview.Revision == session.Revision && preview.PngBytes.Length > 0, "Large preview identifies the current document");
            samples.Add(SampleMemory("After first preview"));

            var editTimes = new List<double>();
            for (int index = 0; index < editCount; index++)
            {
                clock.Restart();
                session.AddStroke(new[] { new ImagePoint(32, 40 + index * 220), new ImagePoint(width - 32, 40 + index * 220) },
                    0xFFE24046, 4, false);
                preview = await session.RenderPreviewAsync();
                clock.Stop();
                editTimes.Add(clock.Elapsed.TotalMilliseconds);
            }
            performance.Add(new { Operation = "AddStroke plus RenderPreviewAsync", Width = width, Height = height,
                Iterations = editCount, EachElapsedMilliseconds = editTimes, TotalElapsedMilliseconds = editTimes.Sum(),
                FinalPreviewBytes = preview.PngBytes.Length });
            Check(session.AnnotationCount == editCount && preview.Revision == session.Revision, "Repeated large-image edits remain committed and previewed");
            samples.Add(SampleMemory("After eight edit/preview operations"));

            string path = Path.Combine(output, "performance-large.png");
            clock.Restart();
            SaveSnapshotResult result = await session.SaveAsync(path);
            clock.Stop();
            performance.Add(new { Operation = "Atomic PNG SaveAsync", Width = width, Height = height,
                OutputBytes = new FileInfo(path).Length, ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds });
            Check(result.SavedCurrentRevision && !session.IsDirty, "Large-image atomic save completes for the current revision");
            using Bitmap saved = new(path);
            Check(saved.Width == width && saved.Height == height && saved.GetPixel(2048, 40).ToArgb() == unchecked((int)0xFFE24046),
                "Large-image saved output retains dimensions and a committed source-pixel stroke");
            samples.Add(SampleMemory("After save and independent decode"));
        }
        samples.Add(SampleMemory("After session disposal; no forced collection"));
        performance.Add(new { Operation = "Process memory samples", Samples = samples,
            Interpretation = "Working set and private bytes for the entire check process, including runtime, prior checks and transient native/managed allocations. Point samples do not establish peak memory or absence of a leak." });
    }

    private static async Task CheckCaptureRequestCancellationAsync()
    {
        // Only invalid or pre-canceled requests are passed. These paths must
        // exit before a capture thread, overlay, pixel read or desktop input.
        Expect<ArgumentNullException>(() => CaptureCoordinator.CaptureAsync(null!), "Missing capture request is rejected");
        Expect<ArgumentOutOfRangeException>(() => CaptureCoordinator.CaptureAsync(new CaptureRequest { Kind = (CaptureKind)999 }), "Unknown capture mode is rejected");
        Expect<ArgumentOutOfRangeException>(() => CaptureCoordinator.CaptureAsync(new CaptureRequest { DelaySeconds = -1 }), "Negative capture delay is rejected");
        Expect<ArgumentOutOfRangeException>(() => CaptureCoordinator.CaptureScrollingAsync(new CaptureRequest { DelaySeconds = 11 }), "Out-of-range scrolling capture delay is rejected");
        Expect<ArgumentException>(() => CaptureCoordinator.SelectRecordingRegionAsync(new CaptureRequest { Kind = CaptureKind.Freeform }), "Recording rejects an unsupported region mode");
        Expect<ArgumentException>(() => CaptureCoordinator.AdjustRecordingRegionAsync(0, new RecordingRegion(0, 0, 1, 200)),
            "Recording area adjustment rejects a region too narrow to capture");
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        var request = new CaptureRequest { OwnerWindow = 0, Kind = CaptureKind.Rectangle };
        await ExpectAsync<OperationCanceledException>(() => CaptureCoordinator.CaptureAsync(request, canceled.Token), "Pre-canceled screenshot capture exits without selecting a region");
        foreach (bool scrolling in new[] { false, true })
            await ExpectAsync<OperationCanceledException>(() => CaptureCoordinator.CaptureInteractiveAsync(request, scrolling,
                ScrollingReviewAppearance.Light, cancellationToken: canceled.Token), "Cancel the interactive picker before showing either starting mode");
        await ExpectAsync<OperationCanceledException>(() => CaptureCoordinator.CaptureScrollingAsync(request, cancellationToken: canceled.Token), "Pre-canceled scrolling capture exits without selecting a region");
        await ExpectAsync<OperationCanceledException>(() => CaptureCoordinator.SelectRecordingRegionAsync(request, canceled.Token), "Pre-canceled recording-region selection exits without selecting a region");
        await ExpectAsync<OperationCanceledException>(() => CaptureCoordinator.AdjustRecordingRegionAsync(0,
            new RecordingRegion(-600, -200, 320, 180), canceled.Token),
            "Pre-canceled adjustment accepts negative desktop coordinates and exits before opening the overlay");
    }

    private static async Task CheckVideoCopyAsync(string output)
    {
        // Save-copy is a byte transaction, so these opaque bytes deliberately
        // are not passed into a decoder or described as a playable video.
        byte[] opaque = new byte[400001];
        for (int index = 0; index < opaque.Length; index++) opaque[index] = (byte)((index * 37 + 11) % 251);
        string source = Path.Combine(output, "opaque-copy-fixture.mp4");
        string copy = Path.Combine(output, "opaque-copy-result.mp4");
        File.WriteAllBytes(source, opaque);
        Expect<ArgumentException>(() => VideoReviewService.SaveCopyAsync(source, source), "Save-copy refuses to overwrite its original");
        Expect<ArgumentException>(() => VideoReviewService.SaveCopyAsync(source, Path.Combine(output, "not-converted.avi")), "Save-copy cannot masquerade as format conversion");
        Check(!File.Exists(Path.Combine(output, "not-converted.avi")) && File.ReadAllBytes(source).SequenceEqual(opaque), "Rejected copy requests leave source bytes and filenames intact");
        await VideoReviewService.SaveCopyAsync(source, copy);
        Check(File.ReadAllBytes(copy).SequenceEqual(opaque), "Buffered save-copy preserves every source byte across buffer boundaries");
        byte[] existing = Encoding.UTF8.GetBytes("Previous user file must survive cancellation and publication failure.");
        File.WriteAllBytes(copy, existing);
        using (CancellationTokenSource canceled = new())
        {
            canceled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => VideoReviewService.SaveCopyAsync(source, copy, canceled.Token), "Pre-canceled video copy is rejected");
        }
        Check(File.ReadAllBytes(copy).SequenceEqual(existing), "Canceled video copy preserves the previous destination");
        using (FileStream locked = new(copy, FileMode.Open, FileAccess.Read, FileShare.None))
            await ExpectAsync<IOException>(() => VideoReviewService.SaveCopyAsync(source, copy), "Locked destination prevents copy publication");
        Check(File.ReadAllBytes(copy).SequenceEqual(existing) && File.ReadAllBytes(source).SequenceEqual(opaque), "Failed copy publication preserves previous destination and original source");
        await ExpectAsync<FileNotFoundException>(() => VideoReviewService.SaveCopyAsync(Path.Combine(output, "not-present.mp4"), copy), "Missing source reports a copy failure");
        Check(File.ReadAllBytes(copy).SequenceEqual(existing), "Missing copy source cannot replace an existing destination");
        Check(!Directory.EnumerateFiles(output, ".snip-video-copy-*", SearchOption.TopDirectoryOnly).Any(), "Canceled and failed copies leave no temporary file");
        await VideoReviewService.SaveCopyAsync(source, copy);
        Check(File.ReadAllBytes(copy).SequenceEqual(opaque), "Copy retries successfully after a failed atomic replacement");

        string contested = Path.Combine(output, "opaque-video-copy-contested.mp4");
        ImageSaveTarget cleared = AtomicImageWriter.PrepareDestination(contested);
        File.WriteAllBytes(contested, existing);
        await ExpectAsync<IOException>(() => Task.Run(() =>
            VideoReviewService.SavePreparedCopy(source, cleared, CancellationToken.None, maximumBytes: null)),
            "Video copy cannot replace a destination created after selection");
        Check(File.ReadAllBytes(contested).SequenceEqual(existing), "A later-created video destination keeps every competing byte");

        ImageSaveTarget chosen = AtomicImageWriter.PrepareDestination(contested);
        DateTime written = File.GetLastWriteTimeUtc(contested);
        DateTime created = File.GetCreationTimeUtc(contested);
        byte[] later = (byte[])existing.Clone();
        later[^1] ^= 1;
        File.WriteAllBytes(contested, later);
        File.SetLastWriteTimeUtc(contested, written);
        Check(File.GetCreationTimeUtc(contested) == created && File.GetLastWriteTimeUtc(contested) == written &&
            new FileInfo(contested).Length == existing.Length, "The competing video update preserves the original file metadata");
        await ExpectAsync<IOException>(() => Task.Run(() =>
            VideoReviewService.SavePreparedCopy(source, chosen, CancellationToken.None, maximumBytes: null)),
            "Video copy rejects an external edit that preserves timestamps and length");
        Check(File.ReadAllBytes(contested).SequenceEqual(later), "The conflicting video destination remains byte-exact");

        ImageSaveTarget confirmed = AtomicImageWriter.PrepareDestination(contested);
        await Task.Run(() => VideoReviewService.SavePreparedCopy(source, confirmed, CancellationToken.None, maximumBytes: null));
        Check(File.ReadAllBytes(contested).SequenceEqual(opaque) && File.ReadAllBytes(source).SequenceEqual(opaque),
            "An explicitly reselected video destination accepts the complete staged copy");
        Check(!Directory.EnumerateFiles(output, ".snip-video-copy-*").Any() &&
            !Directory.EnumerateFiles(output, ".snip-winui-recovery-*").Any(),
            "Safe video replacement leaves no staging files or obsolete recovery copies");
    }

    private static object SampleMemory(string stage)
    {
        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        return new { Stage = stage, SampledUtc = DateTimeOffset.UtcNow, WorkingSetBytes = process.WorkingSet64,
            PrivateMemoryBytes = process.PrivateMemorySize64, ManagedHeapBytes = GC.GetTotalMemory(forceFullCollection: false) };
    }

    private static byte[] CreateImage(int width, int height)
    {
        using Bitmap bitmap = new(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, Color.FromArgb(255, (x * 13 + y * 3) % 256, (x * 5 + y * 7) % 256, (x * 11 + y * 17) % 256));
        using MemoryStream encoded = new();
        bitmap.Save(encoded, ImageFormat.Png);
        return encoded.ToArray();
    }

    private static uint Pixel(byte[] png, int x, int y)
    {
        using MemoryStream stream = new(png, writable: false);
        using Bitmap bitmap = new(stream);
        return unchecked((uint)bitmap.GetPixel(x, y).ToArgb());
    }

    private static string PixelHash(byte[] png)
    {
        using MemoryStream stream = new(png, writable: false);
        using Bitmap bitmap = new(stream);
        return PixelHash(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
    }

    private static string CropPixelHash(byte[] png, Rectangle crop)
    {
        using MemoryStream stream = new(png, writable: false);
        using Bitmap bitmap = new(stream);
        return PixelHash(bitmap, crop);
    }

    private static string PixelHash(Bitmap bitmap, Rectangle area)
    {
        byte[] pixels = new byte[checked(area.Width * area.Height * 4)];
        int index = 0;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                uint argb = unchecked((uint)bitmap.GetPixel(x, y).ToArgb());
                pixels[index++] = (byte)(argb >> 24);
                pixels[index++] = (byte)(argb >> 16);
                pixels[index++] = (byte)(argb >> 8);
                pixels[index++] = (byte)argb;
            }
        return Convert.ToHexString(SHA256.HashData(pixels));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Check failed: " + message);
        assertions++;
    }

    private static void Expect<TException>(Action action, string message) where TException : Exception
    {
        try { action(); }
        catch (TException) { Check(true, message); return; }
        throw new InvalidOperationException("Expected " + typeof(TException).Name + ": " + message);
    }

    private static async Task ExpectAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try { await action(); }
        catch (TException) { Check(true, message); return; }
        throw new InvalidOperationException("Expected " + typeof(TException).Name + ": " + message);
    }

    private sealed class StaContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();
        public override void Post(SendOrPostCallback callback, object? state) => queue.Add((callback, state));
        internal void Run(Task task)
        {
            while (!task.IsCompleted)
                if (queue.TryTake(out var work, 100)) work.Callback(work.State);
            task.GetAwaiter().GetResult();
        }
        internal T RunWithResult<T>(Task<T> task)
        {
            Run(task);
            return task.GetAwaiter().GetResult();
        }
        public void Dispose() => queue.Dispose();
    }
}
