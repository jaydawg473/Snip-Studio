using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

public sealed record DesktopUpdateInfo(string CurrentVersion, string? PublishedTag, DateTimeOffset? PublishedUtc,
    Uri ReleaseUri, string Message, bool NewerPublishedVersion = false, Uri? SetupDownloadUri = null)
{
    internal DesktopUpdateInstaller? Installer { get; init; }
}

internal sealed record DesktopUpdateInstaller(Uri Uri, string FileName, long Length, string Sha256);

internal sealed class UpdateInstallerConflictException(string installerPath, IOException? cause = null)
    : IOException("An existing file is blocking this installer download.", cause)
{
    internal string InstallerPath { get; } = installerPath;
}

/// <summary>Checks the published Snip Studio release and downloads its verified installer on request.</summary>
public static class DesktopUpdateService
{
    internal const string LatestReleaseEndpoint = "https://api.github.com/repos/jaydawg473/Snip-Studio/releases/latest";
    private const string ReleasePage = "https://github.com/jaydawg473/Snip-Studio/releases";
    private const int MaximumResponseBytes = 256 * 1024;
    private const long MaximumInstallerBytes = 1024L * 1024 * 1024;
    private static readonly HttpClient client = CreateClient();
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static readonly SemaphoreSlim automaticGate = new(1, 1);
    private static DateTimeOffset lastAutomaticAttempt;

    public static async Task<DesktopUpdateInfo?> CheckWhenDueAsync(CancellationToken cancellationToken = default)
    {
        if (!await automaticGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return null;
        try
        {
            var store = new DesktopPreferencesStore();
            DesktopPreferences preferences = store.Load();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (!preferences.AutoCheckForUpdates || IsRecentAttempt(lastAutomaticAttempt, now) ||
                (DateTimeOffset.TryParse(preferences.LastUpdateCheckUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset saved) &&
                    IsRecentAttempt(saved, now))) return null;
            lastAutomaticAttempt = now;
            DesktopUpdateInfo result = await CheckAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // The store merges just the attempt timestamp with current
                // settings, including choices saved during the network request.
                preferences.LastUpdateCheckUtc = now.ToString("O", CultureInfo.InvariantCulture);
                store.Save(preferences);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException)
            { /* Keep the check result if its optional timestamp cannot be written. */ }
            return result;
        }
        finally { automaticGate.Release(); }
    }

    private static bool IsRecentAttempt(DateTimeOffset value, DateTimeOffset now) => value <= now && now - value < TimeSpan.FromDays(1);

