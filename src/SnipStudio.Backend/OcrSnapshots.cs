#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using NativeLine = global::SnipStudio.TextLineRegion;
using NativeOcrResult = global::SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

/// <summary>Coordinates in the original image's physical pixels.</summary>
public readonly record struct OcrBounds(double X, double Y, double Width, double Height);

public sealed class OcrWordSnapshot
{
    public string Text { get; }
    public OcrBounds Bounds { get; }
    public OcrWordSnapshot(string text, OcrBounds bounds)
    {
        Text = text ?? throw new ArgumentNullException(nameof(text));
        Bounds = bounds;
    }
}

public sealed class OcrLineSnapshot
{
    public int Index { get; }
    public string Text { get; }
    public OcrBounds Bounds { get; }
    public IReadOnlyList<OcrWordSnapshot> Words { get; }

    public OcrLineSnapshot(int index, string text, OcrBounds bounds, IReadOnlyList<OcrWordSnapshot> words)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        Index = index;
        Text = text ?? throw new ArgumentNullException(nameof(text));
        Bounds = bounds;
        ArgumentNullException.ThrowIfNull(words);
        var copy = new OcrWordSnapshot[words.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = words[i] ?? throw new ArgumentException("Every OCR word must be present.", nameof(words));
        Words = Array.AsReadOnly(copy);
    }
}

/// <summary>
/// A detached, immutable OCR result tied to one document revision. Raw output
/// preserves the provider spelling. Ambiguous binary names retain an alternative.
/// </summary>
public sealed class OcrSnapshot
{
    private global::SnipStudio.TextOverlaySelection? selectionGeometry;
    internal EditorSession Owner { get; }
    internal object ImageIdentity { get; }
    internal global::SnipStudio.TextRecognitionResult NativeResult { get; }
    internal global::SnipStudio.TextOverlaySelection SelectionGeometry =>
        selectionGeometry ??= new(NativeResult.Lines);
    public long Revision { get; }
    public bool Available { get; }
    public string Text { get; }
    public string RawText { get; }
    public string RecoveryRawText { get; }
    public string Language { get; }
    public string Message { get; }
    public double? TextAngle { get; }
    public int RecoveryPasses { get; }
    public int IndependentRegions { get; }
    public int RetriedRegions { get; }
    internal bool IsCodeLayout { get; }
    internal bool HasFormControls { get; }
    public string? TimingBreakdown { get; }
    public bool HasUncertainClippedText { get; }
    public bool HasAmbiguousFilenames { get; }
    public IReadOnlyList<OcrUncertainCharacter> UncertainCharacters { get; }
    public IReadOnlyList<OcrBounds> PossibleMissingText { get; }
    public bool WasResized { get; }
    public IReadOnlyList<OcrLineSnapshot> Lines { get; }
    public IReadOnlyList<OcrBounds> ProtectedGraphics { get; }

