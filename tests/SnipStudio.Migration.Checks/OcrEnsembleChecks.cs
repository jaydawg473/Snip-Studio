using System.Drawing;
using SnipStudio.WinUI.Backend;
using Engine = SnipStudio.WinUI.Backend.OfflineOcrEngine;

internal static partial class Program
{
    private static void CheckOcrEnsemble()
    {
        Check(Engine.ReplyLength([1, 0, 0, 0]) == 1 && Engine.ReplyLength([0, 0, 16, 0]) == 1048576,
            "Worker frame accepts only bounded positive lengths");
        foreach (int invalid in new[] { -1, 0, 1048577 })
        {
            bool rejected = false;
            try { Engine.ReplyLength(BitConverter.GetBytes(invalid)); }
            catch (IOException) { rejected = true; }
            Check(rejected, "Reject invalid worker frame before allocating output");
        }
        Check(!Engine.CanRecheckSpan("Reference for AX-009", "Reference forAX-009") &&
            !Engine.CanRecheckSpan("read  37 KB", "read  37KB") &&
            !Engine.CanRecheckSpan("Go West", "GoWest") &&
            Engine.CanRecheckSpan("Reference for AX- 009", "Reference for AX-009") &&
            Engine.CanRecheckSpan("  Item. List2.dll", "Item.List2.dll"),
            "Protect whitespace around identifiers and units without blocking punctuation repairs");
        Check(Engine.CanRecheckSpan("fr ag ment", "fragment") &&
            Engine.CanRecheckSpan("Class.lndex.xml", "Class.Index.xml") &&
            Engine.CanRecheckSpan("Code 1S", "Code 15") &&
            !Engine.CanRecheckSpan("Code 15", "Code 1S") &&
            !Engine.CanRecheckSpan("Code 15", "Code 16") &&
            !Engine.CanRecheckSpan("Code 15", "Code 015"),
            "Retry word fragmentation and letter ambiguity without overwriting known digits");
        var size = new Size(2048, 1000);
        var dense = new SnipStudio.TextRecognitionResult();
        var wide = Enumerable.Range(0, 12).Select(i => new Rectangle(0, 20 * i, 900, 12)).ToArray();
        foreach (var line in wide) dense.Lines.Add(new SnipStudio.TextLineRegion { Bounds = line });
        var narrow = new Rectangle(10, 280, 70, 12);
        var selected = Engine.SelectReviewRegions(dense, [.. wide, narrow], [wide[^1]], [], default);
        Check(selected.Count == 5 && selected[0] == wide[^1] && selected[^1] == narrow &&
            selected.Distinct().Count() == 5, "Budget long repeat reads but keep unrecognized text and short labels");
        Check(Engine.SelectReviewRegions(dense, wide, wide.ToList(), [], default).SequenceEqual(wide),
            "Uncovered ink takes priority over the repeat-read budget");
        var gray = new byte[size.Width * size.Height];
        Array.Fill(gray, (byte)23);
        var area = new Rectangle(1900, 960, 80, 12);
        for (int y = area.Top; y < area.Bottom; y++)
        for (int x = area.Left; x < area.Right; x += 5)
            gray[y * size.Width + x] = 95;
        var copy = gray.ToArray();
        var gaps = Engine.UncoveredInk([area], [], [], size, gray, default);
        Check(gaps.Count == 1 && gaps[0].Left == 1900 && gaps[0].Right == 1976, "Dark uncovered glyphs on large screens");
        Check(Engine.UncoveredInk([area], [area], [], size, gray, default).Count == 0 &&
            Engine.UncoveredInk([area], [], [area], size, gray, default).Count == 0, "Exclude text and graphics already accounted for");
        var sheet = Engine.MakeReviewSheet(size, gray, [area], default);
        Check(sheet.Gray.Min() == 0 && sheet.Gray.Max() == 255 && gray.SequenceEqual(copy),
            "Invert faint dark regions and preserve original image");
        var box = new Engine.Box(5, 5, 80, 12);
        var row = new Engine.Row("Valid", box, [new Engine.Word("Valid", box)], .99, 3);
        var response = new Engine.Response("sparse-column", new(0,0, sheet.Size.Width, sheet.Size.Height), [row]);
        var mapped = Engine.MapReviewRows(sheet, response).Single();
        Check(mapped.Words.Single().Bounds.ToRectangle() == area &&
            !Engine.MapReviewRows(sheet, response with { Panel = null }).Any(), "Map worker coordinates into source pixels only for a matching sheet");
        var primary = new SnipStudio.TextRecognitionResult { Available = true };
        var weakRow = row with { Confidence = .88, Words = [new Engine.Word("Valid", box, [2])] };
        var weakResponse = response with { Rows = [weakRow] };
        var weakSample = new SnipStudio.TextRecognitionResult { Available = true };
        weakSample.Lines.Add(InterruptedLine("Valid", area, ("Valid", area)));
        Engine.RememberWeakTokens(weakSample, sheet, weakResponse, default);
        Check(!Engine.MapReviewRows(sheet, weakResponse).Any() &&
            OcrUncertainty.Find(weakSample.Lines, weakSample).Single() is { Start: 2, SuggestedWord: null },
            "Weak short reads can flag an existing character without becoming a correction");
        weakSample.Lines[0].Text = weakSample.Lines[0].Words[0].Text = "Valld";
        Check(OcrUncertainty.Find(weakSample.Lines, weakSample).Count == 0,
            "A weak read cannot suggest an alternative when the final word changed");
        var another = mapped with { Agreement = 1 };
        Check(!Engine.InsertVerifiedRegion(primary, area, [mapped], [another, another]),
            "One repeated object cannot vote twice");
        Check(Engine.InsertVerifiedRegion(primary, area, [mapped], [another, another with { }]) &&
            primary.Text == "Valid" && !Engine.InsertVerifiedRegion(primary, area, [mapped], [another, another with { }]),
            "Independent word and transformed reads agree, with no duplicate insertion");

        using var session = new EditorSession();
        session.OpenImageBytes(CreateImage(600, 230));
        var source = session.GetCaptureBaseline();
        var table = new SnipStudio.TextRecognitionResult { Available = true };
        for (int col = 0; col < 3; col++)
        for (int r = 0; r < 4; r++)
        {
            var bounds = new RectangleF(col * 100 + 5, r * 30 + 5, 58, 12);
            string value = $"{r}-{col}";
            table.Lines.Add(InterruptedLine(value, bounds, (value, bounds)));
        }
        var snapshot = new OcrSnapshot(session, source.ImageIdentity, source.Revision, table);
        Check(snapshot.Lines.Select(l => l.Text).SequenceEqual(Enumerable.Range(0, 12).Select(i => $"{i / 3}-{i % 3}")),
            "Read repeated three-column data across each row before moving down");
    }
}
