using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using SnipStudio.WinUI.Backend;

namespace SnipStudio.WinUI;

[Flags]
public enum FileToolbarActions
{
    None = 0,
    Open = 1,
    RecentFiles = 2,
    Paste = 4,
    Save = 8,
    CopyImage = 16,
    Share = 32,
    SaveAs = 64,
    Redact = 128,
    Print = 256,
    Default = Open | RecentFiles | Paste | Save | CopyImage | Share,
    All = Default | SaveAs | Redact | Print
}

/// <summary>Snip Studio preferences stored in the current JSON profile.</summary>
public sealed class DesktopPreferences
{
    public string Theme { get; set; } = "System";
    public uint InkArgb { get; set; } = 0xFFE24046;
    public uint HighlighterArgb { get; set; } = 0xFFFFDD35;
    public double StrokeWidth { get; set; } = 3;
    public float? HighlighterWidth { get; set; }
    public float? ShapeWidth { get; set; }
    public int PenOpacityPercent { get; set; } = 100;
    public int HighlighterAlpha { get; set; } = 80;
    public string HighlightMode { get; set; } = "Text";
    public int EraserSize { get; set; } = 12;
    public bool SquareEraser { get; set; }
    public bool PartialEraser { get; set; }
    public int CaptureDelaySeconds { get; set; }
    public bool RememberCaptureDelay { get; set; } = true;
    public bool CaptureInNewWindow { get; set; }
    public bool AskSaveEditedScreenshots { get; set; } = true;
    public bool AddScreenshotBorder { get; set; }
    public uint ScreenshotBorderArgb { get; set; } = 0xFF4DA3FF;
    public int ScreenshotBorderWidth { get; set; } = 2;
    public bool UseHdrColorCorrection { get; set; }
    public bool HideTaskbars { get; set; } = true;
    public bool KeepPrimaryTaskbarVisible { get; set; } = true;
    public bool ShowScrollStripOutline { get; set; } = true;
    public bool RequireCtrlForWheelZoom { get; set; } = true;
    public bool ResizeToSnip { get; set; } = true;
    public bool StartCompact { get; set; } = true;
    public bool ShowTooltips { get; set; } = true;
    public string AnnotationToolbarPosition { get; set; } = "Top";
    public FileToolbarActions MainToolbarActions { get; set; } = FileToolbarActions.Default;
    public bool DefaultMicrophone { get; set; } = true;
    public bool DefaultSystemAudio { get; set; } = true;
    public string DefaultMicrophoneDeviceId { get; set; } = "";
    public string DefaultSystemAudioDeviceId { get; set; } = "";
    public bool AutoCopyRecordingChanges { get; set; } = true;
    public bool AutoSaveOriginalRecordings { get; set; } = true;
    public bool AskSaveEditedRecordings { get; set; } = true;
    public bool HotkeysEnabled { get; set; }
    public bool UsePrintScreen { get; set; }
    public bool KeepShortcutsAfterClose { get; set; }
    public bool KeepRunningInTray { get; set; }
    public bool StartupWithWindows { get; set; }
    public bool AutoCheckForUpdates { get; set; } = true;
    public string LastUpdateCheckUtc { get; set; } = "";
    public string EditorApplicationPath { get; set; } = "";
    public CaptureKind LastScreenshotCaptureKind { get; set; } = CaptureKind.Rectangle;
    public bool LastScreenshotScrolling { get; set; }
    public uint[] RecentInkColors { get; set; } = [];
    public string LastSaveFolder { get; set; } = "";
    public bool UseConfiguredTranslationServer { get; set; }
    public string TranslationServerAddress { get; set; } = "";
    public string TranslationSourceLanguage { get; set; } = "";
    public string TranslationTargetLanguage { get; set; } = "";
    public bool AutoCopyCaptures { get; set; } = true;
    public bool AutoSaveOriginalCaptures { get; set; }
    // Deserializing or cloning a profile with saved locations must not
    // resolve redirected Windows folders while holding the settings mutex.
    private string? screenshotFolder, recordingFolder;
    public string ScreenshotFolder { get => screenshotFolder ??= DefaultScreenshotFolder(); set => screenshotFolder = value; }
    public string RecordingFolder { get => recordingFolder ??= DefaultRecordingFolder(); set => recordingFolder = value; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalSettings { get; set; }

    public DesktopPreferences Clone() => JsonSerializer.Deserialize<DesktopPreferences>(JsonSerializer.Serialize(this))!;

    private static string DefaultScreenshotFolder() => Path.Combine(
        DefaultMediaRoot(Environment.SpecialFolder.MyPictures, "Pictures"), "Screenshots");

    private static string DefaultRecordingFolder() => Path.Combine(
        DefaultMediaRoot(Environment.SpecialFolder.MyVideos, "Videos"), "Screen Recordings");

    private static string DefaultMediaRoot(Environment.SpecialFolder folder, string fallback)
    {
        string path = Environment.GetFolderPath(folder);
        return string.IsNullOrEmpty(path)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback)
            : path;
    }