    internal OcrSnapshot(EditorSession owner, object imageIdentity, long revision,
        global::SnipStudio.TextRecognitionResult result)
    {
        Owner = owner;
        ImageIdentity = imageIdentity;
        Revision = revision;
        Available = result.Available;
        string providerText = result.Text ?? "";
        RawText = result.RawText ?? providerText;
        RecoveryRawText = result.RecoveryRawText ?? "";
        Language = result.Language ?? "";
        Message = result.Message ?? "";
        TextAngle = result.TextAngle;
        RecoveryPasses = result.RecoveryPasses;
        IndependentRegions = result.IndependentRegions;
        RetriedRegions = result.RetriedRegions;
        IsCodeLayout = result.IsCodeLayout;
        TimingBreakdown = result.TimingBreakdown;
        HasUncertainClippedText = result.HasUncertainClippedText;
        WasResized = result.WasResized;
        var native = new global::SnipStudio.TextRecognitionResult
        {
            Available = Available, RawText = RawText, RecoveryRawText = RecoveryRawText,
            Language = Language, Message = Message, TextAngle = TextAngle,
            RecoveryPasses = RecoveryPasses, WasResized = WasResized, HasUncertainClippedText = HasUncertainClippedText,
            DetectedGrid = result.DetectedGrid, IndependentRegions = IndependentRegions, RetriedRegions = RetriedRegions,
            HasVerifiedSwitches = result.HasVerifiedSwitches,
            IsCaptionedDialog = result.IsCaptionedDialog
        };
        native.ProtectedGraphics.AddRange(result.ProtectedGraphics);
        var lines = new List<OcrLineSnapshot>(result.Lines.Count);
        var ordered = VerticalReadingOrder(result, out bool form);
        HasFormControls = form;
        foreach (var source in ordered)
        {
            // Keep each line's words and text verbatim, including duplicates.
            // Both the editor and selection use the same detached line order.
            var line = new global::SnipStudio.TextLineRegion
            {
                Text = source?.Text ?? "", Bounds = source?.Bounds ?? RectangleF.Empty,
                AlternativeSpelling = source?.AlternativeSpelling,
                ExcludedGraphicBounds = source?.ExcludedGraphicBounds ?? RectangleF.Empty,
                RecognitionClipBounds = source?.RecognitionClipBounds ?? RectangleF.Empty
            };
            var words = new List<OcrWordSnapshot>();
            if (source != null)
                foreach (var word in source.Words)
                {
                    if (word == null) continue;
                    line.Words.Add(new global::SnipStudio.TextWordRegion
                    {
                        Text = word.Text ?? "", Bounds = word.Bounds, Footprint = word.Footprint
                    });
                    words.Add(new OcrWordSnapshot(word.Text ?? "", FromRectangle(word.Bounds)));
                }
            lines.Add(new OcrLineSnapshot(lines.Count, line.Text, FromRectangle(line.Bounds), words));
            native.Lines.Add(line);
            if (!string.IsNullOrEmpty(line.AlternativeSpelling)) HasAmbiguousFilenames = true;
        }
        Lines = new ReadOnlyCollection<OcrLineSnapshot>(lines);
        ProtectedGraphics = Array.AsReadOnly(native.ProtectedGraphics
            .Concat(native.Lines.Select(line => line.ExcludedGraphicBounds))
            .Where(bounds => !bounds.IsEmpty).Distinct().Select(FromRectangle).ToArray());
        // Windows can return an aggregate with spaces where its individual
        // OCR lines ended. Copy the same ordered rows the editor displays.
        Text = lines.Count == 0 ? providerText.ReplaceLineEndings("\r\n")
            : string.Join("\r\n", lines.Select(line => line.Text));
        native.Text = Text;
        NativeResult = native;
        UncertainCharacters = OcrUncertainty.Find(native.Lines, result);
        PossibleMissingText = Array.AsReadOnly(result.PossibleMissingText.Select(FromRectangle).ToArray());
    }

    private static IEnumerable<NativeLine> VerticalReadingOrder(NativeOcrResult result, out bool form)
    {
        // The switch detector has already paired each state with its
        // title. Treat them as independent controls during Copy All.
        form = result.HasVerifiedSwitches;
        var lines = result.Lines;
        if (form) return lines;
        if (lines.Count is < 2 or > 4096 ||
            (result.TextAngle is double angle && (!double.IsFinite(angle) || Math.Abs(angle) > 2)))
            return lines;

        bool inverted = false;
        for (int index = 0; index < lines.Count; index++)
        {
            if (lines[index] is not { Bounds: var bounds } ||
                !float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Right) ||
                !float.IsFinite(bounds.Top) || !float.IsFinite(bounds.Bottom) ||
                bounds.Left < 0 || bounds.Top < 0 || bounds.Width <= 0 || bounds.Height <= 0)
                return lines;
            if (index > 0)
            {
                RectangleF previous = lines[index - 1].Bounds;
                inverted |= MidpointY(bounds) < MidpointY(previous) && !SameTextRow(bounds, previous);
            }
        }
        bool inspectForm = !result.IsCodeLayout && result.DetectedGrid == null && lines.Count is >= 8 and <= 80;
        if (!inverted && !inspectForm) return lines;

