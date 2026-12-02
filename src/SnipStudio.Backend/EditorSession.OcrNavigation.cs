#nullable enable
using System;
using System.Drawing;
using System.Linq;
using NativeResult = SnipStudio.TextRecognitionResult;

namespace SnipStudio.WinUI.Backend;

public sealed partial class EditorSession
{
    /// <summary>
    /// Updates navigation immediately after a source-line edit. The result is only
    /// for opening adjacent lines. Copy and conversion require fresh recognition.
    /// </summary>
    public OcrSnapshot? PrepareOcrNavigationAfterLineEdit(OcrLineEditSnapshot draft, long previousRevision,
        int annotationIndex)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(draft);
        OcrSnapshot source = draft.Source;
        if (!source.Available || source.Revision != previousRevision || !OcrSnapshotImageMatches(source))
            return null;
        if (document.Revision == previousRevision)
            return annotationIndex < 0 ? source : null;

        // Replacing an image line adds a source mask and appends its new note.
        // Moves, crops, and edits to pre-existing annotations use normal recovery.
        RectangleF mask = draft.SourceMask;
        RectangleF frame = new(PointF.Empty, document.ImageSize);
        if (document.Revision < previousRevision || draft.ExistingAnnotationIndex >= 0 ||
            annotationIndex < 1 || annotationIndex != document.AnnotationCount - 1 ||
            !ValidOcrBounds(mask) || !frame.Contains(mask) || document.GetAnnotationBounds(0) != mask ||
            document.GetTextAnnotation(annotationIndex) is not { } note ||
            !ValidOcrBounds(note.InkBounds) || !frame.Contains(note.InkBounds) ||
            !draft.ProtectedLayout.Contains(note.InkBounds))
            return null;

        var navigation = new NativeResult
        {
            Available = true,
            Language = source.Language,
            TextAngle = source.TextAngle,
            WasResized = source.WasResized,
            Message = source.Message,
            RawText = source.RawText,
            RecoveryRawText = source.RecoveryRawText,
            RecoveryPasses = source.RecoveryPasses,
            HasUncertainClippedText = source.HasUncertainClippedText
        };
        navigation.ProtectedGraphics.AddRange(source.NativeResult.ProtectedGraphics
            .Concat(source.NativeResult.Lines.Select(line => line.ExcludedGraphicBounds))
            .Where(ValidOcrBounds).Append(mask).Append(note.InkBounds).Distinct());
        navigation.Lines.AddRange(source.NativeResult.Lines.Where(line => ValidOcrBounds(line.Bounds) &&
            !line.Bounds.IntersectsWith(mask) && !line.Bounds.IntersectsWith(note.InkBounds)));
        return new OcrSnapshot(this, document.BaseIdentity, document.Revision, navigation);
    }
}