    internal void Normalize()
    {
        Theme = Theme switch { "Light" => "Light", "Dark" => "Dark", _ => "System" };
        StrokeWidth = double.IsFinite(StrokeWidth) ? Math.Clamp(StrokeWidth, 1, 100) : 3;
        HighlighterWidth = HighlighterWidth is float marker && float.IsFinite(marker) ? Math.Clamp(marker, 1, 100) : null;
        ShapeWidth = ShapeWidth is float shape && float.IsFinite(shape) ? Math.Clamp(shape, 1, 100) : null;
        PenOpacityPercent = Math.Clamp(PenOpacityPercent, 1, 100);
        HighlighterAlpha = Math.Clamp(HighlighterAlpha, 3, 255);
        if (HighlightMode is not ("Text" or "Block" or "Freehand")) HighlightMode = "Text";
        EraserSize = Math.Clamp(EraserSize, 4, 100);
        CaptureDelaySeconds = Math.Clamp(CaptureDelaySeconds, 0, 10);
        ScreenshotBorderWidth = Math.Clamp(ScreenshotBorderWidth, 1, 20);
        AnnotationToolbarPosition = AnnotationToolbarPosition switch
        {
            "Right" => "Right", "Bottom" => "Bottom", "Left" => "Left", _ => "Top"
        };
        MainToolbarActions &= FileToolbarActions.All;
        DefaultMicrophoneDeviceId ??= "";
        DefaultSystemAudioDeviceId ??= "";
        LastUpdateCheckUtc ??= "";
        EditorApplicationPath ??= "";
        if (LastScreenshotCaptureKind != CaptureKind.Rectangle) LastScreenshotScrolling = false;
        if (!Enum.IsDefined(LastScreenshotCaptureKind)) LastScreenshotCaptureKind = CaptureKind.Rectangle;
        RecentInkColors = (RecentInkColors ?? []).Distinct().Take(8).ToArray();
        LastSaveFolder ??= "";
        TranslationServerAddress ??= "";
        TranslationSourceLanguage ??= "";
        TranslationTargetLanguage ??= "";
        if (string.IsNullOrWhiteSpace(ScreenshotFolder)) ScreenshotFolder = DefaultScreenshotFolder();
        if (string.IsNullOrWhiteSpace(RecordingFolder)) RecordingFolder = DefaultRecordingFolder();
    }
}

