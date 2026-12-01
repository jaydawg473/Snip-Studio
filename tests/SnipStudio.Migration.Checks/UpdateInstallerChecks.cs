using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using SnipStudio.WinUI;
using SnipStudio.WinUI.Backend;

internal static partial class Program
{
    private static async Task CheckInstallerTransferAsync(string output)
    {
        byte[] bytes = "Disposably simulated installer bytes."u8.ToArray();
        byte[] corrupt = "Disposably corrupted installer bytes."u8.ToArray();
        Check(corrupt.Length == bytes.Length, "Corruption fixture changes the checksum while preserving size");
        const string name = "SnipStudio-0.7.1-Setup.exe";
        var canonical = new Uri("https://github.com/jaydawg473/Snip-Studio/releases/download/v0.7.1/" + name);
        var asset = new DesktopUpdateInstaller(canonical, name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        var cdn = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/fixture");
        string folder = Path.Combine(output, "installer-transfer");
        string successful = Path.Combine(folder, "successful");
        string published = Path.Combine(successful, name);
        int requests = 0;
        int signatureChecks = 0;
        void VerifyFixture(string path)
        {
            if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new IOException("The fixture bytes are incorrect.");
            signatureChecks++;
        }
        using (var client = UpdateClient(request =>
        {
            requests++;
            return request.RequestUri == canonical ? Redirect(cdn) : request.RequestUri == cdn ? Content(bytes) :
                throw new InvalidOperationException("The update requested an unrecognized destination.");
        }))
        {
            string saved = await DesktopUpdateService.DownloadInstallerAsync(asset, client, successful, VerifyFixture, null, default);
            Check(saved == published && File.ReadAllBytes(saved).SequenceEqual(bytes) && requests == 2 && signatureChecks == 1,
                "An official redirect publishes the exact installer only after checking its signature");
            Check(File.ReadAllText(saved + ":Zone.Identifier").Contains("ZoneId=3", StringComparison.Ordinal),
                "The final installer retains the Windows internet zone mark after publication");
            Check(await DesktopUpdateService.DownloadInstallerAsync(asset, client, successful, VerifyFixture, null, default) == published &&
                requests == 2 && signatureChecks == 2,
                "An existing matching installer is reverified and reused without downloading a second copy");
        }
        Check(Directory.EnumerateDirectories(successful).Count() == 0, "Successful publishing removes its staging directory");

        string corruptDirectory = Path.Combine(folder, "corrupt");
        using (var client = UpdateClient(_ => Content(corrupt)))
            await ExpectAsync<IOException>(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, corruptDirectory,
                _ => throw new InvalidOperationException("Corrupt bytes should never reach signature verification."), null, default),
                "Same-size corrupted bytes fail the expected SHA256 before signature verification");
        Check(!Directory.EnumerateFileSystemEntries(corruptDirectory).Any(), "Checksum failure leaves neither a partial installer nor staging files");

        string shortDirectory = Path.Combine(folder, "short");
        using (var client = UpdateClient(_ => Content(bytes[..^1])))
            await ExpectAsync<IOException>(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, shortDirectory,
                VerifyFixture, null, default), "Truncated downloads fail the published size");
        Check(!Directory.EnumerateFileSystemEntries(shortDirectory).Any(), "Truncated downloads do not leave any executable file");

