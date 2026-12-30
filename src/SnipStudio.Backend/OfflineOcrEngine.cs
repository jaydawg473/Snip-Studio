#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NativeLine = SnipStudio.TextLineRegion;
using NativeRecovery = SnipStudio.RecognizedTextRecovery;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

internal static partial class OfflineOcrEngine
{
    private const int MaximumOutput = 1_048_576;
    private const int MaximumSparseRows = 24;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 12
    };
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);
    internal sealed record Box(float X, float Y, float Width, float Height)
    {
        internal RectangleF ToRectangle() => new(X, Y, Width, Height);
    }
    internal sealed record Word(string Text, Box Bounds, int[]? Weak = null);
    internal sealed record Row(string Text, Box Bounds, Word[] Words, double Confidence, int Agreement);
    internal sealed record Response(string Kind, Box? Panel, Row[] Rows);
    private enum ReadMode { Standard, InterruptedLine, LineAnchor }

    internal static Task<NativeResult> RecognizeAsync(Bitmap image, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        Task<NativeResult> windows = global::SnipStudio.TextRecognition.RecognizeAsync(image, token);
        string root = Path.Combine(AppContext.BaseDirectory, "ocr");
        if (image.Width < 8 || image.Height < 6 ||
            (long)image.Width * image.Height > 16_777_216 || !File.Exists(Path.Combine(root, "bundle.json")))
            return windows;
        Bitmap snapshot = image.Clone(new Rectangle(Point.Empty, image.Size), PixelFormat.Format32bppArgb);
        return Task.Run(async () =>
        {
            using (snapshot)
            {
                NativeResult primary = await windows.ConfigureAwait(false);
                long nativeMs = elapsed.ElapsedMilliseconds, panelMs = 0, regionMs = 0;
                token.ThrowIfCancellationRequested();
                if ((primary.Available && !primary.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ||
                    primary.TextAngle is double angle && Math.Abs(angle) > 2)
                    return primary;
                // A full pixel match already supplies an independent read of every
                // visible code row. Skip the model worker only on complete matches.
                var monoPlane = new OcrMonospace.GreenPlane(snapshot);
                var verified = OcrMonospace.TryRead(primary, snapshot, token, monoPlane);
                if (verified != null)
                {
                    token.ThrowIfCancellationRequested();
                    ApplyCode(primary, verified);
                    await CheckFinalImageAsync(primary, snapshot, token).ConfigureAwait(false);
                    primary.TimingBreakdown = $"windows={nativeMs} panel=0 regions=0 total={elapsed.ElapsedMilliseconds} layout=verified-grid";
                    return primary;
                }
                if (OcrFontProof.TryVerifyPanel(primary, snapshot, token, monoPlane))
                {
                    token.ThrowIfCancellationRequested();
                    FinishReading(primary, snapshot, token);
                    await CheckFinalImageAsync(primary, snapshot, token).ConfigureAwait(false);
                    primary.TimingBreakdown = $"windows={nativeMs} panel=0 regions=0 total={elapsed.ElapsedMilliseconds} layout=verified-panel";
                    return primary;
                }
                string host = Path.Combine(AppContext.BaseDirectory, "translation", "runtime", "node.exe");
                byte[]? gray = null;
                Rectangle[]? detected = null;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                    budget.CancelAfter(TimeSpan.FromSeconds(12));
                    await WorkerGate.WaitAsync(budget.Token).ConfigureAwait(false);
                    try
                    {
                        long start = elapsed.ElapsedMilliseconds;
                        gray = Luminance(snapshot, budget.Token);
                        Response? panel = null;
                        if (snapshot.Width is >= 80 and <= 1800 && snapshot.Height is >= 38 and <= 900 &&
                            gray.Length <= 1_600_000)
                        {
                            panel = await ReviewPanelAsync(primary, snapshot, gray, root, host, budget, token)
                                .ConfigureAwait(false);
                        }
                        panelMs = elapsed.ElapsedMilliseconds - start;
                        using var review = CancellationTokenSource.CreateLinkedTokenSource(token);
                        review.CancelAfter(TimeSpan.FromSeconds(6));
                        try
                        {
                            if (primary.Lines.Count <= 2048)
                            {
                                detected = DetectTextRegions(snapshot.Size, gray, review.Token);
                                await ReviewRegionsAsync(primary, snapshot.Size, gray, detected, panel, root, host, review.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                        finally { regionMs = elapsed.ElapsedMilliseconds - start - panelMs; }
                    }
                    finally { ReleaseWorker(); }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    primary.Message += " The local second read reached its time limit.";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                    InvalidOperationException or Win32Exception or ArgumentException or global::SnipStudio.TranslationException)
                {
                    // Log the failure category without capturing text or paths.
                    Trace.TraceWarning("The local OCR worker did not complete ({0}).", error.GetType().Name);
                    primary.Message += " The local second read was unavailable.";
                }
                // A second read can supply a new word split. Verify its separator
                // against the same source pixels before exposing the final text.
                token.ThrowIfCancellationRequested();
                NativeRecovery.RecoverSpacedFilenameExtensions(primary, snapshot, token);
                global::SnipStudio.OcrPunctuationRecovery.Recover(primary, snapshot, token);
                var reading = OcrMonospace.TryRead(primary, snapshot, token, monoPlane);
                bool verifiedMono = reading == null && OcrFontProof.TryReadMonoRows(primary, snapshot, token, monoPlane);
                if (!verifiedMono && (reading ?? OcrCodeLayout.TryArrange(primary)) is { } code)
                {
                    ApplyCode(primary, code);
                    if (reading == null) OcrCodeGlyphs.Recover(primary, snapshot, token);
                }
                else if (!verifiedMono)
                {
                    OcrChatGraphics.Protect(primary, snapshot, token);
                    OcrShortWordRecovery.Recover(primary, snapshot, token);
                    OcrNumericPunctuation.Recover(primary, snapshot, token);
                    OcrInlineNumberRecovery.Recover(primary, snapshot, token);
                    OcrFileListSpacing.Recover(primary, snapshot, token);
                    OcrIdentifierGlyphs.Recover(primary, snapshot, token);
                    global::SnipStudio.OcrPunctuationRecovery.VerifyPrintedRows(primary, snapshot, token);
                    OcrFontProof.Recover(primary, snapshot, token);
                    await OcrFontProof.ReviewTruncatedRunsAsync(primary, snapshot, token).ConfigureAwait(false);
                }
                FinishReading(primary, snapshot, token);
                // The snapshot is immutable. Reuse only image data, never the
                // earlier layout or the set of regions it appeared to cover.
                await CheckFinalImageAsync(primary, snapshot, token, gray, detected).ConfigureAwait(false);
                primary.TimingBreakdown = $"windows={nativeMs} panel={panelMs} regions={regionMs} total={elapsed.ElapsedMilliseconds} " +
                    $"layout={(verifiedMono || reading != null ? "raster" : primary.IsCodeLayout ? "columns" : "standard")}";
                return primary;
            }
        });
    }

    private static void FinishReading(NativeResult primary, Bitmap snapshot, CancellationToken token)
    {
        OcrFontProof.FinishWindow(primary, snapshot, token);
        OcrFontProof.ReviewInlinePathGap(primary, snapshot, token);
        OcrFontProof.ReviewSplitCaption(primary, snapshot, token);
        OcrFontProof.ReviewProseRuns(primary, snapshot, token);
        OcrFontProof.ReviewInlineTimes(primary, snapshot, token, warnOnly: false);
        // Reconstruct row order after recovering cells and separating
        // graphics. An extra icon can otherwise create a false column.
        EditorSession.OrderDenseTableRows(primary);
        OcrFieldLayout.Separate(primary, snapshot, token);
        OcrBinaryGlyphs.Recover(primary, snapshot, token);
        OcrFontProof.RecoverTextPane(primary, snapshot, token);
    }

    private static void ApplyCode(NativeResult primary, List<NativeLine> code)
    {
        primary.Lines.Clear();
        primary.Lines.AddRange(code);
        primary.Text = string.Join(Environment.NewLine, code.Select(line => line.Text));
        primary.IsCodeLayout = true;
    }

    private static async Task<Response?> ReviewPanelAsync(NativeResult primary, Bitmap snapshot, byte[] gray,
        string root, string host, CancellationTokenSource budget, CancellationToken token)
    {
        var sparse = NativeRecovery.FindSparseColumnRecovery(primary, snapshot.Size, budget.Token,
            reviewExisting: true, snapshot: snapshot);
        if (sparse is not null && sparse.MissingRows.Count == 0 &&
            !sparse.ReviewCells.Any(cell => cell.Runs.Count > 1)) sparse = null;
        if (primary.DetectedGrid != null)
            await ReviewGridCellsAsync(primary, snapshot.Size, gray, root, host, budget.Token)
                .ConfigureAwait(false);
        Response? response = null;
        byte[] panelCopy = gray;
        if (sparse is not null)
        {
            await RecoverSparseBatchesAsync(primary, sparse, snapshot.Size,
                (batch, slots, cancellation) => ReadLocalAsync(snapshot.Size, gray, root, host,
                    batch, slots, cancellation), budget.Token).ConfigureAwait(false);
        }
        else
        {
            panelCopy = SmallLabelPolarity(snapshot.Size, gray);
            response = await ReadLocalAsync(snapshot.Size, panelCopy, root, host, null, null,
                budget.Token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (response is not null)
        {
            int previousPasses = primary.RecoveryPasses;
            Merge(primary, response, snapshot.Size, gray, caseOnly: panelCopy != gray, source: snapshot);
            if (panelCopy == gray && TerminalOcrRecovery.Apply(primary, response, gray, snapshot.Size, token))
            {
                if (primary.RecoveryPasses == previousPasses) RecordRecovery(primary, response);
                else primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
            }
            if (panelCopy == gray)
            {
                await TerminalOcrRecovery.ReviewSwitchesAsync(primary, response, snapshot, budget.Token).ConfigureAwait(false);
                await TerminalOcrRecovery.ReviewClippedSideLabelAsync(primary, response, snapshot, budget.Token).ConfigureAwait(false);
            }
        }
        if (sparse is null && response?.Kind != "dark" &&
            !await TryRecoverFragmentedRowsAsync(primary, snapshot.Size, gray, root, host,
                budget.Token).ConfigureAwait(false))
        {
            await TryRecoverClippedEdgeTextAsync(primary, snapshot.Size, gray, root, host,
                budget.Token).ConfigureAwait(false);
            await TryRecoverInterruptedLineAsync(primary, snapshot.Size, gray, root, host,
                budget.Token).ConfigureAwait(false);
        }
        await TryRecoverHighlightedFilenameAsync(primary, snapshot.Size, gray, root, host,
            budget.Token).ConfigureAwait(false);
        await TryRecoverMissingClocksAsync(primary, snapshot.Size, gray, root, host,
            budget.Token).ConfigureAwait(false);
        await TryRecoverMissingFileSizesAsync(primary, snapshot.Size, gray, root, host,
            budget.Token).ConfigureAwait(false);
        RecoverVerifiedDllSuffixes(primary, snapshot.Size, gray, budget.Token);
        using var amountBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        amountBudget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await TryCorrectFileSizeAmountsAsync(primary, snapshot.Size, gray, root, host,
                amountBudget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (amountBudget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            primary.Message += " File-size review reached its time limit.";
        }

        // The preceding rereads can use nearly all of their time
        // on dense captures. Give the bounded filename review its
        // own window inside the editor's overall OCR deadline.
        using var filenameBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        filenameBudget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await ReviewFilenameLettersAsync(primary, snapshot.Size, gray, root, host,
                filenameBudget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (filenameBudget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            primary.Message += " Filename review reached its time limit.";
        }

        using var tableLabelBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        tableLabelBudget.CancelAfter(TimeSpan.FromSeconds(4));
        await TryRecoverClippedTableLabelsAsync(primary, snapshot.Size, gray, root, host,
            tableLabelBudget.Token).ConfigureAwait(false);
        return response;
    }

    private static async Task<Response?> ReadLocalAsync(Size size, byte[] gray, string root, string host,
        NativeRecovery.SparseColumnRecovery? sparse, Box[]? slots, CancellationToken token, ReadMode mode = ReadMode.Standard)
    {
        token.ThrowIfCancellationRequested();
        byte[] request = JsonSerializer.SerializeToUtf8Bytes(
            new { width = size.Width, height = size.Height, gray,
                sparseColumn = sparse is null ? null : ToBox(sparse.Column), sparseRows = sparse is null ? null : slots,
                gapRow = mode == ReadMode.InterruptedLine, gapAnchor = mode == ReadMode.LineAnchor }, Json);
        return await ReadLocalResponseAsync<Response>(root, host, request, token, mode == ReadMode.InterruptedLine)
            .ConfigureAwait(false);
    }

    private static async Task<T?> ReadLocalResponseAsync<T>(string root, string host, byte[] request,
        CancellationToken token, bool interruptedLine = false) where T : class
    {
        if (!interruptedLine)
            return await ReadSessionAsync<T>(root, host, request, token).ConfigureAwait(false);
        using IDisposable lease = TranslationRuntimeTrust.VerifyAndLockInterruptedLineOcr(root, host, token);
        var start = WorkerStart(root, host);
        using Process process = Process.Start(start) ?? throw new IOException("The local OCR worker did not start.");
        try
        {
            Task<string> result = ReadBoundedAsync(process.StandardOutput, MaximumOutput, token);
            Task<string> error = ReadBoundedAsync(process.StandardError, 16 * 1024, token);
            await process.StandardInput.BaseStream.WriteAsync(request, token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("The local OCR worker did not return a result.");
            return JsonSerializer.Deserialize<T>(await result.ConfigureAwait(false), Json);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
        }
    }

    private static async Task TryRecoverInterruptedLineAsync(NativeResult primary, Size size, byte[] gray,
        string root, string host, CancellationToken token)
    {
        InterruptedLineQuery? query = FindInterruptedLine(primary, size, gray, token);
        if (query is null || !File.Exists(Path.Combine(root, TranslationRuntimeTrust.InterruptedLineModel))) return;

        Response? recovered = await ReadCropAsync(query.Source, ReadMode.InterruptedLine).ConfigureAwait(false);
        if (recovered is not { Kind: "gap-row", Rows.Length: 1 } ||
            MergeInterruptedLine(primary, query, recovered, size, gray, token)) return;

        Response? left = await ReadCropAsync(query.LeftProofSource, ReadMode.LineAnchor).ConfigureAwait(false);
        Response? right = await ReadCropAsync(query.RightProofSource, ReadMode.LineAnchor).ConfigureAwait(false);
        MergeInterruptedLine(primary, query, recovered, size, gray, token, left, right);

        Task<Response?> ReadCropAsync(Rectangle crop, ReadMode mode)
        {
            var pixels = new byte[crop.Width * crop.Height];
            for (int row = 0; row < crop.Height; row++)
            {
                token.ThrowIfCancellationRequested();
                Buffer.BlockCopy(gray, (crop.Top + row) * size.Width + crop.Left,
                    pixels, row * crop.Width, crop.Width);
            }
            return ReadLocalAsync(crop.Size, pixels, root, host, null, null, token, mode);
        }
    }

    private static Box ToBox(Rectangle area) => new(area.X, area.Y, area.Width, area.Height);

    private static async Task<string> ReadBoundedAsync(StreamReader stream, int limit, CancellationToken token)
    {
        var content = new StringBuilder();
        char[] buffer = new char[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (content.Length + count > limit) throw new IOException("The local OCR worker exceeded its output limit.");
            content.Append(buffer, 0, count);
        }
        return content.ToString();
    }

    private static byte[] Luminance(Bitmap image, CancellationToken token)
    {
        byte[] gray = new byte[image.Width * image.Height];
        byte[] row = new byte[image.Width * 4];
        BitmapData bits = image.LockBits(new Rectangle(Point.Empty, image.Size),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), row, 0, row.Length);
                for (int x = 0; x < image.Width; x++)
                {
                    int offset = x * 4;
                    int intensity = (row[offset] + 6 * row[offset + 1] + 3 * row[offset + 2]) / 10;
                    gray[y * image.Width + x] = (byte)(255 - (255 - intensity) * row[offset + 3] / 255);
                }
            }
        }
        finally { image.UnlockBits(bits); }
        return gray;
    }

    // The offline panel reader handles faint ink on solid dark panels.
    // Give it the inverse of a pale label, without changing source colors
    // used by selection, conversion or the original Windows read.
    internal static byte[] SmallLabelPolarity(Size size, byte[] gray)
    {
        if (size.Width > 512 || size.Height > 128 || gray.Length == 0 ||
            gray.Length != size.Width * size.Height || gray[0] < 200) return gray;
        int paper = gray[0], darkest = paper, uniform = 0;
        foreach (byte shade in gray)
        {
            if (shade > paper + 4 || shade < paper - 140) return gray;
            if (shade >= paper - 3) uniform++;
            darkest = Math.Min(darkest, shade);
        }
        if (uniform < gray.Length * .9 || darkest > paper - 12) return gray;
        return Array.ConvertAll(gray, shade => (byte)(255 - shade));
    }

    internal static void Merge(NativeResult primary, Response response, Size size, ReadOnlySpan<byte> gray = default,
        bool caseOnly = false, Bitmap? source = null)
    {
        if (response.Kind is not ("light" or "dark") || response.Rows is not { Length: > 0 and <= 64 })
            return;
        RectangleF frame = new(0, 0, size.Width, size.Height);
        RectangleF panel = response.Panel?.ToRectangle() ?? frame;
        if (!Valid(panel, frame)) return;
        int accepted = 0;
        foreach (Row row in AgreeingRows(response.Rows))
        {
            RectangleF bounds = row.Bounds.ToRectangle();
            if (primary.ProtectedGraphics.Any(bounds.IntersectsWith) || CreateLine(row, panel) is not NativeLine line) continue;
            bool protectedOverlap = false;
            var matches = new List<int>();
            for (int index = 0; index < primary.Lines.Count; index++)
            {
                NativeLine prior = primary.Lines[index];
                RectangleF overlap = RectangleF.Intersect(bounds, prior.Bounds);
                if (overlap.Width < 1 || overlap.Height < Math.Min(bounds.Height, prior.Bounds.Height) * .5f)
                    continue;
                var tolerance = bounds;
                tolerance.Inflate(3, 3);
                if (!tolerance.Contains(prior.Bounds) || (!prior.ExcludedGraphicBounds.IsEmpty && bounds.IntersectsWith(prior.ExcludedGraphicBounds)))
                { protectedOverlap = true; break; }
                matches.Add(index);
                if (!prior.ExcludedGraphicBounds.IsEmpty)
                    line.ExcludedGraphicBounds = line.ExcludedGraphicBounds.IsEmpty ? prior.ExcludedGraphicBounds :
                        RectangleF.Union(line.ExcludedGraphicBounds, prior.ExcludedGraphicBounds);
            }
            if (protectedOverlap) continue;
            if (caseOnly && (matches.Count != 1 || !string.Equals(primary.Lines[matches[0]].Text,
                line.Text, StringComparison.OrdinalIgnoreCase))) continue;
            if (matches.Count == 1)
            {
                NativeLine prior = primary.Lines[matches[0]];
                if (prior.Text == line.Text || WouldReplaceVerifiedLeadingZero(prior, line, size, gray) ||
                    OcrFontProof.WouldReplaceVerifiedNumber(prior, line, source)) continue;
            }
            if (matches.Count == 0 && response.Kind != "dark" && primary.Lines.Count > 0)
            {
                // New rows must align with existing text in this light column.
                if (!primary.Lines.Any(p => Math.Abs(p.Bounds.Left - bounds.Left) <= 8))
                    continue;
            }
            int insertion = matches.Count > 0 ? matches[0] :
                primary.Lines.FindIndex(prior => prior.Bounds.Top > bounds.Top && prior.Bounds.Left >= panel.Left - 2);
            if (insertion < 0) insertion = primary.Lines.Count;
            for (int index = matches.Count - 1; index >= 0; index--) primary.Lines.RemoveAt(matches[index]);
            primary.Lines.Insert(insertion, line);
            accepted++;
        }
        if (accepted == 0) return;
        primary.Available = true;
        if (string.IsNullOrWhiteSpace(primary.Language)) primary.Language = "en";
        RecordRecovery(primary, response);
    }

    private static bool WouldReplaceVerifiedLeadingZero(NativeLine prior, NativeLine replacement, Size size,
        ReadOnlySpan<byte> gray)
    {
        if (gray.IsEmpty || (long)size.Width * size.Height != gray.Length ||
            prior.Text.Length != replacement.Text.Length || prior.Words.Count != replacement.Words.Count)
            return false;
        int differingIndex = prior.Text.AsSpan().CommonPrefixLength(replacement.Text);
        if (differingIndex >= prior.Text.Length || prior.Text[differingIndex] != '0' ||
            replacement.Text[differingIndex] != 'O' ||
            !prior.Text.AsSpan(differingIndex + 1).SequenceEqual(replacement.Text.AsSpan(differingIndex + 1)))
            return false;

        for (int i = 0; i < prior.Words.Count; i++)
        {
            global::SnipStudio.TextWordRegion word = prior.Words[i];
            global::SnipStudio.TextWordRegion alternative = replacement.Words[i];
            if (word.Text == alternative.Text) continue;
            if (word.Text.Length is < 4 or > 12 || !word.Text.StartsWith("000", StringComparison.Ordinal) ||
                word.Text.Any(character => !char.IsAsciiDigit(character)) || alternative.Text.Length != word.Text.Length ||
                alternative.Text[0] != 'O' || !alternative.Text.AsSpan(1).SequenceEqual(word.Text.AsSpan(1)))
                return false;
            var frame = new RectangleF(0, 0, size.Width, size.Height);
            RectangleF overlap = RectangleF.Intersect(word.Bounds, alternative.Bounds);
            if (!Valid(word.Bounds, frame) || overlap.Width < word.Bounds.Width * .8f ||
                overlap.Height < word.Bounds.Height * .8f) return false;
            Rectangle bounds = Rectangle.Ceiling(word.Bounds);
            bounds.Inflate(1, 1);
            return HaveIdenticalLeadingGlyphs(Rectangle.Intersect(bounds, Rectangle.Truncate(frame)),
                word.Text.Length, size.Width, gray);
        }
        return false;
    }

    private static bool HaveIdenticalLeadingGlyphs(Rectangle bounds, int characters, int stride, ReadOnlySpan<byte> gray)
    {
        if (bounds.Width is < 15 or > 160 || bounds.Height is < 8 or > 48) return false;
        int background = gray[bounds.Top * stride + bounds.Left];
        if (Math.Abs(gray[bounds.Top * stride + bounds.Right - 1] - background) > 8 ||
            Math.Abs(gray[(bounds.Bottom - 1) * stride + bounds.Left] - background) > 8 ||
            Math.Abs(gray[(bounds.Bottom - 1) * stride + bounds.Right - 1] - background) > 8)
            return false;

        Span<(int Left, int Width)> leading = stackalloc (int, int)[3];
        int count = 0, start = -1;
        for (int x = bounds.Left; x <= bounds.Right; x++)
        {
            bool occupied = false;
            if (x < bounds.Right)
                for (int y = bounds.Top; y < bounds.Bottom; y++)
                    if (Math.Abs(gray[y * stride + x] - background) >= 40) { occupied = true; break; }
            if (occupied)
            {
                if (start < 0) start = x;
            }
            else if (start >= 0)
            {
                if (count < leading.Length) leading[count] = (start, x - start);
                count++;
                start = -1;
            }
        }
        if (count != characters) return false;
        int width = leading[0].Width;
        // Small hinted glyphs can give O and 0 exactly the same outline.
        if (width < 7 || leading[1].Width != width || leading[2].Width != width) return false;

        // An existing zero survives only when the reader's first three zero
        // glyphs match in the source raster, with intervening empty columns.
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            int row = y * stride;
            ReadOnlySpan<byte> reference = gray.Slice(row + leading[0].Left, width);
            if (!reference.SequenceEqual(gray.Slice(row + leading[1].Left, width)) ||
                !reference.SequenceEqual(gray.Slice(row + leading[2].Left, width))) return false;
        }
        return true;
    }

    internal static async Task RecoverSparseBatchesAsync(NativeResult primary, NativeRecovery.SparseColumnRecovery sparse,
        Size size, Func<NativeRecovery.SparseColumnRecovery, Box[], CancellationToken, Task<Response?>> read,
        CancellationToken token)
    {
        // The worker accepts at most 24 slots per request. Keep missing cells
        // ahead of split-cell review, and merge each verified batch immediately.
        var work = sparse.MissingRows.Select(bounds => (Bounds: bounds, Cell: (NativeRecovery.SparseColumnReviewCell?)null))
            .Concat(sparse.ReviewCells.Where(cell => cell.Runs.Count > 1)
                .Select(cell => (cell.Bounds, Cell: (NativeRecovery.SparseColumnReviewCell?)cell)));
        foreach (var batch in work.Chunk(MaximumSparseRows))
        {
            token.ThrowIfCancellationRequested();
            var batchPlan = new NativeRecovery.SparseColumnRecovery(sparse.Column,
                batch.Where(entry => entry.Cell is null).Select(entry => entry.Bounds).ToList(),
                batch.Select(entry => entry.Cell).OfType<NativeRecovery.SparseColumnReviewCell>().ToList(),
                sparse.LabelLeft, sparse.LeftTolerance);
            Box[] slots = batch.OrderBy(entry => entry.Bounds.Y)
                .Select(entry => ToBox(Rectangle.Truncate(entry.Bounds))).ToArray();
            Response? response = await read(batchPlan, slots, token).ConfigureAwait(false);
            if (response is not null) MergeSparse(primary, response, batchPlan, size, token);
        }
    }

    internal static void MergeSparse(NativeResult primary, Response response, NativeRecovery.SparseColumnRecovery sparse,
        Size size, CancellationToken token)
    {
        if (response.Kind != "sparse-column" || response.Rows is not { Length: > 0 and <= 64 } ||
            response.Panel?.ToRectangle() != (RectangleF)sparse.Column) return;

        var missing = new NativeResult { Available = true };
        var split = new NativeResult { Available = true };
        foreach (Row row in AgreeingRows(response.Rows))
        {
            if (CreateLine(row, sparse.Column) is not NativeLine line) continue;
            // Whole-cell reads of split names require all three image views
            // to agree. The merger also checks the original character runs.
            if (row.Agreement >= 3 && row.Confidence >= .99 && sparse.ReviewCells.Any(cell =>
                cell.Runs.Count > 1 && cell.Bounds.Contains(line.Bounds))) split.Lines.Add(line);
            else missing.Lines.Add(line);
        }
        var source = new Rectangle(Point.Empty, size);
        int inserted = NativeRecovery.MergeSparseColumnRecovery(primary, missing, sparse, source, token);
        int rejoined = NativeRecovery.MergeSparseColumnReview(primary, split, sparse, source, token);
        if (inserted + rejoined > 0) RecordRecovery(primary, response);
    }

    private static IEnumerable<Row> AgreeingRows(IEnumerable<Row> rows)
    {
        foreach (var band in rows.Where(IsCandidate).GroupBy(row => (row.Bounds.Y, row.Bounds.Height)))
        {
            Row[] best = band.OrderByDescending(candidate => candidate.Agreement).Take(2).ToArray();
            if (best.Length == 1 || best[0].Agreement > best[1].Agreement) yield return best[0];
        }
    }

    private static NativeLine? CreateLine(Row row, RectangleF panel)
    {
        RectangleF bounds = row.Bounds.ToRectangle();
        if (!Valid(bounds, panel)) return null;
        var line = new NativeLine { Bounds = bounds, Text = row.Text, RecognitionClipBounds = panel };
        int offset = 0;
        foreach (Word word in row.Words)
        {
            if (word is null || word.Bounds is null || string.IsNullOrWhiteSpace(word.Text) || !Valid(word.Bounds.ToRectangle(), bounds))
                return null;
            int next = row.Text.IndexOf(word.Text, offset, StringComparison.Ordinal);
            if (next < 0 || !OnlySpaces(row.Text.AsSpan(offset, next - offset))) return null;
            offset = next + word.Text.Length;
            line.Words.Add(new global::SnipStudio.TextWordRegion { Text = word.Text, Bounds = word.Bounds.ToRectangle() });
        }
        return OnlySpaces(row.Text.AsSpan(offset)) ? line : null;
    }

    private static void RecordRecovery(NativeResult primary, Response response)
    {
        primary.Text = string.Join(Environment.NewLine, primary.Lines.Select(line => line.Text));
        primary.RecoveryRawText += (primary.RecoveryRawText.Length == 0 ? "" : Environment.NewLine) +
            string.Join(Environment.NewLine, response.Rows.Select(row => row?.Text ?? ""));
        primary.RecoveryPasses++;
        primary.Message = "Text ready. The local second read recovered text. Review identifiers against the image.";
    }

    private static bool IsCandidate(Row row) => row is not null && row.Bounds is not null &&
        row.Words is { Length: > 0 and <= 128 } && row.Agreement >= 2 && double.IsFinite(row.Confidence) &&
        row.Confidence is >= .95 and <= 1 && !string.IsNullOrWhiteSpace(row.Text) &&
        row.Text.Length <= 512 && !row.Text.Any(char.IsControl);

    private static bool OnlySpaces(ReadOnlySpan<char> text)
    {
        foreach (char character in text)
            if (!char.IsWhiteSpace(character)) return false;
        return true;
    }

    private static bool Valid(RectangleF rectangle, RectangleF container) =>
        float.IsFinite(rectangle.X) && float.IsFinite(rectangle.Y) &&
        float.IsFinite(rectangle.Width) && float.IsFinite(rectangle.Height) &&
        rectangle.Width >= 1 && rectangle.Height >= 1 && container.Contains(rectangle);
}
