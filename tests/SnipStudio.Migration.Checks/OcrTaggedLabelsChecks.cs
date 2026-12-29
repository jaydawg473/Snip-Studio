using System.Drawing;
using System.Drawing.Text;
using SnipStudio;

internal static partial class Program
{
    private static void CheckTaggedLabels()
    {
        var recovered = ReadTag("Room #07");
        var line = recovered.Lines.Single();
        Check(recovered.Text == "Room #07" && recovered.RawText == "Room" &&
            line.Words.Select(w => w.Text).SequenceEqual(new[] { "Room", "#07" }) &&
            line.Words[0].Bounds.Right < line.Words[1].Bounds.Left &&
            line.Bounds.Right == line.Words[1].Bounds.Right,
            "A numbered tag omitted by native recognition becomes its own selectable word with the leading zero");
        Check(ReadTag("Room #15").Text == "Room #15" && ReadTag("Room #O7").Text == "Room" &&
            ReadTag("Room 015").Text == "Room" && ReadTag("Room #07", protect: true).Text == "Room" &&
            ReadTag("Room #07", damaged: true).Text == "Room",
            "Read the printed number and reject a letter, unmarked value, protected suffix or altered ink");
        Check(ReadTag("Boom #07").Text == "Room" && ReadTag("Room #").Text == "Room" &&
            ReadTag("Room #07", clipped: true).Text == "Room" && ReadTag("Room #0198").Text == "Room #0198",
            "Require the original label and complete tag, including any trailing digits inside the image");
        Check(ReadTag("Room #07", changeDigit: true).Text == "Room",
            "A one-level shade change in the digits cannot use the marker's ClearType edge tolerance");

        var agenda = ReadEntries(false);
        string[] expected = ["Today", "Week", "7:35 AM", "Call", "Online", "9:45 AM", "Workshop",
            "Lab", "2:20 PM", "Tour", "Gate"];
        Check(agenda.Lines.Select(l => l.Text).SequenceEqual(expected) &&
            agenda.Text == string.Join(Environment.NewLine, expected) && agenda.RawText != agenda.Text,
            "Keep header controls in place and pair a column of times with their headings and details");
        var unrelated = ReadEntries(true);
        Check(unrelated.Text == unrelated.RawText && unrelated.Lines[3].Text == "9:45 AM",
            "Leave unrelated columns alone when a detail breaks the common left margin");

        static TextLineRegion Region(string text, Rectangle bounds)
        {
            var row = new TextLineRegion { Text = text, Bounds = bounds };
            row.Words.Add(new TextWordRegion { Text = text, Bounds = bounds });
            return row;
        }

        static TextRecognitionResult ReadTag(string text, bool protect = false, bool damaged = false,
            bool clipped = false, bool changeDigit = false)
        {
            using var page = new Bitmap(clipped ? 64 : 160, 48);
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 12, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(Color.FromArgb(20, 60, 40)))
            using (var format = StringFormat.GenericTypographic)
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(228, 244, 235));
                g.DrawString(text, font, brush, 12, 12, format);
            }
            var result = new TextRecognitionResult { Available = true, RawText = "Room", Text = "Room" };
            result.Lines.Add(Region("Room", new Rectangle(13, 16, 30, 9)));
            if (protect) result.ProtectedGraphics.Add(new Rectangle(47, 16, 15, 9));
            if (damaged) page.SetPixel(50, 20, Color.Magenta);
            if (changeDigit)
            {
                var color = page.GetPixel(54, 20);
                page.SetPixel(54, 20, Color.FromArgb(color.R + 1, color.G, color.B));
            }
            OcrFontProof.FinishWindow(result, page, CancellationToken.None);
            return result;
        }

        static TextRecognitionResult ReadEntries(bool offset)
        {
            using var page = new Bitmap(280, 200);
            using (var draw = Graphics.FromImage(page)) draw.Clear(Color.White);
            var result = new TextRecognitionResult { Available = true };
            result.Lines.AddRange([
                Region("Today", new(10, 6, 40, 12)), Region("Week", new(200, 6, 36, 12)),
                Region("7:35 AM", new(10, 40, 50, 10)), Region("9:45 AM", new(10, 95, 50, 10)),
                Region("2:20 PM", new(10, 150, 50, 10)),
                Region("Call", new(90, 39, 25, 12)), Region("Online", new(90, 59, 40, 10)),
                Region("Workshop", new(90, 94, 66, 12)), Region("Lab", new(offset ? 112 : 90, 114, 25, 10)),
                Region("Tour", new(90, 149, 32, 12)), Region("Gate", new(90, 169, 30, 10))]);
            result.Text = result.RawText = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.FinishWindow(result, page, CancellationToken.None);
            return result;
        }
    }
}
