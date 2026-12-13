using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForceBond.Updates;

// Where the Roleplay product comes from. Kept in an embedded file so the feed, key and server can change without code changes.
internal sealed record RoleplaySource(string Product, string ManifestUrl, string PublicKeyPem, string Server)
{
    public bool Enabled => Product == "roleplay" && !string.IsNullOrWhiteSpace(ManifestUrl) && !string.IsNullOrWhiteSpace(PublicKeyPem);
    public static RoleplaySource Parse(byte[] json) =>
        JsonSerializer.Deserialize<RoleplaySource>(json, UpdateFiles.Json) ?? throw new InvalidDataException("Invalid Roleplay feed configuration.");
    // host:port, host being a DNS name or IPv4 address.
    public static bool ValidServer(string? value) =>
        value is not null && Regex.IsMatch(value, @"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?:[0-9]{1,5}$") &&
        int.Parse(value[(value.LastIndexOf(':') + 1)..]) is >= 1 and <= 65535;
}

// The Roleplay install. It lives in its own folder tree and never touches the Co-op folders (KOTOR2_Coop) or the launcher itself.
// Layout under Root: Updates/version-<guid>/ (a full package), current.json, previous.json, pending.json, install.lock,
// patch-history.json. Players' data is in UserData/, which an update never replaces.
internal sealed class RoleplayStore(string root)
{
    public const long MaxPackage = 4L * 1024 * 1024 * 1024;
    public const long MaxExpanded = 8L * 1024 * 1024 * 1024;
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ForceBond-Roleplay");
    public string Root { get; } = Path.GetFullPath(root);
    public string UpdateRoot => Path.Combine(Root, "Updates");
    public string UserData => Path.Combine(Root, "UserData");
    public string LogPath => Path.Combine(Root, "roleplay.log");
    public string HistoryPath => Path.Combine(Root, "patch-history.json");
    public string SettingsPath => Path.Combine(Root, "roleplay-settings.json");

