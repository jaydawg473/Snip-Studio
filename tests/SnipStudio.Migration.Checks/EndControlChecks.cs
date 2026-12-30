using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using SnipStudio;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static void CheckEndControls()
    {
        var switches = ReadSwitches();
        Check(switches.Text == string.Join(Environment.NewLine, "One", "Low", "Two", "Run", "Three", "Low") &&
            switches.RawText == "native" && switches.RecoveryRawText == "second" && switches.ProtectedGraphics.Count == 3 &&
            switches.Lines[4].ExcludedGraphicBounds == new Rectangle(6, 134, 12, 12),
            "Read each switch label from its own pixels and interleave a native column with its titles");
        Check(switches.Lines[3].Words.Single().Bounds == switches.Lines[3].Bounds &&
            switches.Lines[3].ExcludedGraphicBounds == new Rectangle(300, 80, 41, 21) &&
            switches.Lines[3].RecognitionClipBounds.Contains(switches.Lines[3].Bounds),
            "The recovered state retains its source bounds and excludes the entire antialiased switch");
        foreach (var kept in new[] {
            ReadSwitches((image, _) => image.SetPixel(309, 90, Color.Magenta)),
            ReadSwitches((image, _) => image.SetPixel(288, 90, Color.Magenta)),
            ReadSwitches((_, result) => result.ProtectedGraphics.Add(new Rectangle(250, 90, 4, 4))),
            ReadSwitches((_, result) => result.TextAngle = 4)
        })
            Check(kept.Lines.Count == 5 && !kept.Lines.Any(l => l.Text == "Run"),
                "Skip a damaged switch, extra colored ink, claimed area or rotated layout");

        using (var session = new EditorSession())
        {
            session.OpenImageBytes(CreateImage(400, 220));
            var baseline = session.GetCaptureBaseline();
            var snapshot = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, switches);
            var reloaded = new OcrSnapshot(session, baseline.ImageIdentity, baseline.Revision, snapshot.NativeResult);
            Check(snapshot.HasFormControls && session.PrepareRecognizedTextForCopy(snapshot) == switches.Text &&
                reloaded.HasFormControls && session.PrepareRecognizedTextForCopy(reloaded) == switches.Text,
                "Copy All preserves separate switch labels and state lines after rebuilding the snapshot");
        }
        var prompt = ReadPrompt();
        Check(prompt.Lines[^1].Text == @"GO X:\Tmp>" && prompt.Lines[^1].Words.Count == 2 &&
            prompt.Lines[^1].Words[1].Text == @"X:\Tmp>" && prompt.Lines[^1].Bounds.Right < 113 &&
            prompt.RawText == "native" && prompt.RecoveryRawText == "second" &&
            prompt.ProtectedGraphics.Single() == new Rectangle(113, 32, 2, 20),
            "Read a prompt independently of the matching earlier command and protect its insertion bar");
        foreach (var kept in new[] {
            ReadPrompt((image, _) => image.SetPixel(113, 40, Color.Red)),
            ReadPrompt((image, _) => image.SetPixel(108, 39, Color.Red)),
            ReadPrompt((_, result) => result.Lines[0].Text = "Another command"),
            ReadPrompt((_, result) => result.Lines[1].RecognitionClipBounds = new Rectangle(12, 30, 104, 22))
        })
            Check(kept.Lines[^1].Text == "GO I" && kept.ProtectedGraphics.Count == 0,
                "Partial bars, unaccounted ink, unrelated commands and clipped text leave both original words intact");

        static TextLineRegion Label(string text, Rectangle box)
        {
            var line = new TextLineRegion { Text = text, Bounds = box };
            line.Words.Add(new TextWordRegion { Text = text, Bounds = box });
            return line;
        }

        static TextRecognitionResult ReadSwitches(Action<Bitmap, TextRecognitionResult>? change = null)
        {
            using var page = new Bitmap(380, 190);
            var result = new TextRecognitionResult { Available = true, RawText = "native", RecoveryRawText = "second" };
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Segoe UI", 14, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(37, 37, 37));
                string[] titles = ["One", "Two", "Three"];
                for (int i = 0; i < 3; i++)
                {
                    int y = 30 + i * 50;
                    Draw(g, font, titles[i], 24, y - 1);
                    Draw(g, font, i == 1 ? "Run" : "Low", 250, y - 1);
                    result.Lines.Add(Label(titles[i], new Rectangle(24, y + 5, 35, 11)));
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(Brushes.Teal, 300, y, 20, 20);
                    g.SmoothingMode = SmoothingMode.None;
                    g.FillRectangle(Brushes.Teal, 310, y, 20, 21);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(Brushes.Teal, 320, y, 20, 20);
                    g.FillEllipse(Brushes.White, i == 1 ? 304 : 324, y + 4, 12, 12);
                    g.SmoothingMode = SmoothingMode.None;
                }
            }
            result.Lines[2].ExcludedGraphicBounds = new Rectangle(6, 134, 12, 12);
            result.Lines.Add(Label("Low", new Rectangle(251, 36, 24, 10)));
            result.Lines.Add(Label("Low", new Rectangle(251, 136, 24, 10)));
            return Recover(page, result, change);
        }

        static TextRecognitionResult ReadPrompt(Action<Bitmap, TextRecognitionResult>? change = null)
        {
            using var page = new Bitmap(280, 68);
            var result = new TextRecognitionResult { Available = true, RawText = "native", RecoveryRawText = "second" };
            using (var g = Graphics.FromImage(page))
            using (var font = new Font("Consolas", 16, GraphicsUnit.Pixel))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.FromArgb(37, 37, 37));
                Draw(g, font, @"GO X:\Tmp> list", 14, 1);
                Draw(g, font, @"GO X:\Tmp>", 14, 29);
                g.FillRectangle(Brushes.White, 113, 32, 2, 20);
            }
            result.Lines.Add(Label(@"GO X:\Tmp> list", new Rectangle(14, 7, 133, 14)));
            var line = Label("GO", new Rectangle(14, 36, 17, 10));
            line.Text = "GO I";
            line.Words.Add(new TextWordRegion { Text = "I", Bounds = new Rectangle(113, 32, 2, 20) });
            line.Bounds = RectangleF.Union(line.Bounds, line.Words[1].Bounds);
            result.Lines.Add(line);
            return Recover(page, result, change);
        }

        static void Draw(Graphics g, Font font, string value, int x, int y) =>
            TextRenderer.DrawText(g, value, font, new Rectangle(x, y, 140, 23), Color.White,
                Color.FromArgb(37, 37, 37), TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);

        static TextRecognitionResult Recover(Bitmap page, TextRecognitionResult result,
            Action<Bitmap, TextRecognitionResult>? change)
        {
            change?.Invoke(page, result);
            result.Text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            OcrFontProof.RecoverEndControls(result, page, CancellationToken.None);
            return result;
        }
    }
}
