#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI.Backend
{
    public sealed partial class EditorSession
    {
        /// <summary>Apply color, opacity and optional geometry in a single undoable edit.</summary>
        public bool UpdateHighlightStyle(AnnotationSnapshot selection, uint argb, float? width = null,
            ImageRectangle? bounds = null)
        {
            RequireCurrentSelection(selection);
            return ApplyHighlightEdit(selection.Index, argb, width, bounds);
        }

        public bool ResizeHighlightBlock(AnnotationSnapshot selection, ImageRectangle bounds)
        {
            RequireCurrentSelection(selection);
            return ApplyHighlightEdit(selection.Index, null, null, bounds);
        }

        private bool ApplyHighlightEdit(int index, uint? argb, float? width, ImageRectangle? bounds)
        {
            var original = GetAnnotation(index)!;
            var highlight = original.Highlight ??
                throw new ArgumentException("Select a highlight to edit its appearance.");
            if (argb.HasValue && (argb.Value >> 24) == 0)
                throw new ArgumentOutOfRangeException(nameof(argb), "Choose a visible highlight color.");
            if (width.HasValue && !highlight.Width.HasValue)
                throw new ArgumentException("Width applies only to freehand highlights.", nameof(width));
            if (width.HasValue && width != highlight.Width) ValidateWidth(width.Value);
            if (bounds.HasValue && !highlight.IsBlock)
                throw new ArgumentException("Select a rectangular highlight to change its dimensions.", nameof(bounds));

            // Preserve clipped and fractional bands exactly during color-only changes.
            RectangleF? frame = bounds.HasValue && bounds.Value != original.Bounds
                ? ConvertFrame(bounds.Value, nameof(bounds), original) : null;
            uint nextColor = argb ?? highlight.Argb;
            if (frame is null && nextColor == highlight.Argb && (!width.HasValue || width == highlight.Width))
                return false;
            return document.RestyleHighlight(index, FromArgb(nextColor), width, frame);
        }

        /// <summary>Place the copy above the other annotations and return its selection index.</summary>
        public int DuplicateAnnotation(AnnotationSnapshot selection)
        {
            RequireCurrentSelection(selection);
            return document.DuplicateOverlay(selection.Index);
        }

        public bool CanReorderAnnotation(AnnotationSnapshot selection, LayerOrder order) =>
            IsAnnotationCurrent(selection) && document.LayerDestination(selection.Index, order) != selection.Index;

        /// <summary>Return the new index. Moving past the first or last editable layer does nothing.</summary>
        public int ReorderAnnotation(AnnotationSnapshot selection, LayerOrder order)
        {
            RequireCurrentSelection(selection);
            return document.ReorderOverlay(selection.Index, order);
        }
    }
}

namespace SnipStudio
{
    public sealed partial class EditorDocument
    {
        internal HighlightAnnotationSnapshot? GetHighlightStyle(int index) => Current.Annotations[index] switch
        {
            StrokeAnnotation { IsHighlighter: true } stroke =>
                new(unchecked((uint)stroke.Ink.ToArgb()), stroke.Width, false),
            HighlightBandsAnnotation bands =>
                new(unchecked((uint)bands.Ink.ToArgb()), null, bands.BandCount == 1),
            _ => null
        };

        internal bool RestyleHighlight(int index, Color ink, float? width, RectangleF? frame)
        {
            if (Current.Annotations[index] is StrokeAnnotation { IsHighlighter: true } stroke)
                return ReplaceAnnotation(index, stroke.WithStyle(ink, width ?? stroke.Width, stroke.Tip));
            if (Current.Annotations[index] is not HighlightBandsAnnotation bands) return false;
            var rectangles = new RectangleF[bands.BandCount];
            for (int i = 0; i < rectangles.Length; i++) rectangles[i] = frame ?? bands.GetBand(i);
            return ReplaceAnnotation(index, new HighlightBandsAnnotation(rectangles, ink));
        }

        internal int DuplicateOverlay(int index)
        {
            Annotation item = Current.Annotations[index];
            if (item is SourceTextMasksAnnotation)
                throw new ArgumentException("The source text background cannot be duplicated.");
            if (AnnotationCount >= MaximumEditableAnnotations)
                throw new InvalidOperationException("Remove an annotation before adding another copy.");
            if (item.ErasedAreas.Length > 0)
            {
                int remaining = MaximumStoredEraseAreas - item.ErasedAreas.Length;
                foreach (var existing in Current.Annotations)
                    if ((remaining -= existing.ErasedAreas.Length) < 0) throw EraseLimitReached();
            }

            // Prefer down and right, reversing direction at an image edge.
            // Keep even partially cropped duplicates at least as visible as the original.
            static float Offset(float start, float end, int size)
            {
                float after = Math.Max(0, size - end), before = Math.Max(0, start);
                return after >= 12 || after >= before ? Math.Min(12, after) : -Math.Min(12, before);
            }
            RectangleF bounds = item.Bounds;
            PointF delta = new(Offset(bounds.Left, bounds.Right, ImageSize.Width),
                Offset(bounds.Top, bounds.Bottom, ImageSize.Height));
            Add(item.TranslateVisible(delta));
            return AnnotationCount - 1;
        }

        internal int LayerDestination(int index, LayerOrder order)
        {
            if (!Enum.IsDefined(order)) throw new ArgumentOutOfRangeException(nameof(order));
            if (Current.Annotations[index] is SourceTextMasksAnnotation) return index;
            // Never move annotation ink behind an OCR restoration mask.
            int step = order is LayerOrder.Front or LayerOrder.Forward ? 1 : -1;
            int target = index;
            while (target + step >= 0 && target + step < AnnotationCount &&
                Current.Annotations[target + step] is not SourceTextMasksAnnotation)
            {
                target += step;
                if (order is LayerOrder.Forward or LayerOrder.Backward) break;
            }
            return target;
        }

        internal int ReorderOverlay(int index, LayerOrder order)
        {
            int destination = LayerDestination(index, order);
            if (destination == index) return index;
            var annotations = new List<Annotation>(Current.Annotations);
            var item = annotations[index];
            annotations.RemoveAt(index);
            annotations.Insert(destination, item);
            Current.Frame.AddReference();
            Commit(new DocumentState(Current.Frame, annotations, ++nextRevision));
            return destination;
        }
    }
}