        int[] order = Enumerable.Range(0, lines.Count).OrderBy(index => MidpointY(lines[index].Bounds)).ToArray();
        if (inspectForm)
        {
            int[] candidate = (int[])order.Clone();
            if (global::SnipStudio.OcrFontProof.TryOrderChoiceForm(result, candidate) ||
                HasDetachedFormActions(lines, candidate) || HasStorageSummary(lines, candidate))
            {
                form = true;
                return candidate.Select(index => lines[index]);
            }
        }
        if (!inverted) return lines;
        if (!result.IsCodeLayout && result.DetectedGrid is null &&
            TryAttachDetachedSize(lines, out var paired)) return paired;
        if (!HasSingleVerticalFlow(lines))
        {
            // Preserve the provider's reading order for prose columns and wrapped cells.
            if (result.DetectedGrid != null ||
                (!TryOrderDataRows(lines, order) && !IsFragmentedFlow(lines, order) &&
                 !TryOrderControlRows(lines, order))) return lines;
            return order.Select(index => lines[index]);
        }
        for (int start = 0; start < order.Length;)
        {
            RectangleF anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length && SameTextRow(anchor, lines[order[end]].Bounds)) end++;
            Array.Sort(order, start, end - start, Comparer<int>.Create((a, b) =>
                lines[a].Bounds.Left.CompareTo(lines[b].Bounds.Left)));
            start = end;
        }
        return order.Select(index => lines[index]);
    }

    // A single attachment's size can be read as a separate column after the reply
    // field. Move only that value, preserving provider order for all other lines.
    // Storage breakdowns have a heading followed by two aligned lanes.
    // Require right-aligned measurements across multiple rows so unrelated
    // prose columns and single attachments retain provider order.
    private static bool HasStorageSummary(List<NativeLine> lines, int[] order)
    {
        if (order.Length < 9 || order.Length % 2 == 0) return false;
        var heading = lines[order[0]].Bounds;
        float bottom = heading.Bottom;
        float rightEdge = 0;
        int sizes = 0;
        for (int i = 1; i < order.Length; i += 2)
        {
            var a = lines[order[i]].Bounds;
            var b = lines[order[i + 1]].Bounds;
            if (!SameTextRow(a, b) || Math.Min(a.Top, b.Top) <= bottom) return false;
            if (a.Left > b.Left)
            {
                (order[i], order[i + 1]) = (order[i + 1], order[i]);
                (a, b) = (b, a);
            }
            float height = Math.Max(a.Height, b.Height);
            if (b.Left - a.Right < 2 * height || Math.Abs(a.Left - heading.Left) > 4 * height) return false;
            if (global::SnipStudio.OcrFontProof.StorageSize.IsMatch(lines[order[i + 1]].Text ?? ""))
            {
                if (sizes > 0 && Math.Abs(b.Right - rightEdge) > height) return false;
                if (sizes++ == 0) rightEdge = b.Right;
            }
            else if (i != 1 && i != order.Length - 2) return false;
            bottom = Math.Max(a.Bottom, b.Bottom);
        }
        return sizes >= 3;
    }

    private static bool TryAttachDetachedSize(List<NativeLine> lines, out NativeLine[] paired)
    {
        paired = [];
        if (lines.Count is < 3 or > 256) return false;
        int size = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (!global::SnipStudio.OcrFontProof.StorageSize.IsMatch(lines[i].Text ?? "")) continue;
            if (size != -1) return false; // Multiple sizes may belong to a file list.
            size = i;
        }
        if (size < 2) return false;
        var bounds = lines[size].Bounds;
        int file = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == size || !SameTextRow(lines[i].Bounds, bounds)) continue;
            if (file >= 0 || i >= size - 1 || lines[i].Bounds.Right >= bounds.Left ||
                Math.Abs(MidpointY(lines[i].Bounds) - MidpointY(bounds)) > bounds.Height * .4) return false;
            if (!HasFileExtension(lines[i].Text)) return false;
            file = i;
        }
        if (file < 0) return false;
        float bottom = Math.Max(bounds.Bottom, lines[file].Bounds.Bottom);
        for (int i = file + 1; i < size; i++)
            if (lines[i].Bounds.Top < bottom || lines[i].Bounds.Right > bounds.Left) return false;
        paired = lines.ToArray();
        Array.Copy(paired, file + 1, paired, file + 2, size - file - 1);
        paired[file + 1] = lines[size];
        return true;
    }

    private static bool HasFileExtension(string? text)
    {
        string name = text?.TrimEnd() ?? "";
        int dot = name.LastIndexOf('.');
        return dot >= 1 && name.Length - dot is >= 2 and <= 11 &&
            name[(dot + 1)..].All(char.IsAsciiLetterOrDigit);
    }

    // Forms can have a title and status, an instruction, aligned fields, then
    // right-aligned actions. Resolve the flow before table inference, even
    // when the provider has already supplied the controls in reading order.
    private static bool HasDetachedFormActions(List<NativeLine> lines, int[] order)
    {
        var rows = new List<RectangleF[]>();
        float height = lines.Select(line => line.Bounds.Height).Order().ElementAt(lines.Count / 2);
        float previousBottom = 0;
        for (int start = 0; start < order.Length;)
        {
            var anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length && SameTextRow(anchor, lines[order[end]].Bounds)) end++;
            if (end - start > 3) return false;
            Array.Sort(order, start, end - start, Comparer<int>.Create((a, b) =>
                lines[a].Bounds.Left.CompareTo(lines[b].Bounds.Left)));
            var row = order[start..end].Select(i => lines[i].Bounds).ToArray();
            if (row.Any(r => r.Top < previousBottom)) return false;
            for (int i = 1; i < row.Length; i++)
                if (row[i].Left - row[i - 1].Right < 2 * height) return false;
            rows.Add(row);
            previousBottom = row.Max(r => r.Bottom);
            start = end;
        }
        if (rows.Count < 5) return false;
        if (rows[^1].Length == 1)
            return HasLabeledFields(rows, height) || HasMessageMetadata(lines, order, rows, height);
        // A report may have a title and status at the top, one text lane
        // throughout, then paired navigation at the bottom. Verify both
        // outside edges and require the body to span the gutter.
        if (rows[0].Length == 2 && rows[^1].Length == 2 &&
            rows[0][0].Height > rows[0][1].Height * 1.25f &&
            rows[0][1].Left - rows[0][0].Right > 6 * height &&
            Math.Abs(rows[0][1].Right - rows[^1][1].Right) <= 2 * height &&
            Math.Abs(rows[0][0].Left - rows[^1][0].Left) <= 2 * height &&
            rows[^1].Min(b => b.Top) - rows[^2].Max(b => b.Bottom) >= height &&
            rows.Skip(1).SkipLast(1).All(r => r.Length == 1 && Math.Abs(r[0].Left - rows[0][0].Left) <= 2 * height) &&
            rows.Skip(1).SkipLast(1).Count(r => r[0].Right > (rows[0][0].Right + rows[0][1].Left) / 2) >= 2)
            return true;
        if (HasInlineControl(lines, order, rows, height) || HasInsetFieldsAndAction(rows, height) ||
            HasPairedFieldsAndActions(rows, height)) return true;
        if (order.Length < 10 || rows[0].Length != 2 || rows[1].Length != 1 || rows[^2].Length < 2)
            return false;

        int first = 2;
        while (first < rows.Count - 1 && rows[first].Length == 1) first++;
        if (rows.Count - 1 - first < 2) return false;
        var columns = rows[first];
        var actions = rows[^1];
        if (rows[1][0].Height < 1.22f * height && rows[1][0].Right <= columns[1].Left)
            return false;
        if (actions[^2].Left < columns[0].Left + 6 * height ||
            actions[^2].Width > 10 * height || actions[^1].Width > 10 * height ||
            actions.Min(r => r.Top) - rows[^2].Max(r => r.Bottom) < height ||
            Math.Abs(columns[^1].Left - actions[^1].Left) < 2 * height)
            return false;
        for (int i = first; i < rows.Count - 1; i++)
        {
            var row = rows[i];
            if (row.Length != columns.Length) return false;
            for (int j = 0; j < row.Length; j++)
                if (Math.Abs(row[j].Left - columns[j].Left) > height * 2) return false;
        }
        return true;
    }

    // A form may have one heading, aligned label/value pairs and two buttons
    // below the value column. Require the action strip to break both the
    // regular field pitch and the column alignment before overriding OCR.
    private static bool HasPairedFieldsAndActions(List<RectangleF[]> rows, float height)
    {
        if (rows[0].Length != 1 || rows[0][0].Height < 1.25f * height ||
            rows.Skip(1).Any(row => row.Length != 2)) return false;
        var fields = rows[1];
        var actions = rows[^1];
        float pitch = MidpointY(rows[2][0]) - MidpointY(fields[0]);
        if (pitch < 2 * height || Math.Abs(fields[0].Left - rows[0][0].Left) > height ||
            fields[0].Top - rows[0][0].Bottom < height ||
            actions[0].Left - fields[1].Left < 2 * height ||
            actions.Any(action => action.Width > 10 * height) ||
            actions.Min(a => a.Top) - rows[^2].Max(b => b.Bottom) < pitch) return false;

        for (int i = 2; i < rows.Count - 1; i++)
        {
            if (Math.Abs(MidpointY(rows[i][0]) - MidpointY(rows[i-1][0]) - pitch) > height ||
                Math.Abs(rows[i][0].Left - fields[0].Left) > height ||
                Math.Abs(rows[i][1].Left - fields[1].Left) > height) return false;
        }
        return true;
    }

    // A full-width field can precede a pair of side-by-side fields. Require
    // the same label-to-value inset and spacing in all three, a distinct title
    // and a detached action beyond the right label. A shared gutter alone
    // still allows plain-text table copy to read across each row.
    private static bool HasInsetFieldsAndAction(List<RectangleF[]> rows, float height)
    {
        int first = rows.FindIndex(row => row.Length > 1);
        if (first < 3 || first > rows.Count - 3 || rows[0][0].Height < 1.25f * height ||
            rows.Skip(first).Any(row => row.Length != 2)) return false;

        var label = rows[first - 2][0];
        var value = rows[first - 1][0];
        var labels = rows[first];
        var values = rows[first + 1];
        var footer = rows[^1];
        float inset = value.Left - label.Left;
        if (inset < .5f * height || inset > 2 * height ||
            Math.Abs(label.Left - rows[0][0].Left) > height ||
            Math.Abs(labels[0].Left - label.Left) > height ||
            Math.Abs(footer[0].Left - label.Left) > height ||
            footer[1].Width > 10 * height || footer[1].Left <= labels[1].Right ||
            footer[1].Left - labels[1].Left < 3 * height ||
            footer.Min(r => r.Top) - rows[^2].Max(r => r.Bottom) < height) return false;

        float pitch = MidpointY(value) - MidpointY(label);
        for (int col = 0; col < labels.Length; col++)
            if (Math.Abs(values[col].Left - labels[col].Left - inset) > .5f * height ||
                Math.Abs(MidpointY(values[col]) - MidpointY(labels[col]) - pitch) > height) return false;
        return true;
    }

    // A progress value or a path picker can share a column with the final
    // action. Require one such row, a single body lane and a detached footer.
    private static bool HasInlineControl(List<NativeLine> lines, int[] order, List<RectangleF[]> rows, float height)
    {
        int field = rows.FindIndex(row => row.Length > 1);
        if (field < 0 || field > rows.Count - 4) return false;
        var header = rows[field];
        var footer = rows[^1];
        if (header.Length != 2 || header[1].Width > 8 * height ||
            header[1].Left - header[0].Right < 6 * height ||
            Math.Abs(header[1].Right - footer[^1].Right) > 4 * height ||
            footer[^2].Left - header[0].Left < 8 * height ||
            footer[^2].Width > 10 * height || footer[^1].Width > 10 * height ||
            footer.Min(r => r.Top) - rows[^2].Max(r => r.Bottom) < height)
            return false;

        // All rows above this one contain exactly one line.
        string value = lines[order[field + 1]].Text?.Trim() ?? "";
        bool progress = value.EndsWith('%') && decimal.TryParse(value[..^1].TrimEnd().Replace(',', '.'),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal percent) && percent <= 100;
        bool picker = (value.EndsWith('…') || value.EndsWith("...", StringComparison.Ordinal)) &&
            value.Any(char.IsLetter) && Path.IsPathFullyQualified(lines[order[field]].Text ?? "");
        if (!progress && !picker) return false;
        for (int i = field + 1; i < rows.Count - 1; i++)
            if (rows[i].Length != 1 || Math.Abs(rows[i][0].Left - header[0].Left) > 2 * height)
                return false;
        return true;
    }

    // A block of aligned label/value pairs needs a distinct heading or action
    // strip above and a return to single-column text below. A regular pair of
    // prose columns or a table with just a missing value is insufficient.
    private static bool HasLabeledFields(List<RectangleF[]> rows, float height)
    {
        var top = rows[0];
        bool toolbar = top.Length == 3 && top.All(r => r.Width < 10 * height);
        bool title = top.Length == 1 && top[0].Height >= 1.25f * height;
        if (!title && !toolbar) return false;
        int first = rows.FindIndex(1, row => row.Length == 2);
        int last = rows.FindLastIndex(row => row.Length == 2);
        if (first < 1 || last > rows.Count - 3 || last - first < 2) return false;
        var columns = rows[first];
        if (title && (columns[0].Left - top[0].Left < .5f * height ||
            Math.Abs(rows[^1][0].Left - top[0].Left) > height)) return false;
        if (toolbar && (first != 1 || Math.Abs(top[1].Left - columns[1].Left) < height ||
            top[2].Left - columns[1].Right < 4 * height)) return false;

        int pairs = 0;
        for (int i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Length == 1)
            {
                if (Math.Abs(row[0].Left - columns[0].Left) > 2 * height &&
                    !(toolbar && i < last && Math.Abs(row[0].Left - columns[1].Left) <= height)) return false;
                continue;
            }
            if (row.Length != 2 || Math.Abs(row[0].Left - columns[0].Left) > height ||
                Math.Abs(row[1].Left - columns[1].Left) > height) return false;
            pairs++;
        }
        return pairs >= 3 || toolbar && pairs == 2;
    }

    // A sender and time followed by a wider message can repeat around an
    // attachment. Move the separate clock and file size with their own rows.
    private static bool HasMessageMetadata(List<NativeLine> lines, int[] order, List<RectangleF[]> rows, float height)
    {
        int clocks = 0, attachments = 0, start = 0;
        for (int i = 0; i < rows.Count - 1; i++)
        {
            var row = rows[i];
            start += row.Length;
            if (row.Length == 1) continue;
            if (row.Length != 2) return false;
            string value = lines[order[start - 1]].Text ?? "";
            if (global::SnipStudio.OcrFontProof.StorageSize.IsMatch(value) &&
                HasFileExtension(lines[order[start - 2]].Text))
            {
                attachments++;
                continue;
            }
            if (rows[i + 1].Length != 1 || Math.Abs(rows[i + 1][0].Left - row[0].Left) > height ||
                rows[i + 1][0].Right < row[1].Right ||
                !DateTime.TryParseExact(value, "h:mm tt", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return false;
            clocks++;
        }
        return clocks >= 2 && attachments == 1;
    }

    // A dialog or conversation can have a narrow set of controls returned
    // after all the labels. Require mixed single and paired rows, a separate
    // action row and a shift in the right-hand lane. Two regular columns,
    // interleaved paragraphs and continuation lines are not sufficient.
    private static bool TryOrderControlRows(List<NativeLine> lines, int[] order)
    {
        if (order.Length is < 8 or > 80) return false;
        float height = lines.Select(line => line.Bounds.Height).Order().ElementAt(lines.Count / 2);
        float previousBottom = 0, minSide = float.PositiveInfinity, maxSide = 0;
        int single = 0, paired = 0;
        for (int start = 0; start < order.Length;)
        {
            var anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length && SameTextRow(anchor, lines[order[end]].Bounds)) end++;
            int count = end - start;
            if (count > 3 || (end == order.Length && count < 2)) return false;
            Array.Sort(order, start, count, Comparer<int>.Create((a, b) =>
                lines[a].Bounds.Left.CompareTo(lines[b].Bounds.Left)));
            float bottom = 0;
            for (int i = start; i < end; i++)
            {
                var cell = lines[order[i]].Bounds;
                if (start > 0 && cell.Top < previousBottom) return false;
                // A footer may start with a long status label. Require two
                // compact controls after it and keep the separation check
                // on the entire row, including the status text.
                if (end == order.Length)
                {
                    if (cell.Top - previousBottom < height) return false;
                    if (i >= end - 2 && cell.Width > 12 * height) return false;
                }
                if (i > start && cell.Left - lines[order[i - 1]].Bounds.Right < 2 * height)
                    return false;
                bottom = Math.Max(bottom, cell.Bottom);
            }
            previousBottom = bottom;
            if (count == 1) single++;
            else
            {
                float side = lines[order[end - 1]].Bounds.Left;
                minSide = Math.Min(minSide, side);
                maxSide = Math.Max(maxSide, side);
                paired++;
            }
            start = end;
        }
        return single >= 2 && paired >= 3 && maxSide - minSide >= 3 * height;
    }

    private static bool IsFragmentedFlow(List<NativeLine> lines, int[] order)
    {
        // Short, staggered fragments separated by ordinary word spaces can
        // be returned as columns. A wide gutter is evidence against joining.
        int groups = 0;
        for (int start = 0; start < order.Length;)
        {
            var anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length && SameTextRow(anchor, lines[order[end]].Bounds)) end++;
            Array.Sort(order, start, end - start, Comparer<int>.Create((a, b) =>
                lines[a].Bounds.Left.CompareTo(lines[b].Bounds.Left)));
            for (int i = start + 1; i < end; i++)
            {
                var prior = lines[order[i - 1]].Bounds;
                var next = lines[order[i]].Bounds;
                if (next.Left < prior.Right - 1 || next.Left - prior.Right > Math.Max(prior.Height, next.Height) * 1.6)
                    return false;
            }
            if (end - start > 1) groups++;
            start = end;
        }
        return groups >= 2;
    }

    private static bool TryOrderDataRows(List<NativeLine> lines, int[] order)
    {
        int columns = 0;
        for (int start = 0; start < order.Length; start += columns)
        {
            var anchor = lines[order[start]].Bounds;
            int end = start + 1;
            while (end < order.Length && SameTextRow(anchor, lines[order[end]].Bounds)) end++;
            if (columns == 0) columns = end - start;
            if (columns is < 3 or > 32 || end - start != columns || order.Length < 3 * columns) return false;
            Array.Sort(order, start, columns, Comparer<int>.Create((a,b) =>
                lines[a].Bounds.Left.CompareTo(lines[b].Bounds.Left)));
            for (int col = 0; col < columns; col++)
            {
                var cell = lines[order[start + col]].Bounds;
                var first = lines[order[col]].Bounds;
                if (Math.Min(Math.Abs(first.Left - cell.Left), Math.Abs(first.Right - cell.Right)) > 5 ||
                    (col > 0 && cell.Left - lines[order[start + col - 1]].Bounds.Right < 6)) return false;
            }
        }
        return true;
    }

    private static bool HasSingleVerticalFlow(List<NativeLine> lines)
    {
        // Chat timestamps or indented lines may sit above or below the main
        // flow. Recurring side runs inside it can be a second column even when
        // their baselines never align, so defer to the provider in that case.
        float[] heights = lines.Select(line => line.Bounds.Height).Order().ToArray();
        float tolerance = Math.Max(24, heights[heights.Length / 2] * 2.5f);
        RectangleF[] byLeft = lines.Select(line => line.Bounds).OrderBy(bounds => bounds.Left).ToArray();
        int laneFirst = 0, laneLast = 0;
        for (int first = 0, last = 0; last < byLeft.Length; last++)
        {
            while (byLeft[last].Left - byLeft[first].Left > tolerance) first++;
            if (last - first > laneLast - laneFirst) (laneFirst, laneLast) = (first, last);
        }
        if ((laneLast - laneFirst + 1) * 5 < byLeft.Length * 3) return false;

        float top = float.PositiveInfinity, bottom = float.NegativeInfinity;
        for (int index = laneFirst; index <= laneLast; index++)
        {
            top = Math.Min(top, byLeft[index].Top);
            bottom = Math.Max(bottom, byLeft[index].Bottom);
        }
        float previousSideLeft = float.NegativeInfinity;
        for (int index = 0; index < byLeft.Length; index++)
        {
            RectangleF bounds = byLeft[index];
            if (index >= laneFirst && index <= laneLast || bounds.Top >= bottom || bounds.Bottom <= top) continue;
            // A single indent and a distant continuation do not form a column.
            if (bounds.Left - previousSideLeft <= tolerance) return false;
            previousSideLeft = bounds.Left;
        }
        return true;
    }

    private static float MidpointY(RectangleF area) => area.Top + area.Height / 2;

    private static bool SameTextRow(RectangleF first, RectangleF second) =>
        Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top) >= Math.Min(first.Height, second.Height) / 2;

    internal static OcrBounds FromRectangle(RectangleF value) => new(value.X, value.Y, value.Width, value.Height);
}

