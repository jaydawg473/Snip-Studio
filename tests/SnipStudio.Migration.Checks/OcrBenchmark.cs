using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    // Use the same single-threaded editor context as the image fixture suite.
    // Font rasterization can vary even with a fixed seed. Use --replay <previous
    // output folder> to compare the original PNGs against regenerated references.
    internal static Task<int> RunOcrBenchmarkAsync(string output, int seed, int count, string? replay)
    {
        if (count is < 1 or > 2000 || seed < 0) return Task.FromResult(2);
        using StaContext context = new();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            return Task.FromResult(context.RunWithResult(OcrBenchmark.Run(Path.GetFullPath(output), seed, count, replay)));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return Task.FromResult(1);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static class OcrBenchmark
    {
        private static readonly string[] Families =
            ["chat", "terminal", "files", "table", "low-contrast", "code", "receipt", "identifiers"];
        // --ocr-benchmark <output> 56392017 32 renders four samples of each
        // family in the separate code suite. No change to the mixed suite.
        private const int CodeSeed = 56392017;
        private static readonly string[] CodeFamilies =
            ["csharp", "python", "typescript", "sql", "json", "powershell", "cpp", "punctuation"];
        private sealed record Input(string Family, string Font, int Pixels, bool Dark, string[] Expected, byte[] Png);
        private sealed record Result(int Index, string Family, string Font, int Pixels, bool Dark, string ImageHash,
            string[] Expected, string[] Actual, string[] Regions, string RawText, string Message, double Milliseconds, string? Error,
            int Characters, int CharacterErrors, int Words, int WordErrors, int MatchedLines, bool Exact,
            int? IndependentRegions, int? RetriedRegions, string? TimingBreakdown = null);

        internal static async Task<int> Run(string output, int seed, int count, string? replay)
        {
            Result[] originals = [];
            if (replay != null)
            {
                string source = Path.Combine(replay, "results.jsonl");
                if (new FileInfo(source).Length > 32 * 1024 * 1024) throw new InvalidDataException("Oversized replay journal.");
                originals = File.ReadLines(source).Take(count + 1)
                    .Select(line => JsonSerializer.Deserialize<Result>(line) ?? throw new InvalidDataException()).ToArray();
                if (originals.Length != count) throw new InvalidDataException("Replay count differs.");
            }
            Directory.CreateDirectory(output);
            string identity = JsonSerializer.Serialize(new
            {
                Seed = seed, Count = count, Harness = typeof(Program).Module.ModuleVersionId,
                Backend = typeof(EditorSession).Module.ModuleVersionId
            });
            string config = Path.Combine(output, "run.json");
            string journal = Path.Combine(output, "results.jsonl");
            if (Directory.EnumerateFileSystemEntries(output).Any())
            {
                if (!File.Exists(config) || File.ReadAllText(config) != identity)
                    throw new ArgumentException("Choose an empty directory or resume the same seed, count and build.");
            }
            else File.WriteAllText(config, identity);

            var results = new List<Result>();
            if (File.Exists(journal))
                foreach (string line in File.ReadLines(journal))
                    results.Add(JsonSerializer.Deserialize<Result>(line) ?? throw new InvalidDataException());

            if (Distance("abcd".ToCharArray(), "acbd".ToCharArray()) != 2 ||
                Distance(new[] { "01", "01" }, new[] { "01" }) != 1 ||
                Distance(new[] { "ABC" }, new[] { "abc" }) != 1)
                throw new InvalidOperationException("Invalid edit-distance score.");

            for (int i = 0; i < count; i++)
            {
                Input input = Draw(seed, i);
                if (replay != null)
                {
                    var reference = originals[i];
                    if (reference.Index != i || reference.Family != input.Family ||
                        !input.Expected.SequenceEqual(reference.Expected))
                        throw new InvalidDataException($"Replay reference differs at {i}.");
                    string original = Path.Combine(replay, $"{i:D4}-{input.Family}.png");
                    if (new FileInfo(original).Length is <= 0 or > 4194304)
                        throw new InvalidDataException($"Invalid replay size at {i}.");
                    input = input with { Png = File.ReadAllBytes(original) };
                }
                string hash = Convert.ToHexString(SHA256.HashData(input.Png));
                if (replay != null && hash != originals[i].ImageHash)
                    throw new InvalidDataException($"Replay PNG differs at {i}.");
                string file = Path.Combine(output, $"{i:D4}-{input.Family}.png");
                if (File.Exists(file))
                {
                    if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(input.Png))
                        throw new InvalidDataException("The generated image differs from the previous run.");
                }
                else File.WriteAllBytes(file, input.Png);
                if (i < results.Count)
                {
                    if (results[i].Index != i || results[i].ImageHash != hash ||
                        !results[i].Expected.SequenceEqual(input.Expected))
                        throw new InvalidDataException("Mismatched benchmark journal.");
                    continue;
                }

                string[] actual = [];
                string[] regions = [];
                string raw = "", message = "";
                string? error = null;
                int? independent = null, retries = null;
                string? timing = null;
                bool timeout = false;
                using EditorSession session = new();
                session.OpenImageBytes(input.Png);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                Stopwatch watch = Stopwatch.StartNew();
                try
                {
                    OcrSnapshot snapshot = await session.RecognizeTextAsync(cancellation.Token);
                    watch.Stop();
                    raw = snapshot.RawText;
                    message = snapshot.Message;
                    // The published backend predates both counters. A missing
                    // metric is unknown and must not be counted as a zero.
                    independent = snapshot.GetType().GetProperty("IndependentRegions")?.GetValue(snapshot) as int?;
                    retries = snapshot.GetType().GetProperty("RetriedRegions")?.GetValue(snapshot) as int?;
                    timing = snapshot.GetType().GetProperty("TimingBreakdown")?.GetValue(snapshot) as string;
                    if (!snapshot.Available) error = "Unavailable";
                    else
                    {
                        regions = snapshot.Lines.Select(line => line.Text).ToArray();
                        actual = session.PrepareRecognizedTextForCopy(snapshot).ReplaceLineEndings("\n").Split('\n');
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException and not AccessViolationException)
                {
                    watch.Stop();
                    error = e.GetType().Name;
                    timeout = e is OperationCanceledException or TimeoutException;
                }
                // Never omit failed reads from the error denominators.
                string[] expectedWords = Words(input.Expected), actualWords = Words(actual);
                string expectedText = string.Join(' ', expectedWords), actualText = string.Join(' ', actualWords);
                var result = new Result(i, input.Family, input.Font, input.Pixels, input.Dark, hash, input.Expected,
                    actual, regions, raw, message, watch.Elapsed.TotalMilliseconds, error, expectedText.Length,
                    Distance(expectedText.ToCharArray(), actualText.ToCharArray()), expectedWords.Length,
                    Distance(expectedWords, actualWords), MatchingLines(input.Expected, actual), expectedText == actualText,
                    independent, retries, timing);
                results.Add(result);
                File.AppendAllText(journal, JsonSerializer.Serialize(result) + Environment.NewLine);
                if (timeout) break; // The native provider may still own a pending operation.
            }
            var punctuation = results.Select(r => (Expected: Symbols(r.Expected), Actual: Symbols(r.Actual))).ToArray();
            var summary = new
            {
                Seed = seed, Requested = count, Completed = results.Count, Skipped = count - results.Count,
                Failures = results.Count(r => r.Error != null),
                UniqueImages = results.Select(r => r.ImageHash).Distinct().Count(),
                IndependentScreens = results.Count(r => r.IndependentRegions > 0),
                RetriedScreens = results.Count(r => r.RetriedRegions > 0),
                MissingCounters = results.Count(r => r.IndependentRegions == null || r.RetriedRegions == null),
                Scope = "Synthetic PNGs through EditorSession and Copy all text. Whitespace collapsed for edit scores. ExactLines respects line boundaries and order. Score is ten times the mean of corpus word and character accuracy. Regions preserves the editor's separate word runs.",
                RegionScore = 10 - 5.0 * (results.Sum(r => Distance(Words(r.Expected), Words(r.Regions))) / (double)results.Sum(r => r.Words) +
                    results.Sum(r => Distance(string.Join(' ', Words(r.Expected)).ToCharArray(), string.Join(' ', Words(r.Regions)).ToCharArray())) / (double)results.Sum(r => r.Characters)),
                Score = Score(results), CharacterAccuracy = CharacterAccuracy(results), WordAccuracy = WordAccuracy(results),
                PunctuationAndOperators = punctuation.Sum(r => r.Expected.Length),
                PunctuationAndOperatorErrors = punctuation.Sum(r => Distance(r.Expected, r.Actual)),
                ExactScreens = results.Count(r => r.Exact), ExactLayoutScreens = results.Count(r => r.Expected.SequenceEqual(r.Actual)),
                ExactLines = results.Sum(r => r.MatchedLines), Lines = results.Sum(r => r.Expected.Length),
                MedianMilliseconds = Median(results),
                Families = results.GroupBy(r => r.Family).Select(g => new
                {
                    Family = g.Key, Count = g.Count(), Score = Score(g), WordAccuracy = WordAccuracy(g),
                    CharacterAccuracy = CharacterAccuracy(g), ExactScreens = g.Count(r => r.Exact),
                    MedianMilliseconds = Median(g), Failures = g.Count(r => r.Error != null)
                }).ToArray()
            };
            string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(output, "summary.json"), json);
            Console.WriteLine(json);
            return summary.Skipped == 0 && summary.Failures == 0 && summary.UniqueImages == count ? 0 : 1;
        }

        private static string[] Words(string[] lines) =>
            string.Join(' ', lines).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        private static char[] Symbols(string[] lines) =>
            string.Concat(lines).Where(c => char.IsPunctuation(c) || char.IsSymbol(c)).ToArray();
        private static double Score(IEnumerable<Result> rows) => 5 * (CharacterAccuracy(rows) + WordAccuracy(rows));
        private static double CharacterAccuracy(IEnumerable<Result> rows) =>
            Math.Max(0, 1 - (double)rows.Sum(r => r.CharacterErrors) / rows.Sum(r => r.Characters));
        private static double WordAccuracy(IEnumerable<Result> rows) =>
            Math.Max(0, 1 - (double)rows.Sum(r => r.WordErrors) / rows.Sum(r => r.Words));
        private static double Median(IEnumerable<Result> rows)
        {
            double[] times = rows.Select(r => r.Milliseconds).Order().ToArray();
            return (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
        }

        private static int Distance<T>(T[] expected, T[] actual) where T : IEquatable<T>
        {
            int[] row = Enumerable.Range(0, expected.Length + 1).ToArray();
            for (int y = 1; y <= actual.Length; y++)
            {
                int diagonal = row[0];
                row[0] = y;
                for (int x = 1; x <= expected.Length; x++)
                {
                    int old = row[x];
                    row[x] = Math.Min(Math.Min(old, row[x - 1]) + 1,
                        diagonal + (actual[y - 1].Equals(expected[x - 1]) ? 0 : 1));
                    diagonal = old;
                }
            }
            return row[^1];
        }

        // Longest common subsequence counts an extra or missing row once
        // without giving credit for moving content into a different order.
        private static int MatchingLines(string[] expected, string[] actual)
        {
            int[,] matches = new int[expected.Length + 1, actual.Length + 1];
            for (int y = 1; y <= actual.Length; y++)
            for (int x = 1; x <= expected.Length; x++)
                matches[x, y] = expected[x - 1] == actual[y - 1] ? matches[x - 1, y - 1] + 1 :
                    Math.Max(matches[x - 1, y], matches[x, y - 1]);
            return matches[expected.Length, actual.Length];
        }

        private static string[][] CodeRows(string family, string key, string id, int number)
        {
            string[] lines = family switch
            {
                "csharp" => [
                    $"var item = {key}.Find(\"{id}\");",
                    $"if (item != null && item.Count <= {number})",
                    "{",
                    "    pending.Add(item.Name.Trim());",
                    "}"],
                "python" => [
                    $"def load_{key}(items, limit={number}):",
                    "    for row in items[:limit]:",
                    "        if row.get('active', False):",
                    "            yield row['name'].strip()"],
                "typescript" => [
                    $"function filter(items: {key}[]): {key}[] {{",
                    $"  const ready = items.filter(x => x.qty >= {number});",
                    "  return ready.slice(0, 10);",
                    "}"],
                "sql" => [
                    "SELECT part_id, SUM(qty) AS available",
                    $"FROM {key}_items",
                    $"WHERE status <> 'hold' AND qty >= {number}",
                    "GROUP BY part_id",
                    "ORDER BY available DESC;"],
                "json" => [
                    "{",
                    $"  \"{key}_id\": \"{id}\",",
                    $"  \"limits\": [0, {number}],",
                    "  \"enabled\": true",
                    "}"],
                "powershell" => [
                    $"$rows = Import-Csv '.\\{key}.csv'",
                    $"$valid = $rows | Where-Object {{ $_.Qty -gt {number} }}",
                    "foreach ($row in $valid) {",
                    "    Write-Output $row.Name",
                    "}"],
                "cpp" => [
                    $"auto count = {key}.size();",
                    $"for (size_t i = 0; i < count; ++i) {{",
                    $"    total += {key}[i].value * {number};",
                    "}"],
                "punctuation" => [
                    $"Subject: \"{key}\" (ref. {id})",
                    $"Can't open {key}.zip? Try again at 10:45.",
                    $"Limit: {number}.50 USD + tax (7.5%).",
                    "Status: ready, reviewed & approved!"],
                _ => throw new ArgumentOutOfRangeException(nameof(family))
            };
            return lines.Select(line => new[] { line }).ToArray();
        }

        private static Input Draw(int seed, int index)
        {
            var rng = new Random(unchecked(seed * 65537 + index));
            bool codeSuite = seed == CodeSeed;
            string family = codeSuite ? CodeFamilies[index % CodeFamilies.Length] : Families[index % Families.Length];
            string Pick(params string[] choices) => choices[rng.Next(choices.Length)];
            string Topic() => Pick("Inventory", "Ledger", "Status", "Package", "Archive", "Invoice",
                "Shipment", "Reports", "Display", "Workstation", "Support", "Customer", "Product", "Preview");
            string Item() => Pick("Steel bracket", "Fastener kit", "Copper pipe", "Cable set", "Drive belt",
                "Optical sensor", "Air filter", "Storage bin", "Mounting plate", "Fuse holder", "Valve cover");
            string Id() => $"{Pick("MB", "AX", "QX", "TR", "KJ", "BO")}-{rng.Next(10000):D4}-{rng.Next(10)}";
            string Amount() => rng.Next(100, 120000).ToString("0", CultureInfo.InvariantCulture);
            string Price() => (rng.Next(100, 190000) / 100m).ToString("C2", CultureInfo.GetCultureInfo("en-US"));
            string topic = Topic(), id = Id(), key = topic.ToLowerInvariant();
            int n = rng.Next(3, 6);
            string[][] rows = codeSuite ? CodeRows(family, key, id, rng.Next(11, 400)) : family switch
            {
                "chat" => [
                    [$"Did the {key} update finish on {Pick("Friday", "Tuesday", "Monday", "Thursday")}?"],
                    [$"Yes, I checked {rng.Next(12, 80)} records and saved the results."],
                    [$"Created {key}-{Pick("summary", "notes", "changes")}.md +{rng.Next(3, 34)} -{rng.Next(5)}"],
                    [$"Please review {id} before the next meeting."]],
                "terminal" => [
                    [@"C:\Tools\Build> check " + key + ".json"],
                    [$"Scanning {rng.Next(100, 3200)} files in {topic}"],
                    [$"Version {rng.Next(1, 9)}.{rng.Next(12)}.{rng.Next(200, 888)}"],
                    [$"Completed in {rng.Next(12, 90)} seconds with {rng.Next(3)} warnings"]],
                "files" => Enumerable.Range(0, n).Select(i => new[] {
                    $"{Topic()}.{Pick("Core", "Index", "Model", "Client")}.{Pick("dll", "txt", "json", "xml")}",
                    $"{rng.Next(1, 13)}/{rng.Next(1, 29)}/2026", $"{rng.Next(1, 1500)} KB" }).ToArray(),
                "table" => new[] { new[] { "Part", "Description", "Quantity" } }.Concat(
                    Enumerable.Range(1, n).Select(i => new[] { Id(), Item(), rng.Next(1, 55).ToString(CultureInfo.InvariantCulture) })).ToArray(),
                "low-contrast" => [
                    [$"{topic} preferences"],
                    [$"Saved {rng.Next(3, 60)} minutes ago"],
                    [$"Last change recorded for {id}"],
                    [$"Next sync at {rng.Next(1, 13)}:{rng.Next(60):D2} {Pick("AM", "PM")}"]],
                "code" => [
                    [$"const {key} = {Amount()};"],
                    [$"let count = {key} + {rng.Next(5, 75)};"],
                    [$"if (count > {rng.Next(80, 202)}) {{"],
                    [$"    console.log('{id}', count);"], ["}"]],
                "receipt" => Enumerable.Range(0, n).Select(i => new[] { Item(), $"{rng.Next(1, 31)} units", Price() }).ToArray(),
                _ => [[$"{topic} request {id}"], [$"Reference number {rng.Next(1000000):D8}"],
                    [$"Batch {Id()}"], [$"Items received today {rng.Next(1, 80):D4}"]]
            };

            bool dark = family == "terminal" || rng.Next(2) == 0;
            int dpi = new[] { 96, 120, 144 }[rng.Next(3)];
            int px = (int)Math.Round(rng.Next(12, 16) * dpi / 96d);
            string face = family is "code" or "terminal" ? "Consolas" : Pick("Segoe UI", "Arial", "Calibri", "Tahoma");
            if (codeSuite)
            {
                int variant = index / CodeFamilies.Length;
                dark = (variant + index / 2) % 2 == 0;
                px = new[] { 13, 15, 18, 21 }[(index + variant) % 4];
                face = (family == "punctuation"
                    ? new[] { "Segoe UI", "Arial", "Calibri", "Tahoma" }
                    : new[] { "Consolas", "Courier New", "Cascadia Mono", "Lucida Console" })[variant % 4];
            }
            using var font = new Font(face, px, GraphicsUnit.Pixel);
            if (codeSuite) face = font.Name;
            using var heading = new Font(face, px, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            int pad = px + rng.Next(3, 10), pitch = (int)Math.Ceiling(px * (1.65 + rng.NextDouble() * .55));
            int[] columns = new int[rows[0].Length];
            using (var probe = new Bitmap(1, 1))
            using (var measure = Graphics.FromImage(probe))
                foreach (var row in rows)
                for (int c = 0; c < row.Length; c++)
                    columns[c] = Math.Max(columns[c], (int)Math.Ceiling(Math.Max(
                        measure.MeasureString(row[c], font, 4096, format).Width,
                        measure.MeasureString(row[c], heading, 4096, format).Width)) + 2 * pad);
            int width = columns.Sum() + rng.Next(4, px * 3);
            using var bitmap = new Bitmap(width, pitch * rows.Length + 2 * pad, PixelFormat.Format32bppArgb);
            bitmap.SetResolution(dpi, dpi);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.TextRenderingHint = rng.Next(2) == 0 ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
                g.Clear(dark ? (family == "terminal" ? Color.Black : Color.FromArgb(27, 33, 43)) : Color.White);
                using var normal = new SolidBrush(dark ? Color.WhiteSmoke : Color.FromArgb(25, 31, 42));
                using var muted = new SolidBrush(dark ? Color.FromArgb(157, 162, 173) : Color.FromArgb(142, 145, 150));
                using var selected = new SolidBrush(dark ? Color.FromArgb(48, 69, 91) : Color.FromArgb(220, 235, 252));
                using var rule = new Pen(dark ? Color.DimGray : Color.Silver);
                for (int r = 0; r < rows.Length; r++)
                {
                    int top = pad + r * pitch, x = 0;
                    bool header = r == 0 && family is "table" or "low-contrast";
                    if (family == "table" && r == 0 || family == "files" && r == 1 || family == "chat" && r == 0)
                        g.FillRectangle(selected, 0, top, width, pitch);
                    if (family == "table") g.DrawLine(rule, 0, top, width, top);
                    int y = top + (pitch - font.Height) / 2;
                    for (int c = 0; c < columns.Length; c++)
                    {
                        if (family == "table" && c > 0) g.DrawLine(rule, x, top, x, top + pitch);
                        var ink = family == "low-contrast" && !header || family == "chat" && r == 2 ? muted : normal;
                        g.DrawString(rows[r][c], header ? heading : font, ink, x + pad, y, format);
                        x += columns[c];
                    }
                }
            }
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return new Input(family, face, px, dark, rows.Select(row => string.Join(' ', row)).ToArray(), stream.ToArray());
        }
    }
}