    public static async Task<DesktopUpdateInfo> CheckAsync(CancellationToken cancellationToken = default)
    {
        string current = typeof(DesktopUpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? typeof(DesktopUpdateService).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        return await CheckAsync(current, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<DesktopUpdateInfo> CheckAsync(string current, CancellationToken cancellationToken)
    {
        if (!await gate.WaitAsync(0, cancellationToken))
            return new(current, null, null, new Uri(ReleasePage), "An update check is already running. Try again when it finishes.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseEndpoint);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(current, null, null, new Uri(ReleasePage), $"Current version: {current}. GitHub does not report a published Snip Studio release.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw new InvalidDataException("The release response exceeded the 256 KB limit.");
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            byte[] bytes = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(bytes, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaximumResponseBytes) throw new InvalidDataException("The release response exceeded the 256 KB limit.");
                buffer.Write(bytes, 0, read);
            }
            using JsonDocument json = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
            return ParseLatestRelease(current, json.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(current, null, null, new Uri(ReleasePage), "The update service did not respond within 12 seconds. Current build: " + current + ". No update was downloaded."); }
        catch (Exception failure) when (failure is HttpRequestException or IOException or InvalidDataException or JsonException or KeyNotFoundException or InvalidOperationException)
        { return new(current, null, null, new Uri(ReleasePage), "Update information is unavailable. Current build: " + current + ". " + failure.Message + " No update was downloaded."); }
        finally { gate.Release(); }
    }

    internal static DesktopUpdateInfo ParseLatestRelease(string current, JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("draft", out JsonElement draft) || draft.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("prerelease", out JsonElement prerelease) || prerelease.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("tag_name", out JsonElement tagValue) || tagValue.ValueKind != JsonValueKind.String ||
            tagValue.GetString() is not string tag || ParseStableTag(tag) is not Version latest)
            return new(current, null, null, new Uri(ReleasePage), $"Current version: {current}. The published Snip Studio release could not be verified.");

        string releaseLink = $"{ReleasePage}/tag/{tag}";
        if (!HasString(release, "html_url", releaseLink) || !TryFindSetupDownload(release, tag, out Uri? setup, out DesktopUpdateInstaller? installer))
            return new(current, null, null, new Uri(ReleasePage), $"Current version: {current}. The published Snip Studio release or its installer link could not be verified.");

        DateTimeOffset? published = release.TryGetProperty("published_at", out JsonElement date) &&
            date.ValueKind == JsonValueKind.String && date.TryGetDateTimeOffset(out DateTimeOffset parsed) ? parsed.ToUniversalTime() : null;
        string message = $"Current version: {current}. Latest published Snip Studio release: {tag}" +
            (published is DateTimeOffset dateTime ? $", published {dateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}." : ".");
        bool newer = ParseStableTag("v" + current) is Version installed && latest > installed;
        return new(current, tag, published, new Uri(releaseLink), message, newer, newer ? setup : null)
        {
            Installer = newer ? installer : null
        };
    }

    private static bool TryFindSetupDownload(JsonElement release, string tag, out Uri? setup, out DesktopUpdateInstaller? installer)
    {
        setup = null;
        installer = null;
        if (!release.TryGetProperty("assets", out JsonElement assets) ||
            assets.ValueKind != JsonValueKind.Array || assets.GetArrayLength() is 0 or > 64) return false;
        string setupName = $"SnipStudio-{tag[1..]}-Setup.exe";
        string expected = $"{ReleasePage}/download/{tag}/{setupName}";
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) return false;
            if (!HasString(asset, "name", setupName)) continue;
            if (setup is not null || !HasString(asset, "state", "uploaded") || !HasString(asset, "browser_download_url", expected)) return false;
            setup = new Uri(expected);
            if (asset.TryGetProperty("size", out JsonElement size) && size.ValueKind == JsonValueKind.Number &&
                size.TryGetInt64(out long length) && length is > 0 and <= MaximumInstallerBytes &&
                asset.TryGetProperty("digest", out JsonElement hash) && hash.ValueKind == JsonValueKind.String &&
                hash.GetString() is string digest && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
                digest.Length == 71 && digest[7..].All(char.IsAsciiHexDigit))
                installer = new(setup, setupName, length, digest[7..].ToUpperInvariant());
        }
        return setup is not null;
    }