public sealed class OcrSelectionSnapshot
{
    private readonly HashSet<(int LineIndex, int WordIndex)> selectedWords;
    internal OcrSnapshot Source { get; }
    public string Text { get; }
    /// <summary>One source region per selected line for edit and conversion.</summary>
    public IReadOnlyList<OcrBounds> Bands { get; }
    /// <summary>Individual selected word regions for the viewport highlight.</summary>
    public IReadOnlyList<OcrBounds> WordBands { get; }
    public IReadOnlyList<int> LineIndices { get; }
    /// <summary>The exact native character range, when the selection maps to a single line.</summary>
    public int SelectionStart { get; }
    public int SelectionLength { get; }

    internal OcrSelectionSnapshot(OcrSnapshot source, string text, IEnumerable<OcrBounds> bands,
        IEnumerable<OcrBounds> wordBands, IEnumerable<int> lines,
        IEnumerable<(int LineIndex, int WordIndex)>? words = null, int selectionStart = 0, int selectionLength = 0)
    {
        Source = source;
        Text = text;
        Bands = new List<OcrBounds>(bands).AsReadOnly();
        WordBands = new List<OcrBounds>(wordBands).AsReadOnly();
        LineIndices = new List<int>(lines).AsReadOnly();
        selectedWords = words == null ? new() : new(words);
        SelectionStart = selectionStart;
        SelectionLength = selectionLength;
    }