        foreach (string target in new[]
        {
            "http://release-assets.githubusercontent.com/insecure", "https://example.invalid/foreign",
            "https://release-assets.githubusercontent.com:444/unexpected-port"
        })
        {
            string rejected = Path.Combine(folder, "foreign");
            using var client = UpdateClient(request => request.RequestUri == canonical ? Redirect(new Uri(target)) :
                throw new InvalidOperationException("The refused destination received a request."));
            await ExpectAsync<HttpRequestException>(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, rejected,
                VerifyFixture, null, default), "Unrecognized or insecure redirects are refused before retrieval");
            Check(!Directory.EnumerateFileSystemEntries(rejected).Any(), "Unsafe redirects leave no staged data");
        }

        string unsigned = Path.Combine(folder, "unsigned");
        using (var client = UpdateClient(_ => Content(bytes)))
            await ExpectAsync<InvalidOperationException>(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, unsigned,
                path => DesktopExecutableTrust.VerifySignedTimestampedExecutable(path, requireAutomationForge: true), null, default),
                "A correct checksum cannot substitute for a timestamped Automation Forge signature");
        Check(!Directory.EnumerateFileSystemEntries(unsigned).Any(), "A rejected publisher leaves no executable download");

        string collision = Path.Combine(folder, "existing");
        Directory.CreateDirectory(collision);
        string conflict = Path.Combine(collision, name);
        File.WriteAllBytes(conflict, corrupt);
        using (var client = UpdateClient(_ => throw new InvalidOperationException("A conflicting file should be detected before retrieval.")))
            await CheckInstallerConflictAsync(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, collision, VerifyFixture, null, default),
                conflict, "A conflicting existing installer provides the exact recovery path without downloading or overwriting");
        Check(File.ReadAllBytes(conflict).SequenceEqual(corrupt), "Existing unrelated data survives a refused replacement");
        string preserved = Path.Combine(collision, "preserved-file");
        File.Move(conflict, preserved);
        using (var client = UpdateClient(_ => Content(bytes)))
            Check(await DesktopUpdateService.DownloadInstallerAsync(asset, client, collision, VerifyFixture, null, default) == conflict &&
                File.ReadAllBytes(conflict).SequenceEqual(bytes) && File.ReadAllBytes(preserved).SequenceEqual(corrupt),
                "Moving the conflicting file allows the verified download to retry and preserves the original bytes");

        string wonRace = Path.Combine(folder, "concurrent");
        using (var client = UpdateClient(_ => Content(bytes)))
            await CheckInstallerConflictAsync(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, wonRace,
                _ => File.WriteAllBytes(Path.Combine(wonRace, name), corrupt), null, default),
                Path.Combine(wonRace, name), "A file created after transfer provides the exact recovery path without overwriting");
        Check(Directory.EnumerateFileSystemEntries(wonRace).SequenceEqual([Path.Combine(wonRace, name)]) &&
            File.ReadAllBytes(Path.Combine(wonRace, name)).SequenceEqual(corrupt),
            "A publication collision leaves the preexisting file and no download residue");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        string canceledDirectory = Path.Combine(folder, "canceled");
        using (var client = UpdateClient(_ => throw new InvalidOperationException("Canceled download should not contact GitHub.")))
            await ExpectAsync<OperationCanceledException>(() => DesktopUpdateService.DownloadInstallerAsync(asset, client, canceledDirectory,
                VerifyFixture, null, canceled.Token), "Cancellation is honored before network or file work");
        Check(!Directory.Exists(canceledDirectory), "A canceled download creates no destination");

        using var interrupted = new CancellationTokenSource();
        byte[] bigger = new byte[200_000];
        var longerAsset = asset with { Length = bigger.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bigger)) };
        var progress = new InstallerProgress();
        string interruptedDirectory = Path.Combine(folder, "interrupted");
        using (var client = UpdateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedInstallerStream(bigger, interrupted))
        }))
            await ExpectAsync<OperationCanceledException>(() => DesktopUpdateService.DownloadInstallerAsync(longerAsset,
                client, interruptedDirectory, VerifyFixture, progress, interrupted.Token), "Cancellation interrupts a transfer after bytes have been staged");
        Check(progress.Values.SequenceEqual([32]) && !Directory.EnumerateFileSystemEntries(interruptedDirectory).Any(),
            "Partial transfer reports real byte progress before cancellation and removes the partial file");

        static async Task CheckInstallerConflictAsync(Func<Task<string>> download, string expectedPath, string description)
        {
            try
            {
                await download();
            }
            catch (UpdateInstallerConflictException conflict)
            {
                Check(conflict.InstallerPath == expectedPath, description);
                return;
            }
            Check(false, description);
        }

        static HttpClient UpdateClient(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new InstallerFixtureHandler(reply));
        static HttpResponseMessage Redirect(Uri destination)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = destination;
            return response;
        }
        static HttpResponseMessage Content(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    }

    private static async Task<int> RunUpdateInstallerSmokeAsync(string installedVersion, string output)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        try
        {
            string lane = Path.GetFullPath(output);
            if (Directory.Exists(lane) && Directory.EnumerateFileSystemEntries(lane).Any())
                throw new IOException("Use an empty directory for the update installer smoke check.");
            Directory.CreateDirectory(lane);
            DesktopUpdateInfo release = await DesktopUpdateService.CheckAsync(installedVersion, default);
            if (release.Installer is not DesktopUpdateInstaller installer)
                throw new InvalidOperationException("No newer stable installer with verified release metadata was offered.");
            long afterMetadata = elapsed.ElapsedMilliseconds;
            var progress = new InstallerProgress();
            string path = await DesktopUpdateService.DownloadInstallerAsync(installer, Path.Combine(lane, "installer"), progress, default);
            long afterDownload = elapsed.ElapsedMilliseconds;
            string publisher = DesktopExecutableTrust.VerifySignedTimestampedExecutable(path, requireAutomationForge: true);
            await using var saved = File.OpenRead(path);
            string sha256 = Convert.ToHexString(await SHA256.HashDataAsync(saved));
            string internetZone = await File.ReadAllTextAsync(path + ":Zone.Identifier");
            if (saved.Length != installer.Length || !string.Equals(sha256, installer.Sha256, StringComparison.Ordinal) ||
                !internetZone.Contains("ZoneId=3", StringComparison.Ordinal))
                throw new InvalidOperationException("Independently reading the saved installer did not match its release or Windows internet origin.");
            var evidence = new
            {
                Passed = true, CheckedUtc = DateTimeOffset.UtcNow,
                InstalledVersion = installedVersion, Release = release.PublishedTag, File = Path.GetFileName(path),
                Bytes = saved.Length, SHA256 = sha256, Publisher = publisher, Timestamped = true, InternetZone = 3,
                MetadataMilliseconds = afterMetadata, DownloadAndVerificationMilliseconds = afterDownload - afterMetadata,
                ProgressReports = progress.Values, InstallerExecuted = false
            };
            string json = JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(Path.Combine(lane, "update-installer-smoke.json"), json);
            Console.WriteLine(json);
            return 0;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException and not AccessViolationException)
        {
            Console.Error.WriteLine("Update installer smoke failed: " + failure.Message);
            return 1;
        }
    }

    private sealed class InstallerProgress : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private sealed class InterruptedInstallerStream(byte[] bytes, CancellationTokenSource interrupted) : MemoryStream(bytes)
    {
        private bool began;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (began) interrupted.Cancel();
            began = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class InstallerFixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }
}