    internal static Task<string> DownloadInstallerAsync(DesktopUpdateInstaller installer, IProgress<int> progress, CancellationToken cancellationToken)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local))
            throw new IOException("Windows did not provide a local folder for the installer download.");
        return DownloadInstallerAsync(installer, Path.Combine(local, "SnipStudio", "Updates"), progress, cancellationToken);
    }

    internal static Task<string> DownloadInstallerAsync(DesktopUpdateInstaller installer, string directory, IProgress<int>? progress,
        CancellationToken cancellationToken) =>
        DownloadInstallerAsync(installer, client, directory,
            path => DesktopExecutableTrust.VerifySignedTimestampedExecutable(path, requireAutomationForge: true), progress, cancellationToken);

    internal static async Task<string> DownloadInstallerAsync(DesktopUpdateInstaller installer, HttpClient transport,
        string directory, Action<string> verifySignature, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        CancellationToken token = timeout.Token;
        token.ThrowIfCancellationRequested();
        string dataDirectory = Path.GetDirectoryName(directory) ?? throw new ArgumentException("An update data folder is required.", nameof(directory));
        EnsurePlainDirectory(dataDirectory);
        EnsurePlainDirectory(directory);
        string destination = Path.Combine(directory, installer.FileName);
        string stagingDirectory = Path.Combine(directory, ".staging-" + Guid.NewGuid().ToString("N"));
        string partial = Path.Combine(stagingDirectory, "download.part");
        string staged = Path.Combine(stagingDirectory, installer.FileName);
        bool stagingOwned = false;
        string internetMark = $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl={installer.Uri.AbsoluteUri}\r\n";
        try
        {
            if (File.Exists(destination))
            {
                if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The existing installer path is redirected.");
                await using var existing = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                if (existing.Length != installer.Length ||
                    !File.Exists(destination + ":Zone.Identifier") ||
                    !string.Equals(await File.ReadAllTextAsync(destination + ":Zone.Identifier", token).ConfigureAwait(false), internetMark, StringComparison.Ordinal) ||
                    !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(existing, token).ConfigureAwait(false)), installer.Sha256, StringComparison.Ordinal))
                    throw new UpdateInstallerConflictException(destination);
                await Task.Run(() => verifySignature(destination), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return destination;
            }

            EnsurePlainDirectory(stagingDirectory);
            stagingOwned = true;
            using HttpResponseMessage response = await GetInstallerResponseAsync(transport, installer.Uri, token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != installer.Length)
                throw new IOException("The download response does not match the published installer size.");
            await using Stream content = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                long written = 0;
                int reported = 0;
                int count;
                while ((count = await content.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    written += count;
                    if (written > installer.Length)
                        throw new IOException("The installer download is larger than expected.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    int percent = (int)(written * 100 / installer.Length);
                    if (percent >= reported + 5 && percent < 100)
                    {
                        progress?.Report(percent);
                        reported = percent;
                    }
                }
                if (written != installer.Length || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), installer.Sha256, StringComparison.Ordinal))
                    throw new IOException("The download did not match the published installer checksum.");
            }

            token.ThrowIfCancellationRequested();
            File.Move(partial, staged, overwrite: false);
            await Task.Run(() => verifySignature(staged), token).ConfigureAwait(false);
            // Retain Windows internet-origin handling when File Explorer opens the download.
            await File.WriteAllTextAsync(staged + ":Zone.Identifier", internetMark, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(staged, destination, overwrite: false);
            }
            catch (IOException failure) when (File.Exists(destination))
            {
                throw new UpdateInstallerConflictException(destination, failure);
            }
            return destination;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The installer download did not finish within 10 minutes.");
        }
        finally
        {
            try
            {
                if (stagingOwned && Directory.Exists(stagingDirectory) &&
                    (File.GetAttributes(stagingDirectory) & FileAttributes.ReparsePoint) == 0)
                {
                    File.Delete(partial);
                    File.Delete(staged);
                    Directory.Delete(stagingDirectory);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<HttpResponseMessage> GetInstallerResponseAsync(HttpClient transport, Uri url, CancellationToken token)
    {
        for (int redirect = 0; redirect <= 2; redirect++)
        {
            HttpResponseMessage response = await transport.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
                return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect) ||
                    response.Headers.Location is not { IsAbsoluteUri: true } next ||
                    next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                    !string.Equals(next.IdnHost, "release-assets.githubusercontent.com", StringComparison.Ordinal))
                    throw new HttpRequestException("GitHub could not provide the official installer download.", null, response.StatusCode);
                url = next;
            }
        }
        throw new HttpRequestException("The installer download exceeded GitHub's expected redirects.");
    }

    private static void EnsurePlainDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The installer download folder is redirected.");
    }

    private static bool HasString(JsonElement item, string key, string expected) =>
        item.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String &&
        string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    private static Version? ParseStableTag(string tag)
    {
        if (tag.Length is < 6 or > 30 || tag[0] != 'v') return null;
        string number = tag[1..];
        string[] components = number.Split('.');
        if (components.Length != 3 || components.Any(part => part.Length is < 1 or > 9 || !part.All(char.IsAsciiDigit))) return null;
        return Version.TryParse(number, out Version? version) && tag == "v" + version.ToString(3) ? version : null;
    }

    private static HttpClient CreateClient()
    {
        var result = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        result.DefaultRequestHeaders.UserAgent.ParseAdd("SnipStudio/0.7 (Automation-Forge; release-check)");
        return result;
    }
}
