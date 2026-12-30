using System.Drawing;
using SnipStudio;

internal static partial class Program
{
    private static void CheckCardOrder()
    {
        using var agenda = new Bitmap(340, 176);
        using (var g = Graphics.FromImage(agenda))
        {
            g.Clear(Color.WhiteSmoke);
            g.FillRectangle(Brushes.Green, 83, 26, 3, 50);
            g.FillRectangle(Brushes.Orange, 83, 91, 3, 67);
        }
        TextLineRegion[] cards =
        [
            Line("Schedule", 18, 4, 94),
            Line("09:05", 17, 31, 46), Line("13:20", 18, 96, 48),
            Line("Visit", 103, 30, 59), Line("West", 104, 56, 39),
            Line("Visit", 103, 95, 59), Line("East", 103, 119, 39), Line("Annex", 104, 141, 54)
        ];
        TextLineRegion[] across = [cards[0], cards[1], cards[3], cards[4], cards[2], cards[5], cards[6], cards[7]];
        Verify(agenda, cards, across, "Independent card stripes group repeated event titles with all their details");
        Verify(agenda, across, across, "Reading an ordered agenda again keeps its order");
        Verify(agenda, cards, cards, "Code keeps provider column order", code: true);
        cards[3].RecognitionClipBounds = cards[3].Bounds;
        Verify(agenda, cards, cards, "A clipped event cannot prove a full card");
        cards[3].RecognitionClipBounds = RectangleF.Empty;
        agenda.SetPixel(84, 108, Color.WhiteSmoke);
        Verify(agenda, cards, cards, "A broken accent is insufficient evidence");
        using (var g = Graphics.FromImage(agenda)) g.FillRectangle(Brushes.Green, 83, 26, 3, 132);
        Verify(agenda, cards, cards, "A continuous column divider cannot prove separate cards");
        using (var g = Graphics.FromImage(agenda)) g.Clear(Color.WhiteSmoke);
        Verify(agenda, cards, cards, "Bare timestamp and prose columns remain independent");

        using var message = new Bitmap(520, 196);
        using (var g = Graphics.FromImage(message)) g.Clear(Color.White);
        TextLineRegion[] mail =
        [
            Line("Actions", 21, 8, 68), Line("More", 121, 8, 40), Line("Subject", 16, 35, 105),
            Line("Lee <lee@example.org>", 63, 67, 169), Line("Cc: Staff", 62, 91, 82),
            Line("A message across the page", 16, 138, 313), Line("Regards", 16, 164, 76),
            Line("2025-05-16 18:05", 365, 68, 138)
        ];
        mail[0].ExcludedGraphicBounds = new RectangleF(4, 7, 13, 14);
        var header = mail[..4].Append(mail[^1]).Concat(mail[4..^1]).ToArray();
        Verify(message, mail, header, "The isolated timestamp returns to the sender without moving toolbar items");
        Verify(message, header, header, "A timestamp already in place keeps its order");
        message.SetPixel(311, 71, Color.DimGray);
        Verify(message, mail, mail, "Do not cross a visual separator between the sender and date");
        message.SetPixel(311, 71, Color.White);
        var old = mail[^1];
        mail[^1] = Line("18:05", 365, 68, 138);
        Verify(message, mail, mail, "A clock alone is insufficient evidence for a message date");
        mail[^1] = old;
        mail[5] = Line("Short", 16, 138, 49);
        Verify(message, mail, mail, "Independent columns do not prove a message body");

        static TextLineRegion Line(string text, int x, int y, int width)
        {
            var line = new TextLineRegion { Text = text, Bounds = new RectangleF(x, y, width, 12) };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = line.Bounds });
            return line;
        }

        static void Verify(Bitmap image, TextLineRegion[] input, TextLineRegion[] expected, string name, bool code = false)
        {
            var result = new TextRecognitionResult { Available = true, IsCodeLayout = code, RawText = "provider" };
            result.Lines.AddRange(input);
            result.Text = string.Join(Environment.NewLine, input.Select(l => l.Text));
            var graphics = input.Select(l => l.ExcludedGraphicBounds).Where(r => !r.IsEmpty).ToArray();
            result.ProtectedGraphics.AddRange(graphics);
            var original = input.Select(l => (l.Text, l.Bounds, l.Words[0], l.Words[0].Bounds,
                l.RecognitionClipBounds, l.ExcludedGraphicBounds)).ToArray();
            OcrFontProof.OrderMessageAndAgenda(result, image, CancellationToken.None);
            Check(result.Lines.SequenceEqual(expected) && result.RawText == "provider" &&
                result.Text == string.Join(Environment.NewLine, expected.Select(l => l.Text)) &&
                result.ProtectedGraphics.SequenceEqual(graphics) &&
                input.Select(l => (l.Text, l.Bounds, l.Words[0], l.Words[0].Bounds,
                    l.RecognitionClipBounds, l.ExcludedGraphicBounds)).SequenceEqual(original), name);
        }
    }
}
