#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SnipStudio.WinUI.Backend;

public sealed record OcrFilenameChoice(int LineIndex, string Original, string Alternative);

/// <summary>Optional copy formatting. Never changes the OCR data, annotations or edit bounds.</summary>
public sealed class OcrCopyReview
{
    private readonly int[] joins;
    private readonly int[] offsets;
    public string Original { get; }
    public bool CanJoinRows => joins.Length != 0;
    public IReadOnlyList<OcrFilenameChoice> Filenames { get; }
    private readonly Dictionary<int, int> wordOffsets = new();
    public IReadOnlyList<OcrUncertainCharacter> Suggestions { get; }

    internal OcrCopyReview(OcrSnapshot source, string copyText)
    {
        Original = copyText;
        var choices = new List<(int Offset, OcrFilenameChoice Choice)>();
        var rowBreaks = new List<int>();
        bool direct = copyText == source.Text;
        int position = 0;
        for (int i = 0; i < source.Lines.Count; i++)
        {
            var line = source.Lines[i];
            if (direct && i > 0 && !source.IsCodeLayout && source.NativeResult.DetectedGrid == null &&
                Math.Abs(source.TextAngle ?? 0) <= 2 && SameRow(source.Lines[i - 1], line))
                rowBreaks.Add(position - 2);

            string? other = source.NativeResult.Lines[i].AlternativeSpelling;
            if (!string.IsNullOrEmpty(other) && line.Text.Length > 0 && other.Length == line.Text.Length &&
                other != line.Text && !source.IsCodeLayout)
            {
                // Tables may have been reordered and flattened before review. Only
                // substitute a uniquely located whole cell in that representation.
                int at = direct ? position : UniqueCellOffset(copyText, line.Text);
                if (at >= 0) choices.Add((at, new OcrFilenameChoice(i, line.Text, other)));
            }
            position += line.Text.Length + 2; // OcrSnapshot.Text uses CRLF.
        }
        choices.Sort((a,b) => a.Offset.CompareTo(b.Offset));
        Filenames = Array.AsReadOnly(choices.Select(c => c.Choice).ToArray());
        var suggestions = new List<OcrUncertainCharacter>();
        if (direct)
        {
            var starts = new int[source.Lines.Count];
            for (int i = 1; i < starts.Length; i++)
                starts[i] = starts[i - 1] + source.Lines[i - 1].Text.Length + 2;
            foreach (var mark in source.UncertainCharacters)
            {
                if (mark.SuggestedWord == null) continue;
                wordOffsets.Add(mark.Start + starts[mark.LineIndex], suggestions.Count);
                suggestions.Add(mark);
            }
        }
        Suggestions = suggestions.AsReadOnly();
        offsets = choices.Select(c => c.Offset).ToArray();
        joins = rowBreaks.ToArray();
    }

    public string Format(bool joinRows, IReadOnlyCollection<int> alternativeLines,
        IReadOnlyCollection<int>? selectedSuggestions = null)
    {
        ArgumentNullException.ThrowIfNull(alternativeLines);
        if ((!joinRows || !CanJoinRows) && alternativeLines.Count == 0 && selectedSuggestions is not { Count: > 0 }) return Original;
        var copy = new StringBuilder(Original);
        if (selectedSuggestions is { Count: > 0 })
            foreach (var (at, id) in wordOffsets)
                if (selectedSuggestions.Contains(id))
                {
                    var suggestion = Suggestions[id];
                    copy[at] = suggestion.SuggestedWord![suggestion.Start - suggestion.WordStart];
                }
        for (int i = 0; i < Filenames.Count; i++)
        {
            var item = Filenames[i];
            if (!alternativeLines.Contains(item.LineIndex)) continue;
            for (int j = 0; j < item.Alternative.Length; j++)
                copy[offsets[i] + j] = item.Alternative[j];
        }
        if (!joinRows || !CanJoinRows) return copy.ToString();
        var rows = new StringBuilder(copy.Length - joins.Length);
        int start = 0;
        foreach (int index in joins)
        {
            rows.Append(copy, start, index - start).Append(' ');
            start = index + 2;
        }
        return rows.Append(copy, start, copy.Length - start).ToString();
    }

    private static bool SameRow(OcrLineSnapshot left, OcrLineSnapshot right)
    {
        if (string.IsNullOrWhiteSpace(left.Text) || string.IsNullOrWhiteSpace(right.Text)) return false;
        var a = left.Bounds;
        var b = right.Bounds;
        double height = Math.Min(a.Height, b.Height);
        return height > 0 && a.Width > 0 && b.Width > 0 && a.X + a.Width < b.X &&
            Math.Max(a.Height, b.Height) <= 1.6 * height &&
            Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y) >= height * .65;
    }

    private static int UniqueCellOffset(string text, string name)
    {
        int at = text.IndexOf(name, StringComparison.Ordinal);
        if (at < 0 || text.LastIndexOf(name, StringComparison.Ordinal) != at) return -1;
        int end = at + name.Length;
        return (at == 0 || char.IsWhiteSpace(text[at - 1])) &&
            (end == text.Length || char.IsWhiteSpace(text[end])) ? at : -1;
    }
}

public sealed partial class EditorSession
{
    public OcrCopyReview PrepareCopyReview(OcrSnapshot source) =>
        new(source, PrepareRecognizedTextForCopy(source));
}
