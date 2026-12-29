#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;

namespace SnipStudio.WinUI.Backend
{
    public sealed partial class EditorSession
    {
        private const int MaximumTextCharacters = 16000;
        private const int MaximumRtfCharacters = 1024 * 1024;
        private static readonly IReadOnlyList<EmojiStickerSnapshot> emojiCatalog = CreateEmojiCatalog();

        public int AnnotationCount { get { VerifyAccess(); return document.AnnotationCount; } }
        public IReadOnlyList<EmojiStickerSnapshot> EmojiCatalog { get { VerifyAccess(); return emojiCatalog; } }

        /// <summary>
        /// Starts an independent draft of the current snip without its undo history
        /// or save destination. Edit and dispose the draft on the same UI thread.
        /// </summary>
        public EditorSession CreateAnnotationPreviewSession()
        {
            VerifyAccess();
            RequireImage();
            var draft = new EditorSession();
            try
            {
                draft.document.InitializeAnnotationPreview(document);
                return draft;
            }
            catch
            {
                draft.Dispose();
                throw;
            }
        }

        public int HitTest(ImagePoint point, float radius = 4)
        {
            VerifyAccess();
            RequireImage();
            ValidateRadius(radius);
            return document.HitTestAnnotation(ConvertPoint(point, nameof(point)), radius);
        }

        public AnnotationSnapshot? HitTestMovableAnnotation(ImagePoint point, float radius = 4)
        {
            VerifyAccess();
            RequireImage();
            ValidateRadius(radius);
            return GetAnnotation(document.HitTestMovableAnnotation(ConvertPoint(point, nameof(point)), radius));
        }

        public AnnotationSnapshot? HitTestAnnotationOutline(ImagePoint point, float radius)
        {
            VerifyAccess();
            RequireImage();
            ValidateRadius(radius);
            return GetAnnotation(document.HitTestAnnotationOutline(ConvertPoint(point, nameof(point)), radius));
        }

        public AnnotationSnapshot? HitTestTextInk(ImagePoint point, float radius = 3)
        {
            int topFrame = HitTest(point, radius);
            if (document.GetTextAnnotation(topFrame) is null) return null;

            PointF pixel = ConvertPoint(point, nameof(point));
            for (int index = topFrame; index >= 0; index--)
            {
                if (document.GetTextAnnotation(index) is not { } note || note.InkBounds.IsEmpty) continue;
                RectangleF ink = note.InkBounds;
                float tolerance = Math.Min(2, radius);
                ink.Inflate(tolerance, tolerance);
                if (ink.Contains(pixel)) return GetAnnotation(index);
            }
            return null;
        }

        public AnnotationSnapshot? GetAnnotation(int index)
        {
            VerifyAccess();
            if (!document.HasImage || index < 0 || index >= document.AnnotationCount) return null;
            ImageRectangle bounds = ToImageRectangle(document.GetAnnotationBounds(index));
            global::SnipStudio.TextAnnotationInfo? text = document.GetTextAnnotation(index);
            if (text != null)
                return new AnnotationSnapshot(index, document.Revision, AnnotationKind.Text, bounds,
                    new TextAnnotationSnapshot(text.Text, text.Rtf, text.FontFamily, (TextFontStyle)text.FontStyle,
                        ToImagePoint(text.Location), ToArgb(text.Color), text.FontSize, text.LayoutWidth,
                        text.MinimumHeight, ToImageRectangle(text.InkBounds))
                    {
                        EditorWidthLimits = text.SourceLineLayout.IsEmpty ? null : OcrSnapshot.FromRectangle(text.SourceLineLayout)
                    }, null, null) { Owner = this };
            global::SnipStudio.EmojiAnnotationInfo? emoji = document.GetEmojiAnnotation(index);
            if (emoji != null)
                return new AnnotationSnapshot(index, document.Revision, AnnotationKind.Emoji, bounds, null, null,
                    new EmojiAnnotationSnapshot(emoji.Key, emoji.Glyph, emoji.DisplayName,
                        ToImageRectangle(emoji.Frame), emoji.RotationDegrees)) { Owner = this };
            global::SnipStudio.EditorTool? shapeTool = document.GetShapeAnnotationTool(index);
            global::SnipStudio.ShapeStyle? style = document.GetShapeAnnotationStyle(index);
            if (shapeTool.HasValue && style != null)
            {
                PointF[] endpoints = document.GetShapeEndpoints(index);
                ImagePoint[] copiedEndpoints = new ImagePoint[endpoints.Length];
                for (int at = 0; at < endpoints.Length; at++) copiedEndpoints[at] = ToImagePoint(endpoints[at]);
                RectangleF geometry = document.GetClosedShapeBounds(index);
                if (endpoints.Length == 2)
                    geometry = RectangleF.FromLTRB(Math.Min(endpoints[0].X, endpoints[1].X), Math.Min(endpoints[0].Y, endpoints[1].Y),
                        Math.Max(endpoints[0].X, endpoints[1].X), Math.Max(endpoints[0].Y, endpoints[1].Y));
                return new AnnotationSnapshot(index, document.Revision, AnnotationKind.Shape, bounds, null,
                    new ShapeAnnotationSnapshot(FromLegacyShape(shapeTool.Value), style.FillEnabled ? ToArgb(style.FillColor) : null,
                        style.OutlineEnabled ? ToArgb(style.OutlineColor) : null, style.OutlineWidth,
                        style.FillOpacity, style.OutlineOpacity, ToImageRectangle(geometry), Array.AsReadOnly(copiedEndpoints))
                    { RotationDegrees = document.GetShapeRotation(index), OutlinePattern = style.OutlinePattern },
                    null) { Owner = this };
            }
            var stroke = document.GetPenStroke(index);
            return new AnnotationSnapshot(index, document.Revision, AnnotationKind.Ink, bounds, null, null, null)
            {
                Owner = this,
                Highlight = document.GetHighlightStyle(index),
                Pen = stroke is null ? null : new PenAnnotationSnapshot(ToArgb(stroke.Ink), stroke.Width, stroke.Tip)
            };
        }

