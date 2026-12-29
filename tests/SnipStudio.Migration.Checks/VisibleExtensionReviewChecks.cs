using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckVisibleExtensionReview()
    {
        using var original = new Bitmap(807, 180);
        using var extended = new Bitmap(807, 900);
        using (Graphics top = Graphics.FromImage(original)) top.Clear(Color.White);
        using (Graphics full = Graphics.FromImage(extended))
        {
            full.Clear(Color.MediumBlue);
            full.DrawImageUnscaled(original, Point.Empty);
        }

        Rectangle region = new(40, 80, 807, 180);
        foreach (var appearance in new[] { ScrollingReviewAppearance.Light, ScrollingReviewAppearance.Dark })
        {
            using var review = new ScrollingCaptureReview(original, [], 1, "Review the visible text.", true,
                appearance, region, extended);
            var include = (CheckBox)review.Controls.Find("IncludeVisibleText", true).Single();
            var summary = (Label)review.Controls.Find("CaptureDimensions", true).Single();
            var preview = (ScrollableControl)review.Controls.Find("CapturePreview", true).Single();
            var zoom = include.Parent!.Controls.OfType<Button>().Single(button => button.AccessibleDescription == "Current zoom");
            Check(!review.Visible && include.Checked && include.TabStop && zoom.Text == "Fit image" &&
                ReferenceEquals(review.SelectedImage, extended) && summary.Text.Contains("807 × 900 px"),
                "Review starts with the whole proposed extension in view and reports its actual size");
            // Exercise the real preview painter at a fixed viewport without showing the review window.
            preview.Dock = DockStyle.None;
            preview.Size = new Size(320, 300);
            Check(ShowsExtraRows(), "Fit image shows pixels below the original selection");
            include.Checked = false;
            Check(ReferenceEquals(review.SelectedImage, original) && summary.Text.Contains("807 × 180 px") &&
                !ShowsExtraRows(), "Clearing the checkbox restores the exact original image, dimensions and preview");
            include.Checked = true;
            Check(ReferenceEquals(review.SelectedImage, extended) && summary.Text.Contains("807 × 900 px") &&
                ShowsExtraRows(), "Rechecking the box restores the extension for preview and export");

            bool ShowsExtraRows()
            {
                using var rendered = new Bitmap(preview.Width, preview.Height);
                using var graphics = Graphics.FromImage(rendered);
                using var paint = new PaintEventArgs(graphics, preview.ClientRectangle);
                preview.GetType().GetMethod("OnPaint", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(preview, [paint]);
                return rendered.GetPixel(preview.Width / 2, preview.Height / 2).ToArgb() == Color.MediumBlue.ToArgb();
            }
        }
        using var standard = new ScrollingCaptureReview(original, [], 1, "No motion.", true,
            ScrollingReviewAppearance.Light, region);
        Check(standard.Controls.Find("IncludeVisibleText", true).Length == 0 &&
            ReferenceEquals(standard.SelectedImage, original) && original.GetPixel(0, 0).ToArgb() == Color.White.ToArgb() &&
            extended.GetPixel(0, 899).ToArgb() == Color.MediumBlue.ToArgb(),
            "No extension leaves normal review unchanged and disposing earlier reviews preserves both source images");
        completedGroups.Add("Hidden scrolling review toggles extra visible text, rendered pixels, dimensions and output");
    }
}