// A null value means this control wasn't touched. Merge only edits, even when
// different editor windows change tools during the same slider gesture.
internal readonly record struct DrawingChoices(float? PenWidth = null, float? MarkerWidth = null, float? ShapeWidth = null,
    int? PenOpacity = null, int? MarkerAlpha = null, string? Mode = null, int? EraserSize = null,
    bool? Square = null, bool? Partial = null)
{
    internal static DrawingChoices From(DesktopPreferences p) =>
        new((float)p.StrokeWidth, p.HighlighterWidth ?? (float)p.StrokeWidth, p.ShapeWidth ?? (float)p.StrokeWidth,
            p.PenOpacityPercent, p.HighlighterAlpha, p.HighlightMode, p.EraserSize, p.SquareEraser, p.PartialEraser);

    internal DrawingChoices Collect(DrawingChoices before, DrawingChoices after) => new(
        before.PenWidth != after.PenWidth ? after.PenWidth : PenWidth,
        before.MarkerWidth != after.MarkerWidth ? after.MarkerWidth : MarkerWidth,
        before.ShapeWidth != after.ShapeWidth ? after.ShapeWidth : ShapeWidth,
        before.PenOpacity != after.PenOpacity ? after.PenOpacity : PenOpacity,
        before.MarkerAlpha != after.MarkerAlpha ? after.MarkerAlpha : MarkerAlpha,
        before.Mode != after.Mode ? after.Mode : Mode,
        before.EraserSize != after.EraserSize ? after.EraserSize : EraserSize,
        before.Square != after.Square ? after.Square : Square,
        before.Partial != after.Partial ? after.Partial : Partial);

    internal void Apply(DesktopPreferences p)
    {
        if (PenWidth is float width)
        {
            // Old profiles had one width for every tool. Keep the marker and
            // shape widths they inherited before changing the pen alone.
            p.HighlighterWidth ??= (float)p.StrokeWidth;
            p.ShapeWidth ??= (float)p.StrokeWidth;
            p.StrokeWidth = width;
        }
        p.HighlighterWidth = MarkerWidth ?? p.HighlighterWidth;
        p.ShapeWidth = ShapeWidth ?? p.ShapeWidth;
        p.PenOpacityPercent = PenOpacity ?? p.PenOpacityPercent;
        p.HighlighterAlpha = MarkerAlpha ?? p.HighlighterAlpha;
        p.HighlightMode = Mode ?? p.HighlightMode;
        p.EraserSize = EraserSize ?? p.EraserSize;
        p.SquareEraser = Square ?? p.SquareEraser;
        p.PartialEraser = Partial ?? p.PartialEraser;
    }
}

/// <summary>Bounded, atomic local persistence; recent paths never leave this PC.</summary>
public sealed class DesktopPreferencesStore
{
    private const int MaximumBytes = 1024 * 1024;
    private static readonly int[] ReplaceConflictDelaysMilliseconds = { 10, 20, 40, 80, 160 };
    private static readonly JsonSerializerOptions ReadOptions = new() { MaxDepth = 32 };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private readonly object gate = new();
    private readonly string path;
    private readonly string? legacyPath;
    private readonly string mutexName;
    private Envelope current = new();
    private DesktopPreferences baselinePreferences = new();
    private bool loaded;
    private bool primaryReadable;
    private bool recentPathsCanonical;
    public string? LoadWarning { get; private set; }