        public IReadOnlyList<AnnotationSnapshot> GetAnnotations()
        {
            VerifyAccess();
            AnnotationSnapshot[] snapshots = new AnnotationSnapshot[document.AnnotationCount];
            for (int index = 0; index < snapshots.Length; index++) snapshots[index] = GetAnnotation(index)!;
            return Array.AsReadOnly(snapshots);
        }

        public bool IsAnnotationCurrent(AnnotationSnapshot snapshot)
        {
            VerifyAccess();
            ArgumentNullException.ThrowIfNull(snapshot);
            return ReferenceEquals(snapshot.Owner, this) && document.HasImage && snapshot.Revision == document.Revision && snapshot.Index >= 0 &&
                snapshot.Index < document.AnnotationCount;
        }

        public bool AddShape(AnnotationShape shape, ImagePoint start, ImagePoint end,
            uint outlineArgb, float width, uint? fillArgb = null,
            global::SnipStudio.ShapeOutlinePattern outlinePattern = global::SnipStudio.ShapeOutlinePattern.Solid,
            int outlineOpacity = 100)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateWidth(width);
            return document.AddShape(ToLegacyShape(shape), ConvertPoint(start, nameof(start)), ConvertPoint(end, nameof(end)),
                new global::SnipStudio.ShapeStyle(fillArgb.HasValue ? FromArgb(fillArgb.Value) : Color.Empty,
                    FromArgb(outlineArgb), width, 100, outlineOpacity, outlinePattern));
        }

