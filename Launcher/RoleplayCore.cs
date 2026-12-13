using System.Text.Json;
using System.Text.RegularExpressions;
using ForceBond.Updates;
using Microsoft.Win32;

namespace ForceBond.Launcher;

// Roleplay's own settings. They live in Roleplay's folder, never in the Co-op settings file.
internal sealed record RoleplaySettings(bool Selected = false, bool BorderlessFullscreen = false, string? K1Path = null, string? K2Path = null)
{
    public static RoleplaySettings Load(RoleplayStore store)
    {
        try { return File.Exists(store.SettingsPath) ? JsonSerializer.Deserialize<RoleplaySettings>(File.ReadAllBytes(store.SettingsPath), UpdateFiles.Json) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public void Save(RoleplayStore store) => UpdateFiles.WriteAtomic(store.SettingsPath, this);
}

internal enum SteamGame { Kotor1, Kotor2 }

// Finds and checks the two Steam games Roleplay needs.
internal static class SteamGames
{
    // App ids and folder names read from the Steam appmanifest files of the developer's own library (6 Dec 2026).
    public static int AppId(SteamGame game) => game == SteamGame.Kotor1 ? 32370 : 208580;
    public static string Folder(SteamGame game) => game == SteamGame.Kotor1 ? "swkotor" : "Knights of the Old Republic II";
    public static string Executable(SteamGame game) => game == SteamGame.Kotor1 ? "swkotor.exe" : "swkotor2.exe";
    public static string Name(SteamGame game) => game == SteamGame.Kotor1 ? "KOTOR I" : "KOTOR II";

    public static (string? SteamPath, string? SteamExe) SteamClient()
    {
        string? steamPath = null, steamExe = null;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            steamPath = (key?.GetValue("SteamPath") as string)?.Replace('/', Path.DirectorySeparatorChar);
            steamExe = (key?.GetValue("SteamExe") as string)?.Replace('/', Path.DirectorySeparatorChar);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
        if (steamExe is null || !File.Exists(steamExe))
            steamExe = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => Path.Combine(x, "Steam", "steam.exe")).FirstOrDefault(File.Exists);
        return (steamPath, steamExe);
    }

    // Every Steam library folder, from the Steam folder's libraryfolders.vdf.
    public static List<string> Libraries(params string?[] steamRoots)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in steamRoots) if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root)) libraries.Add(root);
        foreach (string root in libraries.ToArray())
        {
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (Match match in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"((?:\\\\.|[^\"])*?)\""))
                {
                    string path = match.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(path)) libraries.Add(path);
                }
            }
            catch (IOException) { }
        }
        return libraries.ToList();
    }

    public static string? Find(SteamGame game, IEnumerable<string> libraries)
    {
        foreach (string root in libraries)
        {
            if (!File.Exists(Path.Combine(root, "steamapps", $"appmanifest_{AppId(game)}.acf"))) continue;
            string candidate = Path.Combine(root, "steamapps", "common", Folder(game));
            if (File.Exists(Path.Combine(candidate, Executable(game)))) return candidate;
        }
        return null;
    }

    // Returns null when the folder is a usable install of that game, else a plain explanation for the player.
    public static string? Problem(SteamGame game, string? path)
    {
        string name = Name(game);
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return $"{name} was not found. Install {name} on Steam, or use Change Game Folders to choose its folder.";
        if (!File.Exists(Path.Combine(path, Executable(game))))
            return $"That folder is not {name}: it does not contain {Executable(game)}. Use Change Game Folders to choose the {name} folder.";
        if (!File.Exists(Path.Combine(path, "chitin.key")) || !File.Exists(Path.Combine(path, "dialog.tlk")))
            return $"The {name} folder is missing chitin.key or dialog.tlk. Verify {name} in Steam, then try again.";
        return null;
    }
}

internal static class RoleplayLaunch
{
    public static string DefaultServer(RoleplayStore store, RoleplaySource source)
    {
        // A player or admin can point the launcher at another server without a new build.
        try
        {
            string file = Path.Combine(store.Root, "roleplay-server.txt");
            if (File.Exists(file) && File.ReadAllText(file).Trim() is string text && RoleplaySource.ValidServer(text)) return text;
        }
        catch (IOException) { }
        return source.Server;
    }

    // The engine's command line. Both game folders and the server are always passed explicitly.
    public static List<string> Arguments(string installFolder, string k2, string k1, string server, RoleplaySettings settings, Size? screen)
    {
        var args = new List<string> { "--game", k2, "--k1game", k1, "--forcebond-mod-root", Path.Combine(installFolder, "modroot"), "--rp-server", server };
        if (screen is Size s)
            args.AddRange(["--width", s.Width.ToString(), "--height", s.Height.ToString(),
                "--fullscreen", settings.BorderlessFullscreen ? "0" : "1", "--borderless", settings.BorderlessFullscreen ? "1" : "0"]);
        return args;
    }

    public static System.Diagnostics.Process Start(RoleplayStore store, RoleplayStore.Installed install, string k2, string k1, string server, RoleplaySettings settings, Size? screen, bool discord = false, bool official = false, bool waitForInvite = false)
    {
        string exe = Path.Combine(install.Path, "OdysseyMP.exe");
        Directory.CreateDirectory(store.UserData);
        var start = new System.Diagnostics.ProcessStartInfo(exe) { WorkingDirectory = store.UserData, UseShellExecute = false };
        start.Environment.Remove("FORCEBOND_RP_WAIT_INVITE");
        if (discord && waitForInvite) start.Environment["FORCEBOND_RP_WAIT_INVITE"] = "1";
        start.Environment.Remove("FORCEBOND_RP_PARTY");
        start.Environment.Remove("FORCEBOND_RP_LABEL");
        if (discord)
        {
            string address = server.Trim().ToLowerInvariant();
            start.Environment["FORCEBOND_RP_PARTY"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(address)));
            string label = "Community server " + start.Environment["FORCEBOND_RP_PARTY"]![..8];
            string alias = Path.Combine(store.Root, "roleplay-server-name.txt");
            if (!official && File.Exists(alias)) {
                string name = File.ReadAllText(alias).Trim();
                if (name.Length > 0 && !name.Any(char.IsControl) && System.Text.Encoding.UTF8.GetByteCount(name) <= 80) label = name;
            }
            start.Environment["FORCEBOND_RP_LABEL"] = official ? "Force Bond Official Roleplay" : label;
        }
        foreach (string arg in Arguments(install.Path, k2, k1, server, settings, screen)) start.ArgumentList.Add(arg);
        return System.Diagnostics.Process.Start(start) ?? throw new IOException("Roleplay could not be started.");
    }
}

// Who may download, update and start Roleplay. The access service decides: it must say the account is allowed and that it holds the Syndicate Team role.
internal enum RoleplayAccessState { Checking, SignedOut, NoRole, Unverified, Open }

internal static class RoleplayGate
{
    // signedIn is whether the launcher holds a saved Discord session. The other three values come from the service's /api/account answer.
    // Public release mode changes nothing here: Roleplay still needs the service to say roleplayAllowed.
    public static RoleplayAccessState Evaluate(bool signedIn, bool allowed, string? reason, bool roleplayAllowed)
    {
        if (!signedIn || reason == "sign-in-required") return RoleplayAccessState.SignedOut;
        if (reason == "verification-unavailable") return RoleplayAccessState.Unverified;
        return allowed && roleplayAllowed ? RoleplayAccessState.Open : RoleplayAccessState.NoRole;
    }
}