    public DesktopPreferencesStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SnipStudio", "preferences.json"),
        LegacySettingsImport.DefaultPath) { }

    public DesktopPreferencesStore(string settingsPath) : this(settingsPath, null) { }

    internal DesktopPreferencesStore(string settingsPath, string? legacySettingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        if (!Path.IsPathFullyQualified(settingsPath)) throw new ArgumentException("The settings path must be absolute.", nameof(settingsPath));
        if (legacySettingsPath is not null && !Path.IsPathFullyQualified(legacySettingsPath))
            throw new ArgumentException("The legacy settings path must be absolute.", nameof(legacySettingsPath));
        path = Path.GetFullPath(settingsPath);
        legacyPath = legacySettingsPath;
        mutexName = "Local\\SnipStudio.Settings." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }

    public DesktopPreferences Load()
    {
        lock (gate)
        {
            if (!loaded)
            {
                using IDisposable fileLock = LockFile();
                EnsureLoaded();
            }
            else baselinePreferences = current.Preferences.Clone();
            return current.Preferences.Clone();
        }
    }

    private void EnsureLoaded()
    {
        if (loaded) return;
        // A sharing or access error must leave this store retryable. Only
        // missing or invalid data is eligible for recovery or defaults.
        var primary = TryLoad(path);
        primaryReadable = primary != null;
        if (primary != null) current = primary;
        else
        {
            bool hasPrimary = !IsAbsent(path);
            var backup = TryLoad(path + ".bak");
            current = backup ?? new Envelope();
            if (hasPrimary || backup != null || !IsAbsent(path + ".bak"))
                LoadWarning = backup != null ? "Settings were recovered from the last saved backup. Review them before saving." : "Saved settings could not be read. Defaults are active; the existing file has been kept.";
            else if (legacyPath is not null)
                ImportPreviousSettings(legacyPath);
        }
        NormalizeLoaded(current);
        baselinePreferences = current.Preferences.Clone();
        loaded = true;
    }

    private void ImportPreviousSettings(string sourcePath)
    {
        try
        {
            // File.Exists suppresses access errors. Migrate only when both
            // stable JSON paths are known to be absent under the writer lease.
            if (!IsAbsent(path) || !IsAbsent(path + ".bak") || IsAbsent(sourcePath)) return;
            var imported = new Envelope
            {
                Preferences = LegacySettingsImport.Import(sourcePath, new DesktopPreferences(), firstLaunch: true)
            };
            imported.Preferences.Normalize();
            Write(imported, createOnly: true);
            current = imported;
            LoadWarning = "Previous Snip Studio settings were carried forward. Review keyboard shortcuts in Settings.";
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            LoadWarning = "Previous settings could not be carried forward. The original settings file was kept. Use Import previous settings in Settings to try again.";
        }
    }

    private static bool IsAbsent(string candidate)
    {
        try { _ = File.GetAttributes(candidate); return false; }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException) { return true; }
    }

    public IReadOnlyList<string> RecentPaths
    {
        get
        {
            lock (gate)
            {
                using IDisposable fileLock = LockFile();
                current = ReadLatest();
                // Refreshing history must not silently reset the baseline of
                // an open Settings draft in this window.
                return current.RecentPaths.ToArray();
            }
        }
    }

    public void Save(DesktopPreferences preferences) => SaveAndRead(preferences);

    internal DesktopPreferences SaveAndRead(DesktopPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        lock (gate)
        {
            DesktopPreferences copy = preferences.Clone();
            copy.Normalize();
            using IDisposable fileLock = LockFile();
            Envelope latest = ReadLatest();
            // A second editor can save unrelated preferences while this dialog
            // is open. Apply only fields changed from our loaded baseline.
            JsonObject baseline = JsonSerializer.SerializeToNode(baselinePreferences)!.AsObject();
            JsonObject incoming = JsonSerializer.SerializeToNode(copy)!.AsObject();
            JsonObject merged = JsonSerializer.SerializeToNode(latest.Preferences)!.AsObject();
            // Scrolling and plain rectangles share a shape. Merge the pair as
            // one choice so a concurrent shape change cannot split the mode.
            bool modeChanged = copy.LastScreenshotCaptureKind != baselinePreferences.LastScreenshotCaptureKind ||
                copy.LastScreenshotScrolling != baselinePreferences.LastScreenshotScrolling;
            foreach (var property in incoming)
            {
                bool modeField = property.Key is nameof(DesktopPreferences.LastScreenshotCaptureKind)
                    or nameof(DesktopPreferences.LastScreenshotScrolling);
                if ((modeChanged && modeField) || !baseline.TryGetPropertyValue(property.Key, out JsonNode? old) ||
                    !JsonNode.DeepEquals(old, property.Value))
                    merged[property.Key] = property.Value?.DeepClone();
            }
            copy = merged.Deserialize<DesktopPreferences>()!;
            copy.Normalize();
            Envelope next = new() { Preferences = copy, RecentPaths = latest.RecentPaths.ToList(), AdditionalData = latest.AdditionalData };
            Write(next);
            current = next;
            baselinePreferences = copy.Clone();
            LoadWarning = null;
            return copy.Clone();
        }
    }

    public void AddRecent(string filePath)
    {
        string normalized = NormalizePath(filePath) ?? throw new ArgumentException("Recent snips require an absolute image, PDF or recording path.", nameof(filePath));
        lock (gate)
        {
            using IDisposable fileLock = LockFile();
            Envelope latest = ReadLatest();
            // Only a fresh, valid primary can prove there is nothing to
            // publish. A recased path, repaired list or recovery still writes.
            if (primaryReadable && recentPathsCanonical && latest.RecentPaths.Count > 0 &&
                string.Equals(latest.RecentPaths[0], normalized, StringComparison.Ordinal))
            {
                current = latest;
                return;
            }
            var recent = latest.RecentPaths.Where(item => !string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            recent.Insert(0, normalized);
            Envelope next = new() { Preferences = latest.Preferences, RecentPaths = recent.Take(32).ToList(), AdditionalData = latest.AdditionalData };
            Write(next);
            current = next;
        }
    }

    internal void RememberDrawingChoices(DrawingChoices changes)
    {
        if (changes == default) return;
        lock (gate)
        {
            using IDisposable fileLock = LockFile();
            var latest = ReadLatest();
            var next = latest.Preferences.Clone();
            changes.Apply(next);
            next.Normalize();
            if (DrawingChoices.From(next) == DrawingChoices.From(latest.Preferences)) return;
            var updated = new Envelope { Preferences = next, RecentPaths = latest.RecentPaths, AdditionalData = latest.AdditionalData };
            Write(updated);
            current = updated;
        }
    }

    public DesktopPreferences RememberInk(uint argb, bool updatePen, bool updateHighlighter)
    {
        lock (gate)
        {
            using IDisposable fileLock = LockFile();
            Envelope latest = ReadLatest();
            DesktopPreferences next = latest.Preferences.Clone();
            next.RecentInkColors = latest.Preferences.RecentInkColors.Where(color => color != argb).Prepend(argb).Take(8).ToArray();
            if (updatePen) next.InkArgb = argb;
            if (updateHighlighter) next.HighlighterArgb = argb;
            if (!next.RecentInkColors.SequenceEqual(latest.Preferences.RecentInkColors) ||
                next.InkArgb != latest.Preferences.InkArgb || next.HighlighterArgb != latest.Preferences.HighlighterArgb)
            {
                var updated = new Envelope
                {
                    Preferences = next,
                    RecentPaths = latest.RecentPaths,
                    AdditionalData = latest.AdditionalData
                };
                Write(updated);
                current = updated;
                return next.Clone();
            }
            current = latest;
            return next;
        }
    }

    public void RememberLastSaveFolder(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!Path.IsPathFullyQualified(folder) || folder.Any(char.IsControl))
            throw new ArgumentException("The saved image folder must be absolute.", nameof(folder));
        string fullPath = Path.GetFullPath(folder);
        lock (gate)
        {
            using IDisposable fileLock = LockFile();
            Envelope latest = ReadLatest();
            if (string.Equals(latest.Preferences.LastSaveFolder, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                current = latest;
                return;
            }
            DesktopPreferences next = latest.Preferences.Clone();
            next.LastSaveFolder = fullPath;
            var updated = new Envelope
            {
                Preferences = next,
                RecentPaths = latest.RecentPaths,
                AdditionalData = latest.AdditionalData
            };
            Write(updated);
            current = updated;
        }
    }

    public void ClearRecent()
    {
        lock (gate)
        {
            using IDisposable fileLock = LockFile();
            Envelope latest = ReadLatest();
            Envelope next = new() { Preferences = latest.Preferences, AdditionalData = latest.AdditionalData };
            Write(next);
            current = next;
        }
    }

    private Envelope ReadLatest()
    {
        // All callers already hold the same named mutex. A first successful
        // load is the current snapshot, with this store's draft baseline set.
        // Recheck after recovery or an unsuccessful legacy import in case a
        // primary appeared while the import was trying to create it.
        if (!loaded)
        {
            EnsureLoaded();
            if (primaryReadable) return current;
        }
        // An unavailable reader is not corrupt data and cannot justify writing
        // an older in-memory envelope over a newer file. Save must surface that
        // error while keeping the draft; only missing/invalid JSON uses recovery.
        var latest = TryLoad(path);
        primaryReadable = latest != null;
        // Re-read the recoverable backup under the writer mutex as well. A
        // missing primary is not evidence that a newer backup can be ignored,
        // and an unreadable backup must not be replaced by stale defaults.
        latest ??= TryLoad(path + ".bak");
        if (latest == null) return current;
        NormalizeLoaded(latest);
        return latest;
    }

    private void NormalizeLoaded(Envelope value)
    {
        value.Preferences.Normalize();
        var recent = NormalizeRecent(value.RecentPaths);
        recentPathsCanonical = value.RecentPaths != null &&
            value.RecentPaths.SequenceEqual(recent, StringComparer.Ordinal);
        value.RecentPaths = recent;
    }

    private IDisposable LockFile()
    {
        // Readers and writers share this lease: ReplaceFile can briefly own
        // exclusive primary/backup handles while publishing, so delete sharing
        // alone cannot guarantee a fresh reader can open a coherent snapshot.
        var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        bool acquired;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Another Snip Studio window is saving settings. Try again; your changes have been kept.",
                new TimeoutException("The shared settings mutex was busy for two seconds."));
            return new MutexLease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    private void Write(Envelope next, bool createOnly = false)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(next, WriteOptions);
        if (bytes.Length > MaximumBytes) throw new IOException("Settings exceed the 1 MB limit; the saved file has been kept.");
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (createOnly)
            {
                // File.Move without overwrite also protects a primary published
                // by another writer between the check and this atomic move.
                if (!IsAbsent(path + ".bak"))
                    throw new IOException("A settings backup appeared while carrying forward previous settings.");
                File.Move(temporary, path);
            }
            else if (File.Exists(path))
            {
                // Keep an unreadable primary for diagnosis and retain any good
                // recovery backup rather than replacing it with corrupt bytes.
                if (!primaryReadable)
                    File.Copy(path, path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + ".json", overwrite: false);
                ReplaceWithSharingRetry(temporary, path, primaryReadable ? path + ".bak" : null);
            }
            else File.Move(temporary, path);
            primaryReadable = true;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void ReplaceWithSharingRetry(string source, string destination, string? backup)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(source, destination, backup);
                return;
            }
            catch (IOException error) when (attempt < ReplaceConflictDelaysMilliseconds.Length &&
                IsReplaceSharingConflict(error) && File.Exists(source) && File.Exists(destination))
            {
                // Keep the same flushed source, destination and backup. Windows
                // documents unchanged source/destination names for error 1175
                // and sharing/locking errors. A brief scanner/reader lease can
                // therefore be retried without delete/move/overwrite fallbacks.
                // The five waits total 310 ms; persistent conflicts still fail.
                Thread.Sleep(ReplaceConflictDelaysMilliseconds[attempt]);
            }
        }
    }

    private static bool IsReplaceSharingConflict(IOException error) => error.HResult is
        unchecked((int)0x80070020) or // ERROR_SHARING_VIOLATION
        unchecked((int)0x80070021) or // ERROR_LOCK_VIOLATION
        unchecked((int)0x80070497);   // ERROR_UNABLE_TO_REMOVE_REPLACED (1175)

    private static Envelope? TryLoad(string candidate)
    {
        try
        {
            // Replacement can rename an open reader safely while this handle
            // keeps its original bytes. In-place writers may not alter a JSON
            // snapshot during parsing; new atomic saves remain allowed.
            using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaximumBytes) return null;
            Envelope? decoded = JsonSerializer.Deserialize<Envelope>(stream, ReadOptions);
            return decoded?.Preferences is null ? null : decoded;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is JsonException or NotSupportedException) { return null; }
    }

    private static List<string> NormalizeRecent(IEnumerable<string>? paths)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paths is null) return result;
        int scanned = 0;
        foreach (string candidate in paths)
        {
            if (++scanned > 128) break;
            string? normalized = NormalizePath(candidate);
            if (normalized is not null && seen.Add(normalized)) result.Add(normalized);
            if (result.Count == 32) break;
        }
        return result;
    }

    private static string? NormalizePath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 32700 || !Path.IsPathFullyQualified(candidate) || candidate.IndexOfAny(new[] { '\0', '\r', '\n', '"' }) >= 0) return null;
        try
        {
            string fullPath = Path.GetFullPath(candidate);
            string extension = Path.GetExtension(fullPath).ToLowerInvariant();
            return extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".pdf"
                or ".mp4" or ".wmv" or ".mov" or ".avi" or ".m4v" or ".webm" or ".mkv" or ".snipstudio" ? fullPath : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private sealed class Envelope
    {
        public Envelope() { }
        [JsonRequired]
        public DesktopPreferences Preferences { get; set; } = new();
        public List<string> RecentPaths { get; set; } = new();
        [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalData { get; set; }
    }

    private sealed class MutexLease : IDisposable
    {
        private Mutex? mutex;
        internal MutexLease(Mutex mutex) { this.mutex = mutex; }
        public void Dispose()
        {
            Mutex? owned = Interlocked.Exchange(ref mutex, null);
            if (owned is null) return;
            try { owned.ReleaseMutex(); }
            finally { owned.Dispose(); }
        }
    }
}