        public bool UpdateShapeStyle(int index, uint? fillArgb, uint? outlineArgb, float outlineWidth,
            int fillOpacity = 100, int outlineOpacity = 100, global::SnipStudio.ShapeOutlinePattern? outlinePattern = null)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateWidth(outlineWidth);
            return document.UpdateShapeAnnotationStyle(index, new global::SnipStudio.ShapeStyle(
                fillArgb.HasValue ? FromArgb(fillArgb.Value) : Color.Empty,
                outlineArgb.HasValue ? FromArgb(outlineArgb.Value) : Color.Empty, outlineWidth, fillOpacity, outlineOpacity,
                outlinePattern ?? document.GetShapeAnnotationStyle(index)?.OutlinePattern ?? global::SnipStudio.ShapeOutlinePattern.Solid));
        }

        /// <summary>Replace one freehand pen style in a single undoable edit, retaining its original path.</summary>
        public bool UpdatePenStyle(AnnotationSnapshot selection, uint argb, float width, PenTip? tip = null)
        {
            RequireCurrentSelection(selection);
            var stroke = document.GetPenStroke(selection.Index)
                ?? throw new ArgumentException("Select a pen stroke to change its style.", nameof(selection));
            // Allow a legacy project's out-of-range width to survive a color-only edit.
            if (stroke.Width != width) ValidateWidth(width);
            if ((argb >> 24) == 0) throw new ArgumentOutOfRangeException(nameof(argb), "Choose a visible pen color.");
            if (tip.HasValue && !Enum.IsDefined(tip.Value)) throw new ArgumentOutOfRangeException(nameof(tip));
            PenTip nextTip = tip ?? stroke.Tip;
            if (stroke.Width == width && ToArgb(stroke.Ink) == argb && stroke.Tip == nextTip) return false;
            return document.ReplacePenStroke(selection.Index, stroke.WithStyle(FromArgb(argb), width, nextTip));
        }

        public bool UpdateShapeOutlineColor(AnnotationSnapshot selection, uint argb)
        {
            RequireCurrentSelection(selection);
            if (selection.Shape is not { } shape)
                throw new ArgumentException("Select a shape to change its outline color.", nameof(selection));
            return UpdateShapeStyle(selection.Index, shape.FillArgb, argb, shape.OutlineWidth,
                shape.FillOpacity, shape.OutlineOpacity, shape.OutlinePattern);
        }

        public bool UpdateShapeOutlineWidth(AnnotationSnapshot selection, float width)
        {
            RequireCurrentSelection(selection);
            if (selection.Shape is not { } shape)
                throw new ArgumentException("Select a shape to change its outline width.", nameof(selection));
            return UpdateShapeStyle(selection.Index, shape.FillArgb, shape.OutlineArgb, width,
                shape.FillOpacity, shape.OutlineOpacity, shape.OutlinePattern);
        }

        public bool UpdateShapeEndpoints(int index, ImagePoint start, ImagePoint end)
        {
            VerifyCanMutate();
            RequireImage();
            return document.ReplaceShapeEndpoints(index, ConvertPoint(start, nameof(start)), ConvertPoint(end, nameof(end)));
        }

        /// <summary>Edits line/arrow endpoints and styling in one Undo step.</summary>
        public bool UpdateShapeEndpoints(AnnotationSnapshot selection, ImagePoint start, ImagePoint end,
            ShapeStyleEdit? style = null)
        {
            RequireCurrentSelection(selection);
            if (selection.Shape is null || selection.Shape.Endpoints.Count != 2)
                throw new ArgumentException("Select a line or arrow before editing its endpoints.", nameof(selection));
            PointF first = start == selection.Shape.Endpoints[0] ? ToFinitePoint(start, nameof(start)) : ConvertPoint(start, nameof(start));
            PointF last = end == selection.Shape.Endpoints[1] ? ToFinitePoint(end, nameof(end)) : ConvertPoint(end, nameof(end));
            return document.ReplaceShapeEndpoints(selection.Index, first, last, style is null ? null : ConvertShapeStyle(style));
        }

        public bool MoveAnnotation(int index, ImagePoint delta)
        {
            VerifyCanMutate();
            RequireImage();
            return document.MoveAnnotation(index, ToFinitePoint(delta, nameof(delta)));
        }

        public bool MoveAnnotation(AnnotationSnapshot snapshot, ImagePoint delta)
        {
            RequireCurrentSelection(snapshot);
            return MoveAnnotation(snapshot.Index, delta);
        }

        /// <summary>Returns the exact constrained translation without changing the selected object or its history.</summary>
        public ImagePoint ConstrainAnnotationMove(AnnotationSnapshot snapshot, ImagePoint delta)
        {
            RequireCurrentSelection(snapshot);
            PointF allowed = document.ConstrainMove(snapshot.Index, ToFinitePoint(delta, nameof(delta)));
            return Math.Abs(allowed.X) < .0001f && Math.Abs(allowed.Y) < .0001f ? new ImagePoint(0, 0) : ToImagePoint(allowed);
        }

        public bool RemoveAnnotation(int index)
        {
            VerifyCanMutate();
            RequireImage();
            return document.RemoveAnnotation(index);
        }

        public bool RemoveAnnotation(AnnotationSnapshot snapshot)
        {
            RequireCurrentSelection(snapshot);
            return RemoveAnnotation(snapshot.Index);
        }

        public bool EraseAt(ImagePoint point, float radius)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateRadius(radius);
            return document.Erase(ConvertPoint(point, nameof(point)), radius);
        }

        /// <summary>Erases every touched overlay as a single Undo transaction. Source pixels are kept.</summary>
        public bool ErasePath(IReadOnlyList<ImagePoint> points, float radius) => ErasePath(points, radius, square: false);

        /// <summary>Radius is the circle radius or half the side of the axis-aligned square, in image pixels.</summary>
        public bool ErasePath(IReadOnlyList<ImagePoint> points, float radius, bool square) =>
            ErasePath(points, radius, square, partial: false);

        public bool ErasePath(IReadOnlyList<ImagePoint> points, float radius, bool square, bool partial)
        {
            VerifyCanMutate();
            RequireImage();
            ArgumentNullException.ThrowIfNull(points);
            ValidateRadius(radius);
            if (points.Count > MaximumStrokePoints)
                throw new ArgumentException("Finish this eraser gesture and start another to continue.", nameof(points));
            PointF[] copy = new PointF[points.Count];
            for (int index = 0; index < copy.Length; index++) copy[index] = ConvertPoint(points[index], nameof(points));
            return partial ? document.ErasePartsAlongPath(copy, radius, square) : document.EraseAnnotationsAlongPath(copy, radius, square);
        }

        public bool EraseAllAnnotations()
        {
            VerifyCanMutate();
            return document.EraseAllAnnotations();
        }

        public bool Crop(ImagePoint start, ImagePoint end)
        {
            VerifyCanMutate();
            RequireImage();
            Rectangle pixels = PixelRectangle(start, end);
            if (pixels.Width < 2 || pixels.Height < 2) throw new ArgumentException("Select an area at least 2 by 2 pixels.");
            long previous = document.Revision;
            document.Crop(pixels);
            return document.Revision != previous;
        }

        /// <summary>Fills only the reviewed source-pixel area; existing annotation objects remain editable.</summary>
        public bool RemoveArea(ImagePoint start, ImagePoint end, uint backgroundArgb)
        {
            VerifyCanMutate();
            RequireImage();
            Rectangle pixels = PixelRectangle(start, end);
            if (pixels.IsEmpty) return false;
            return document.EraseImageRegions(new[] { pixels }, FromArgb(backgroundArgb));
        }

        public bool AddEmoji(string key, ImagePoint start, ImagePoint end, float rotationDegrees = 0)
        {
            VerifyCanMutate();
            RequireImage();
            ArgumentNullException.ThrowIfNull(key);
            PointF first = ConvertPoint(start, nameof(start)), last = ConvertPoint(end, nameof(end));
            return document.AddEmoji(key, Between(first, last), rotationDegrees);
        }

        public bool PlaceEmoji(string key, ImagePoint center)
        {
            VerifyCanMutate();
            RequireImage();
            ArgumentNullException.ThrowIfNull(key);
            PointF point = ConvertPoint(center, nameof(center));
            float aspect = global::SnipStudio.EmojiArtwork.GetAspectRatio(key);
            float width = 96 * Math.Min(1, aspect);
            float height = 96 / Math.Max(1, aspect);
            float scale = Math.Min(1, Math.Min(ImageWidth / width, ImageHeight / height));
            width = Math.Clamp(width * scale, 1, ImageWidth);
            height = Math.Clamp(height * scale, 1, ImageHeight);
            return document.AddEmoji(key, new RectangleF(
                Math.Clamp(point.X - width / 2, 0, ImageWidth - width),
                Math.Clamp(point.Y - height / 2, 0, ImageHeight - height), width, height));
        }

        public bool ResizeAnnotation(int index, ImageRectangle bounds)
        {
            VerifyCanMutate();
            RequireImage();
            AnnotationSnapshot? original = GetAnnotation(index);
            if (original is null) return false;
            if (bounds == ObjectFrame(original)) return false;
            if (original.Highlight is { IsBlock: true }) return ResizeHighlightBlock(original, bounds);
            RectangleF frame = ConvertFrame(bounds, nameof(bounds), original);
            global::SnipStudio.TextAnnotationInfo? text = document.GetTextAnnotation(index);
            if (text != null)
                return document.UpdateTextAnnotationBounds(index, frame.Location, text.FontSize, frame.Width, frame.Height);
            global::SnipStudio.EmojiAnnotationInfo? emoji = document.GetEmojiAnnotation(index);
            if (emoji != null) return document.UpdateEmojiAnnotationBounds(index, frame, emoji.RotationDegrees);
            global::SnipStudio.EditorTool? shape = document.GetShapeAnnotationTool(index);
            if (shape == global::SnipStudio.EditorTool.Rectangle || shape == global::SnipStudio.EditorTool.Ellipse)
                return document.UpdateClosedShapeBounds(index, frame);
            PointF[] endpoints = document.GetShapeEndpoints(index);
            if (endpoints.Length != 2) return false;
            float minimumX = Math.Min(endpoints[0].X, endpoints[1].X), minimumY = Math.Min(endpoints[0].Y, endpoints[1].Y);
            float spanX = Math.Abs(endpoints[0].X - endpoints[1].X), spanY = Math.Abs(endpoints[0].Y - endpoints[1].Y);
            PointF Scale(PointF point) => new(frame.Left + (spanX == 0 ? .5f : (point.X - minimumX) / spanX) * frame.Width,
                frame.Top + (spanY == 0 ? .5f : (point.Y - minimumY) / spanY) * frame.Height);
            return document.ReplaceShapeEndpoints(index, Scale(endpoints[0]), Scale(endpoints[1]));
        }

        /// <summary>Applies an object-properties dialog in one revision and one Undo step.</summary>
        public bool UpdateAnnotationProperties(AnnotationSnapshot selection, ImageRectangle bounds,
            ShapeStyleEdit? style = null, float? rotationDegrees = null)
        {
            RequireCurrentSelection(selection);
            RectangleF frame = ConvertFrame(bounds, nameof(bounds), selection);
            global::SnipStudio.ShapeStyle? convertedStyle = null;
            if (style != null)
            {
                if (selection.Kind != AnnotationKind.Shape)
                    throw new ArgumentException("Shape styling applies to shape objects only.", nameof(style));
                convertedStyle = ConvertShapeStyle(style);
            }
            if (rotationDegrees.HasValue && (!float.IsFinite(rotationDegrees.Value) || selection.Kind is not (AnnotationKind.Shape or AnnotationKind.Emoji)))
                throw new ArgumentException("Choose a finite rotation angle for a shape or sticker.", nameof(rotationDegrees));
            if (bounds == ObjectFrame(selection) && style is null && rotationDegrees is null) return false;
            if (selection.Highlight is { IsBlock: true }) return ResizeHighlightBlock(selection, bounds);
            return document.UpdateAdapterAnnotationProperties(selection.Index, frame, convertedStyle, rotationDegrees);
        }

        /// <summary>Sets a shape or sticker to the given clockwise angle around its center.</summary>
        public bool RotateAnnotation(int index, float rotationDegrees)
        {
            VerifyCanMutate();
            RequireImage();
            if (!float.IsFinite(rotationDegrees)) throw new ArgumentOutOfRangeException(nameof(rotationDegrees));
            AnnotationSnapshot? selection = GetAnnotation(index);
            return selection != null && RotateAnnotation(selection, rotationDegrees);
        }

        public bool RotateAnnotation(AnnotationSnapshot selection, float rotationDegrees)
        {
            RequireCurrentSelection(selection);
            if (!float.IsFinite(rotationDegrees)) throw new ArgumentOutOfRangeException(nameof(rotationDegrees));
            return document.RotateAdapterAnnotation(selection.Index, rotationDegrees);
        }

        public int AddText(string text, ImagePoint location, uint argb, float fontSize,
            float layoutWidth = 0, string? rtf = null, float minimumHeight = 0)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateText(text, fontSize, layoutWidth, minimumHeight, rtf);
            PointF point = ConvertPoint(location, nameof(location));
            int previousCount = document.AnnotationCount;
            if (rtf is null) document.AddText(text, point, FromArgb(argb), fontSize, layoutWidth, minimumHeight);
            else document.AddRichText(text, rtf, point, FromArgb(argb), fontSize, layoutWidth, minimumHeight);
            return document.AnnotationCount > previousCount ? previousCount : -1;
        }

        /// <summary>RTF, when supplied, is authoritative for character styling and must match text exactly.</summary>
        public bool UpdateText(int index, string text, uint argb, float fontSize, float layoutWidth,
            string? rtf = null, float minimumHeight = 0) =>
            UpdateText(index, text, argb, fontSize, layoutWidth, rtf, minimumHeight, null);

        public bool UpdateText(int index, string text, uint argb, float fontSize, float layoutWidth,
            string? rtf, float minimumHeight, ImagePoint? location)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateText(text, fontSize, layoutWidth, minimumHeight, rtf);
            if (rtf is not null)
                return location is ImagePoint moved
                    ? document.UpdateRichTextAnnotation(index, text, rtf, FromArgb(argb), fontSize, layoutWidth,
                        minimumHeight, ToFinitePoint(moved, nameof(location)))
                    : document.UpdateRichTextAnnotation(index, text, rtf, FromArgb(argb), fontSize, layoutWidth, minimumHeight);
            // Retain original RTF runs when content is unchanged and keep its
            // first source family/style when plain content is edited. Frame
            // height participates in this same commit rather than being lost.
            PointF? plainLocation = location is ImagePoint target ? ToFinitePoint(target, nameof(location)) : null;
            return document.UpdateAdapterPlainText(index, text, FromArgb(argb), fontSize, layoutWidth, minimumHeight, plainLocation);
        }

        public bool UpdateTextFontSize(int index, float fontSize)
        {
            VerifyCanMutate();
            RequireImage();
            ValidateFontSize(fontSize);
            return document.UpdateTextAnnotationFontSize(index, fontSize);
        }

        public bool UpdateTextColor(int index, uint argb)
        {
            VerifyCanMutate();
            RequireImage();
            return document.UpdateTextAnnotationColor(index, FromArgb(argb));
        }

        public bool RemoveTextRange(int index, int start, int length)
        {
            VerifyCanMutate();
            RequireImage();
            return document.RemoveTextAnnotationRange(index, start, length);
        }

        public string CreateTextRtf(string text, string family, float fontSize, TextFontStyle style, uint argb)
        {
            VerifyAccess();
            ValidateText(text, fontSize, 0, 0, null);
            if (string.IsNullOrWhiteSpace(family) || family.Length > 256)
                throw new ArgumentException("Choose a font family of at most 256 characters.", nameof(family));
            if ((style & ~(TextFontStyle.Bold | TextFontStyle.Italic | TextFontStyle.Underline | TextFontStyle.Strikeout)) != 0)
                throw new ArgumentOutOfRangeException(nameof(style));
            return global::SnipStudio.RichTextLayout.CreatePlainRtf(text, family, fontSize, (FontStyle)style, FromArgb(argb));
        }

        private void RequireCurrentSelection(AnnotationSnapshot snapshot)
        {
            VerifyCanMutate();
            ArgumentNullException.ThrowIfNull(snapshot);
            if (!IsAnnotationCurrent(snapshot))
                throw new InvalidOperationException("This selection belongs to an earlier image revision. Select the object again.");
        }

        private Rectangle PixelRectangle(ImagePoint start, ImagePoint end)
        {
            PointF first = ConvertPoint(start, nameof(start)), last = ConvertPoint(end, nameof(end));
            return Rectangle.FromLTRB((int)Math.Floor(Math.Min(first.X, last.X)), (int)Math.Floor(Math.Min(first.Y, last.Y)),
                (int)Math.Ceiling(Math.Max(first.X, last.X)), (int)Math.Ceiling(Math.Max(first.Y, last.Y)));
        }

        private RectangleF ConvertFrame(ImageRectangle bounds, string name, AnnotationSnapshot? original = null)
        {
            bool line = original?.Shape?.Shape is AnnotationShape.Line or AnnotationShape.Arrow;
            if (!double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
                (line ? bounds.Width < 0 || bounds.Height < 0 || Math.Max(bounds.Width, bounds.Height) < 1 : bounds.Width < 1 || bounds.Height < 1))
                throw new ArgumentOutOfRangeException(name, line ? "A line must span at least one image pixel." : "Choose a frame at least one pixel wide and high.");
            // Cropping keeps immutable objects, including geometry extending
            // outside the new frame. A no-op properties change or style-only
            // edit must retain those exact coordinates rather than clamp them.
            bool unchanged = original != null && bounds == ObjectFrame(original);
            bool rotated = original?.Shape is { Shape: AnnotationShape.Rectangle or AnnotationShape.Ellipse, RotationDegrees: not 0 };
            if (rotated && !unchanged && (bounds.Width > MaximumImageDimension || bounds.Height > MaximumImageDimension ||
                Math.Abs(bounds.Left) > MaximumImageDimension * 2 || Math.Abs(bounds.Top) > MaximumImageDimension * 2))
                throw new ArgumentOutOfRangeException(name, "Keep the resized shape near the image.");
            PointF first = unchanged || rotated ? ToFinitePoint(new ImagePoint(bounds.Left, bounds.Top), name) : ConvertPoint(new ImagePoint(bounds.Left, bounds.Top), name);
            PointF last = unchanged || rotated ? ToFinitePoint(new ImagePoint(bounds.Right, bounds.Bottom), name) : ConvertPoint(new ImagePoint(bounds.Right, bounds.Bottom), name);
            return RectangleF.FromLTRB(first.X, first.Y, last.X, last.Y);
        }

        private static ImageRectangle ObjectFrame(AnnotationSnapshot snapshot)
        {
            if (snapshot.Shape != null) return snapshot.Shape.GeometryBounds;
            if (snapshot.Emoji != null) return snapshot.Emoji.Frame;
            if (snapshot.Text != null)
                return new ImageRectangle(snapshot.Text.Location.X, snapshot.Text.Location.Y,
                    snapshot.Text.LayoutWidth > 0 ? snapshot.Text.LayoutWidth : snapshot.Bounds.Width,
                    snapshot.Text.MinimumHeight > 0 ? snapshot.Text.MinimumHeight : snapshot.Bounds.Height);
            return snapshot.Bounds;
        }

        private static void ValidateText(string text, float fontSize, float width, float height, string? rtf)
        {
            ArgumentNullException.ThrowIfNull(text);
            if (text.Length > MaximumTextCharacters)
                throw new ArgumentException("Use at most 16,000 characters in one text note.", nameof(text));
            if (rtf != null && rtf.Length > MaximumRtfCharacters)
                throw new ArgumentException("This formatted text is too large for one text note.", nameof(rtf));
            ValidateFontSize(fontSize);
            if (!float.IsFinite(width) || width < 0 || width > MaximumImageDimension)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (!float.IsFinite(height) || height < 0 || height > MaximumImageDimension)
                throw new ArgumentOutOfRangeException(nameof(height));
        }

        private static void ValidateFontSize(float fontSize)
        {
            if (!float.IsFinite(fontSize) || fontSize < 1 || fontSize > 1024)
                throw new ArgumentOutOfRangeException(nameof(fontSize), "Choose a font size from 1 to 1,024 image pixels.");
        }

        private static void ValidateRadius(float radius)
        {
            if (!float.IsFinite(radius) || radius <= 0 || radius > 1024)
                throw new ArgumentOutOfRangeException(nameof(radius), "Choose a radius greater than zero and at most 1,024 image pixels.");
        }

        private static global::SnipStudio.ShapeStyle ConvertShapeStyle(ShapeStyleEdit style)
        {
            ValidateWidth(style.OutlineWidth);
            return new global::SnipStudio.ShapeStyle(style.FillArgb.HasValue ? FromArgb(style.FillArgb.Value) : Color.Empty,
                style.OutlineArgb.HasValue ? FromArgb(style.OutlineArgb.Value) : Color.Empty,
                style.OutlineWidth, style.FillOpacity, style.OutlineOpacity, style.OutlinePattern);
        }

        private static PointF ToFinitePoint(ImagePoint value, string name)
        {
            if (!double.IsFinite(value.X) || !double.IsFinite(value.Y) || value.X < -float.MaxValue || value.X > float.MaxValue ||
                value.Y < -float.MaxValue || value.Y > float.MaxValue)
                throw new ArgumentOutOfRangeException(name);
            return new PointF((float)value.X, (float)value.Y);
        }

        private static RectangleF Between(PointF first, PointF last) => RectangleF.FromLTRB(
            Math.Min(first.X, last.X), Math.Min(first.Y, last.Y), Math.Max(first.X, last.X), Math.Max(first.Y, last.Y));
        private static Color FromArgb(uint argb) => Color.FromArgb(unchecked((int)argb));
        private static uint ToArgb(Color color) => unchecked((uint)color.ToArgb());
        private static ImagePoint ToImagePoint(PointF point) => new(point.X, point.Y);
        private static ImageRectangle ToImageRectangle(RectangleF bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        private static global::SnipStudio.EditorTool ToLegacyShape(AnnotationShape shape) => shape switch
        {
            AnnotationShape.Line => global::SnipStudio.EditorTool.Line,
            AnnotationShape.Arrow => global::SnipStudio.EditorTool.Arrow,
            AnnotationShape.Rectangle => global::SnipStudio.EditorTool.Rectangle,
            AnnotationShape.Ellipse => global::SnipStudio.EditorTool.Ellipse,
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        private static AnnotationShape FromLegacyShape(global::SnipStudio.EditorTool shape) => shape switch
        {
            global::SnipStudio.EditorTool.Line => AnnotationShape.Line,
            global::SnipStudio.EditorTool.Arrow => AnnotationShape.Arrow,
            global::SnipStudio.EditorTool.Rectangle => AnnotationShape.Rectangle,
            global::SnipStudio.EditorTool.Ellipse => AnnotationShape.Ellipse,
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        private static IReadOnlyList<EmojiStickerSnapshot> CreateEmojiCatalog()
        {
            var definitions = global::SnipStudio.EmojiArtwork.Catalog;
            EmojiStickerSnapshot[] snapshots = new EmojiStickerSnapshot[definitions.Count];
            for (int index = 0; index < snapshots.Length; index++)
            {
                var definition = definitions[index];
                snapshots[index] = new EmojiStickerSnapshot(definition.Key, definition.Glyph, definition.DisplayName);
            }
            return Array.AsReadOnly(snapshots);
        }
    }
}

namespace SnipStudio
{
    // The adapter uses the same immutable annotation transactions as existing edits.
    public sealed partial class EditorDocument
    {
        internal StrokeAnnotation? GetPenStroke(int index) =>
            Current.Annotations[index] is StrokeAnnotation { IsHighlighter: false } stroke ? stroke : null;

        internal bool ReplacePenStroke(int index, StrokeAnnotation replacement) =>
            ReplaceAnnotation(index, replacement);

        internal void InitializeAnnotationPreview(EditorDocument source)
        {
            ThrowIfDisposed();
            source.RequireImage();
            if (HasImage) throw new InvalidOperationException("A preview requires a fresh document.");

            // History frames and annotation objects are immutable. Both sessions
            // run on the same STA, so they can use the normal frame reference count.
            var original = source.Current;
            var initial = new DocumentState(original.Frame, new List<Annotation>(original.Annotations), nextRevision + 1);
            states.EnsureCapacity(1);
            initial.Frame.AddReference();
            states.Add(initial);
            position = 0;
            nextRevision = savedRevision = initial.Revision;
        }

        internal bool UpdateAdapterPlainText(int index, string text, Color color, float fontSize, float width,
            float minimumHeight, PointF? location = null)
        {
            RequireImage();
            TextAnnotation original = GetTextAnnotationObject(index);
            if (original == null) return false;
            if (string.IsNullOrEmpty(text)) return RemoveAnnotation(index);
            string rtf;
            if (text == original.Text)
            {
                rtf = original.Rtf;
                if (fontSize != original.FontSize) rtf = RichTextLayout.SetFontSize(rtf, fontSize);
                if (color.ToArgb() != original.Color.ToArgb()) rtf = RichTextLayout.SetColor(rtf, color);
            }
            else rtf = RichTextLayout.CreatePlainRtf(text, original.FontFamily, fontSize, original.FontStyle, color);
            return UpdateRichTextAnnotation(index, text, rtf, color, fontSize, width, minimumHeight, location ?? original.Location);
        }

        internal bool UpdateAdapterAnnotationProperties(int index, RectangleF frame, ShapeStyle? style, float? rotationDegrees)
        {
            RequireImage();
            Annotation? replacement;
            TextAnnotation text = GetTextAnnotationObject(index);
            if (text != null)
            {
                float width = NormalizeTextWidth(frame.Width), height = NormalizeTextWidth(frame.Height);
                if (text.Location == frame.Location && text.LayoutWidth == width && text.MinimumHeight == height) return false;
                replacement = text.WithGeometry(frame.Location, text.FontSize, width, height);
            }
            else
            {
                EmojiAnnotation emoji = GetEmojiAnnotationObject(index);
                if (emoji != null)
                {
                    float rotation = rotationDegrees.HasValue ? NormalizeEmojiRotation(rotationDegrees.Value) : emoji.RotationDegrees;
                    if (SameRotation(rotation, emoji.RotationDegrees)) rotation = emoji.RotationDegrees;
                    if (emoji.Frame == frame && emoji.RotationDegrees == rotation) return false;
                    replacement = CreateEmojiAnnotationPreview(index, frame, rotation);
                }
                else
                {
                    EditorTool? tool = GetShapeAnnotationTool(index);
                    if (!tool.HasValue) return false;
                    ShapeStyle originalStyle = GetShapeAnnotationStyle(index);
                    ShapeStyle nextStyle = style ?? originalStyle;
                    if (tool == EditorTool.Rectangle || tool == EditorTool.Ellipse)
                        return UpdateClosedShape(index, frame, nextStyle, rotationDegrees);
                    else
                    {
                        PointF[] old = GetShapeEndpoints(index);
                        if (old.Length != 2) return false;
                        float left = Math.Min(old[0].X, old[1].X), top = Math.Min(old[0].Y, old[1].Y);
                        float spanX = Math.Abs(old[0].X - old[1].X), spanY = Math.Abs(old[0].Y - old[1].Y);
                        PointF Scale(PointF point) => new PointF(frame.Left + (spanX == 0 ? .5f : (point.X - left) / spanX) * frame.Width,
                            frame.Top + (spanY == 0 ? .5f : (point.Y - top) / spanY) * frame.Height);
                        PointF first = Scale(old[0]), last = Scale(old[1]);
                        if (rotationDegrees.HasValue)
                            RotateEndpoints(ref first, ref last, rotationDegrees.Value);
                        if (first == old[0] && last == old[1] && originalStyle.SameAs(nextStyle)) return false;
                        replacement = CreateAdapterEndpointAnnotation(tool.Value, first, last, nextStyle);
                    }
                }
            }
            return replacement != null && ReplaceAnnotation(index, replacement);
        }

        internal bool RotateAdapterAnnotation(int index, float rotationDegrees)
        {
            RequireImage();
            ClosedShapeAnnotation closed = GetClosedShape(index);
            if (closed != null)
                return UpdateClosedShape(index, closed.GeometryBounds, null, rotationDegrees);

            EmojiAnnotation emoji = GetEmojiAnnotationObject(index);
            if (emoji != null)
            {
                float angle = NormalizeEmojiRotation(rotationDegrees);
                return !SameRotation(angle, emoji.RotationDegrees) && UpdateEmojiAnnotationBounds(index, emoji.Frame, angle);
            }

            PointF[] endpoints = GetShapeEndpoints(index);
            if (endpoints.Length != 2) return false;
            PointF first = endpoints[0], last = endpoints[1];
            if (!RotateEndpoints(ref first, ref last, rotationDegrees)) return false;
            ShapeStyle style = GetShapeAnnotationStyle(index);
            // Keep the rotated vector and its midpoint even when the image
            // clips an endpoint. Reconstructing from new bounds reverses some arrows.
            Annotation replacement = GetShapeAnnotationTool(index) == EditorTool.Arrow
                ? new ArrowAnnotation(first, last, style) : new LineAnnotation(first, last, style);
            return ReplaceAnnotation(index, replacement);
        }

        private static bool RotateEndpoints(ref PointF first, ref PointF last, float degrees)
        {
            float delta = NormalizeEmojiRotation(NormalizeEmojiRotation(degrees) - GetEndpointRotation(first, last));
            if (SameRotation(delta, 0)) return false;
            float cardinal = (float)Math.Round(delta / 90.0) * 90;
            if (SameRotation(cardinal, delta)) delta = NormalizeEmojiRotation(cardinal);
            RotationComponents(delta, out double cosine, out double sine);
            double centerX = ((double)first.X + last.X) / 2, centerY = ((double)first.Y + last.Y) / 2;
            double x = ((double)last.X - first.X) / 2, y = ((double)last.Y - first.Y) / 2;
            double horizontal = x * cosine - y * sine, vertical = x * sine + y * cosine;
            PointF nextFirst = new((float)(centerX - horizontal), (float)(centerY - vertical));
            PointF nextLast = new((float)(centerX + horizontal), (float)(centerY + vertical));
            if (nextFirst == first && nextLast == last) return false;
            first = nextFirst;
            last = nextLast;
            return true;
        }

        internal bool ReplaceShapeEndpoints(int index, PointF start, PointF end, ShapeStyle? style = null)
        {
            RequireImage();
            ValidatePoint(start); ValidatePoint(end);
            PointF[] old = GetShapeEndpoints(index);
            EditorTool? tool = GetShapeAnnotationTool(index);
            if (old.Length != 2 || !tool.HasValue) return false;
            ShapeStyle oldStyle = GetShapeAnnotationStyle(index), nextStyle = style ?? oldStyle;
            if (old[0] == start && old[1] == end && oldStyle.SameAs(nextStyle)) return false;
            Annotation? replacement = CreateAdapterEndpointAnnotation(tool.Value, start, end, nextStyle);
            return replacement != null && ReplaceAnnotation(index, replacement);
        }

        private static Annotation? CreateAdapterEndpointAnnotation(EditorTool tool, PointF start, PointF end, ShapeStyle style)
        {
            if (DistanceSquared(start, end) < 1) return null;
            // Editing an existing object's explicit None/transparent styling
            // keeps the same object/history semantics as UpdateShapeStyle.
            return tool == EditorTool.Arrow ? new ArrowAnnotation(start, end, style) :
                tool == EditorTool.Line ? new LineAnnotation(start, end, style) : null;
        }

        // Test square edges, including the corners beyond a round brush of the
        // same size. Cache shape boundaries once per gesture, never per sample.
        private static PointF[]? SquareEraserBoundary(Annotation item)
        {
            if (item is ArrowAnnotation arrow)
            {
                double dx = arrow.End.X - arrow.Start.X, dy = arrow.End.Y - arrow.Start.Y;
                double length = Math.Sqrt(dx * dx + dy * dy);
                if (length == 0) return null;
                double depth = Math.Min(length, arrow.Width * 5) / length;
                double half = arrow.Width * 2 / length;
                double x = arrow.End.X - depth * dx, y = arrow.End.Y - depth * dy;
                return [arrow.End, new PointF((float)(x - half * dy), (float)(y + half * dx)),
                    new PointF((float)(x + half * dy), (float)(y - half * dx))];
            }
            RectangleF frame;
            float angle;
            if (item is ClosedShapeAnnotation shape) { frame = shape.GeometryBounds; angle = shape.RotationDegrees; }
            else if (item is EmojiAnnotation emoji) { frame = emoji.Frame; angle = emoji.RotationDegrees; }
            else return null;
            RotationComponents(angle, out double cos, out double sin);
            double a = frame.Width / 2d, b = frame.Height / 2d;
            PointF Rotate(double x, double y) => new((float)(frame.X + a + x * cos - y * sin),
                (float)(frame.Y + b + x * sin + y * cos));
            if (item is not EllipseAnnotation)
                return [Rotate(-a, -b), Rotate(a, -b), Rotate(a, b), Rotate(-a, b)];

            // Bound chord error by 1/16 image pixel for ordinary image sizes.
            int count = Math.Clamp((int)Math.Ceiling(Math.PI * Math.Sqrt(8 * Math.Max(a, b))), 24, 2048);
            var edge = new PointF[count];
            for (int i = 0; i < count; ++i)
            {
                double t = i * (2 * Math.PI / count);
                edge[i] = Rotate(a * Math.Cos(t), b * Math.Sin(t));
            }
            return edge;
        }

        private static bool SquareTouchesSegment(PointF p, float r, PointF a, PointF b, float thickness)
        {
            float left = p.X - r, right = p.X + r, top = p.Y - r, bottom = p.Y + r;
            float gapX = Math.Max(Math.Min(a.X, b.X) - right, left - Math.Max(a.X, b.X));
            float gapY = Math.Max(Math.Min(a.Y, b.Y) - bottom, top - Math.Max(a.Y, b.Y));
            if (gapX > thickness || gapY > thickness) return false;
            // Separating axes for the centerline are the two square axes and
            // the segment normal. Rounded strokes also reach past that line.
            double dx = b.X - a.X, dy = b.Y - a.Y;
            if (gapX <= 0 && gapY <= 0 &&
                Math.Abs(dx * (p.Y - a.Y) - dy * (p.X - a.X)) <= r * (Math.Abs(dx) + Math.Abs(dy))) return true;
            if (thickness <= 0) return false;
            bool CapTouches(PointF q)
            {
                float x = Math.Max(0, Math.Abs(q.X - p.X) - r), y = Math.Max(0, Math.Abs(q.Y - p.Y) - r);
                return x * x + y * y <= thickness * thickness;
            }
            return CapTouches(a) || CapTouches(b) ||
                DistanceToSegment(new PointF(left, top), a, b) <= thickness ||
                DistanceToSegment(new PointF(right, top), a, b) <= thickness ||
                DistanceToSegment(new PointF(right, bottom), a, b) <= thickness ||
                DistanceToSegment(new PointF(left, bottom), a, b) <= thickness;
        }

        private static bool SquareTouches(Annotation item, PointF[]? edge, PointF p, float r)
        {
            float thickness = 0;
            switch (item)
            {
                case StrokeAnnotation stroke:
                    if (stroke.Tip != global::SnipStudio.WinUI.Backend.PenTip.Round) return stroke.SquareTouches(p, r);
                    for (int i = 0; i < stroke.PointCount; ++i)
                        if (SquareTouchesSegment(p, r, stroke.GetPoint(Math.Max(0, i - 1)), stroke.GetPoint(i), stroke.Width / 2)) return true;
                    return false;
                case LineAnnotation line:
                    return line.Style.VisibleOutline && SquareTouchesSegment(p, r, line.Start, line.End, line.Style.OutlineWidth / 2);
                case ArrowAnnotation arrow:
                    if (!arrow.Style.VisibleOutline) return false;
                    if (arrow.HitTestOutline(p, 0) || SquareTouchesSegment(p, r, arrow.Start, arrow.End, arrow.Width / 2)) return true;
                    break;
                case ClosedShapeAnnotation shape:
                    if (shape.Style.VisibleFill && shape.ContainsInterior(p)) return true;
                    if (!shape.Style.VisibleOutline && !shape.Style.VisibleFill) return false;
                    if (shape.Style.VisibleOutline) thickness = shape.Style.OutlineWidth / 2;
                    break;
                case EmojiAnnotation emoji:
                    if (emoji.HitTest(p, 0)) return true;
                    break;
                default:
                    // Text and highlight bands already expand axis-aligned
                    // rectangles by the radius. Source masks stay protected.
                    return item.HitTest(p, r);
            }
            if (edge is null) return false;
            PointF previous = edge[^1];
            foreach (PointF point in edge)
            {
                if (SquareTouchesSegment(p, r, previous, point, thickness)) return true;
                previous = point;
            }
            return false;
        }

        internal bool EraseAnnotationsAlongPath(PointF[] points, float radius, bool square)
        {
            RequireImage();
            if (points.Length == 0 || AnnotationCount == 0) return false;
            // A continuous pointer segment needs sampling even when native
            // pointer events are sparse. Validate the entire work budget before
            // changing any history, so an oversized gesture remains reversible.
            const int maximumSamples = 200000;
            double spacing = Math.Max(.5, Math.Min(4, radius * .5));
            int[] steps = new int[points.Length];
            long sampleCount = 1;
            for (int index = 1; index < points.Length; index++)
            {
                double dx = points[index].X - points[index - 1].X, dy = points[index].Y - points[index - 1].Y;
                double needed = Math.Ceiling(Math.Sqrt(dx * dx + dy * dy) / spacing);
                if (needed > maximumSamples || (sampleCount += Math.Max(1, (long)needed)) > maximumSamples)
                    throw new ArgumentException("This eraser gesture is too long. Finish it and use shorter strokes.", nameof(points));
                steps[index] = Math.Max(1, (int)needed);
            }
            List<Annotation> remaining = new List<Annotation>(Current.Annotations.Count);
            Dictionary<int, List<(int Left, int Right)>>? rows = null;
            Rectangle sweep = Rectangle.Empty;
            long pixelBudget = 64_000_000;
            foreach (Annotation annotation in Current.Annotations)
            {
                if (annotation.ErasedAreas.Length != 0)
                {
                    rows ??= BuildEraseRows(points, radius, square, out sweep);
                    if (!TouchesRemainingInk(annotation, rows, sweep, ref pixelBudget)) remaining.Add(annotation);
                    continue;
                }
                var bounds = annotation.Bounds;
                bounds.Inflate(radius, radius);
                PointF[]? edge = square ? SquareEraserBoundary(annotation) : null;
                bool Touches(PointF point)
                {
                    if (!square) return annotation.HitTest(point, radius);
                    return point.X >= bounds.Left && point.X <= bounds.Right && point.Y >= bounds.Top && point.Y <= bounds.Bottom &&
                        SquareTouches(annotation, edge, point, radius);
                }
                bool touched = Touches(points[0]);
                for (int index = 1; index < points.Length && !touched; index++)
                {
                    PointF first = points[index - 1], last = points[index];
                    RectangleF swept = RectangleF.FromLTRB(Math.Min(first.X, last.X) - radius, Math.Min(first.Y, last.Y) - radius,
                        Math.Max(first.X, last.X) + radius, Math.Max(first.Y, last.Y) + radius);
                    if (!swept.IntersectsWith(annotation.Bounds)) continue;
                    for (int step = 1; step <= steps[index] && !touched; step++)
                    {
                        float amount = step / (float)steps[index];
                        touched = Touches(new PointF(first.X + (last.X - first.X) * amount,
                            first.Y + (last.Y - first.Y) * amount));
                    }
                }
                if (!touched) remaining.Add(annotation);
            }
            if (remaining.Count == AnnotationCount) return false;
            Current.Frame.AddReference();
            Commit(new DocumentState(Current.Frame, remaining, ++nextRevision));
            return true;
        }
    }
}