    // Roleplay files are all ours, so any safe relative path is allowed. Nothing else about a path is trusted.
    public static string SafePath(string name)
    {
        string normalized = name.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (normalized.Length > 220 || parts.Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ') ||
            p.Any(c => c < 32 || ":*?\"<>|".Contains(c)) || Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("Unsafe update path: " + name);
        return normalized;
    }

    public static void Validate(ReleaseManifest m)
    {
        if (m.Product != "roleplay") throw new InvalidDataException("This release is not a Roleplay release.");
        if (m.Schema != 1 || m.Files is null || m.Files.Length is < 3 or > 20000 || m.PackageSize is <= 0 or > MaxPackage ||
            m.Notes is null || m.Notes.Length > 12000 || !Regex.IsMatch(m.PackageSha256 ?? "", "^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("Invalid update manifest.");
        UpdateFiles.VersionOf(m.Version); UpdateFiles.Https(m.PackageUrl);
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long size = 0;
        foreach (var f in m.Files)
        {
            if (!unique.Add(SafePath(f.Path)) || f.Size < 0 || f.Size > MaxExpanded || !Regex.IsMatch(f.Sha256 ?? "", "^[a-fA-F0-9]{64}$"))
                throw new InvalidDataException("Invalid update file list.");
            size = checked(size + f.Size);
        }
        // Launcher and Co-op files can never be part of a Roleplay package.
        if (unique.Any(p => p.StartsWith("ForceBond", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Support/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Engine/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A Roleplay package cannot contain launcher or Co-op files.");
        if (size > MaxExpanded || !unique.Contains("OdysseyMP.exe") || !unique.Contains("shaderpack.erf") || !unique.Any(p => p.StartsWith("modroot/", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Incomplete Roleplay package.");
    }

    // A Roleplay manifest lists every file, so it may be larger than Co-op's (20,000 files is about 3 MB of JSON).
    public const int MaxManifest = 8 * 1024 * 1024;
    public static ReleaseManifest Verify(SignedRelease signed, string publicKey) => UpdateFiles.VerifyWith(signed, publicKey, Validate, MaxManifest);

    private void Prepare() { Directory.CreateDirectory(UpdateRoot); UpdateFiles.NoLinks(Root); }

    public record Installed(string Folder, string Path, ReleaseManifest Manifest);

    // Returns the verified installed release, or null when nothing is installed. Hashes every file, so callers cache the result.
    public Installed? ResolveCurrent(string publicKey)
    {
        UpdateFiles.NoLinks(UpdateRoot);
        string pointer = System.IO.Path.Combine(UpdateRoot, "current.json");
        if (!File.Exists(pointer)) return null;
        var current = UpdateFiles.Read<CurrentRelease>(pointer);
        if (!Regex.IsMatch(current.Folder, @"^version-[0-9a-f]{32}$")) throw new InvalidDataException("Invalid installed update path.");
        var manifest = Verify(current.Release, publicKey);
        string folder = System.IO.Path.Combine(UpdateRoot, current.Folder); UpdateFiles.NoLinks(folder);
        foreach (var file in manifest.Files)
        {
            string path = System.IO.Path.Combine(folder, SafePath(file.Path).Replace('/', System.IO.Path.DirectorySeparatorChar));
            UpdateFiles.NoLinks(System.IO.Path.GetDirectoryName(path)!);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length != file.Size || !UpdateFiles.SameHash(UpdateFiles.Hash(path), file.Sha256))
                throw new InvalidDataException("Installed Roleplay file failed verification: " + file.Path);
        }
        return new Installed(current.Folder, folder, manifest);
    }

    public static void ThrowIfNotNewer(ReleaseManifest installed, ReleaseManifest offered)
    {
        if (UpdateFiles.VersionOf(installed.Version) >= UpdateFiles.VersionOf(offered.Version)) throw new IOException("This version is already installed or an older update was offered.");
    }

    // Installs a downloaded package: verifies it, extracts it to a new folder beside the old one, switches over, checks the result
    // and rolls back to the previous folder if anything fails. The running game is never touched.
    public Installed Install(string zip, SignedRelease signed, string publicKey)
    {
        var manifest = Verify(signed, publicKey);
        Prepare();
        using var gate = new FileStream(System.IO.Path.Combine(UpdateRoot, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!UpdateFiles.RecoverInterrupted(UpdateRoot)) throw new IOException("Another update is active.");
        var existing = ResolveCurrentOrNull(publicKey);
        if (existing is not null) ThrowIfNotNewer(existing.Manifest, manifest);
        string folder = "version-" + Guid.NewGuid().ToString("N"), destination = System.IO.Path.Combine(UpdateRoot, folder);
        try { UpdateFiles.ExtractVerified(zip, destination, manifest, SafePath); }
        catch { TryDelete(destination); throw; }
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        UpdateFiles.BeginActivation(UpdateRoot, new CurrentRelease(folder, signed), Environment.ProcessId, self.StartTime.ToUniversalTime().Ticks);
        try
        {
            var result = ResolveCurrent(publicKey) ?? throw new IOException("The new Roleplay version did not activate.");
            UpdateFiles.FinishActivation(UpdateRoot);
            AppendHistory(manifest);
            Sweep();
            return result;
        }
        catch
        {
            if (File.Exists(System.IO.Path.Combine(UpdateRoot, "pending.json"))) UpdateFiles.RollbackActivation(UpdateRoot);
            TryDelete(destination);
            throw;
        }
    }

    public Installed? ResolveCurrentSafe(string publicKey) => ResolveCurrentOrNull(publicKey);
    private Installed? ResolveCurrentOrNull(string publicKey)
    {
        try { return ResolveCurrent(publicKey); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException or FormatException) { return null; } // a damaged install can always be replaced
    }

    // Finishes or undoes an update that was cut short (for example by a power cut). Safe to call at every start.
    public void Recover() { if (Directory.Exists(UpdateRoot)) { using var gate = new FileStream(System.IO.Path.Combine(UpdateRoot, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); UpdateFiles.RecoverInterrupted(UpdateRoot); } }

    // Keeps the current and previous versions; removes older version folders and stale downloads.
    public void Sweep()
    {
        try
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in new[] { "current.json", "previous.json" })
            {
                string pointer = System.IO.Path.Combine(UpdateRoot, name);
                if (File.Exists(pointer)) keep.Add(UpdateFiles.Read<CurrentRelease>(pointer).Folder);
            }
            foreach (string path in Directory.EnumerateDirectories(UpdateRoot))
                if (Regex.IsMatch(System.IO.Path.GetFileName(path), "^version-[0-9a-f]{32}$") && !keep.Contains(System.IO.Path.GetFileName(path))) TryDelete(path);
            string downloads = System.IO.Path.Combine(UpdateRoot, "downloads");
            if (Directory.Exists(downloads)) foreach (string path in Directory.EnumerateDirectories(downloads)) TryDelete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public sealed record HistoryEntry(string Version, string Date, string Notes);
    public HistoryEntry[] History()
    {
        try { return File.Exists(HistoryPath) ? JsonSerializer.Deserialize<HistoryEntry[]>(File.ReadAllBytes(HistoryPath), UpdateFiles.Json) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return []; }
    }
    private void AppendHistory(ReleaseManifest m)
    {
        var list = History().Where(h => h.Version != m.Version).Append(new HistoryEntry(m.Version, DateTime.UtcNow.ToString("yyyy-MM-dd"), m.Notes))
            .OrderByDescending(h => UpdateFiles.VersionOf(h.Version)).ToArray();
        UpdateFiles.WriteAtomic(HistoryPath, list);
    }

    // Feed and download. A plain client: no Discord sign-in and no beta gate for Roleplay.
    public static HttpClient Client()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ForceBond-Launcher/1.0");
        return client;
    }
    public static async Task<SignedRelease> FetchManifestAsync(HttpClient client, string url, CancellationToken token)
    {
        UpdateFiles.Https(url);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != "https") throw new IOException("Update download left HTTPS.");
        if (response.Content.Headers.ContentLength > MaxManifest * 2L) throw new IOException("Update manifest too large.");
        using var buffer = new MemoryStream();
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        {
            byte[] chunk = new byte[81920]; int read;
            while ((read = await input.ReadAsync(chunk, token)) != 0)
            {
                if (buffer.Length + read > MaxManifest * 2L) throw new IOException("Update manifest too large.");
                buffer.Write(chunk, 0, read);
            }
        }
        return JsonSerializer.Deserialize<SignedRelease>(buffer.ToArray(), UpdateFiles.Json) ?? throw new IOException("Empty update response.");
    }
    public static async Task DownloadAsync(HttpClient client, ReleaseManifest manifest, string zip, Action<long, long>? progress, CancellationToken token)
    {
        using var response = await client.GetAsync(manifest.PackageUrl, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != "https") throw new IOException("Update download left HTTPS.");
        if (response.Content.Headers.ContentLength is long length && length != manifest.PackageSize) throw new IOException("Package size does not match.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        byte[] buffer = new byte[81920]; long received = 0; int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            received += count;
            if (received > manifest.PackageSize) throw new IOException("Update package exceeds its signed size.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            progress?.Invoke(received, manifest.PackageSize);
        }
        if (received != manifest.PackageSize) throw new IOException("Downloaded package is incomplete.");
    }
    public string NewDownloadFolder()
    {
        Prepare(); string dir = System.IO.Path.Combine(UpdateRoot, "downloads", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir); return dir;
    }
}