    internal bool IncludesWord(int lineIndex, int wordIndex) => selectedWords.Contains((lineIndex, wordIndex));
}

/// <summary>A source-style draft for one recognized line. Preparation leaves the image and Undo history intact.</summary>
public sealed class OcrLineEditSnapshot
{
    internal OcrSnapshot Source { get; }
    internal RectangleF SourceInk { get; }
    internal Rectangle SourceMask { get; }
    internal RectangleF ProtectedLayout { get; }
    internal float MinimumHeight { get; }

    public int ExistingAnnotationIndex { get; }
    public string Text { get; }
    public string Rtf { get; }
    public string FontFamily { get; }
    public TextFontStyle FontStyle { get; }
    public ImagePoint Location { get; }
    public uint Argb { get; }
    public uint BackgroundArgb { get; }
    public float FontSize { get; }
    public float LayoutWidth { get; }
    public float InitialEditorWidth { get; }
    public OcrBounds? EditorWidthLimits => ProtectedLayout.IsEmpty ? null : OcrSnapshot.FromRectangle(ProtectedLayout);
    public OcrBounds Mask => OcrSnapshot.FromRectangle(SourceMask);

    internal OcrLineEditSnapshot(OcrSnapshot source, int existingAnnotationIndex, string text, string rtf,
        string fontFamily, TextFontStyle fontStyle, PointF location, Color foreground, float fontSize,
        float layoutWidth, float minimumHeight, RectangleF sourceInk = default, Rectangle sourceMask = default,
        RectangleF protectedLayout = default, Color background = default, float initialEditorWidth = 0)
    {
        Source = source;
        ExistingAnnotationIndex = existingAnnotationIndex;
        Text = text;
        Rtf = rtf;
        FontFamily = fontFamily;
        FontStyle = fontStyle;
        Location = new ImagePoint(location.X, location.Y);
        Argb = unchecked((uint)foreground.ToArgb());
        BackgroundArgb = unchecked((uint)background.ToArgb());
        FontSize = fontSize;
        LayoutWidth = layoutWidth;
        InitialEditorWidth = initialEditorWidth > 0 ? initialEditorWidth : layoutWidth;
        MinimumHeight = minimumHeight;
        SourceInk = sourceInk;
        SourceMask = sourceMask;
        ProtectedLayout = protectedLayout;
    }
}

public sealed record OcrConversionResult(bool Applied, int LastAnnotationIndex, int ConvertedLineCount, string Message);
