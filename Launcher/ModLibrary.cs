using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using ForceBond.Updates;

namespace ForceBond.Launcher;

internal sealed record ManagedMod(string Path, string Name, string Source, bool Enabled)
{
    internal ulong? WorkshopId => Source == "Steam Workshop" && ulong.TryParse(System.IO.Path.GetFileName(Path), out ulong id) ? id : null;
}

internal static class ModLibrary
{
    private static string StateFile => Path.Combine(LauncherSettings.DataDirectory, "mods.json");

    internal static List<ManagedMod> Load(string gamePath)
    {
        UpdateFiles.NoLinks(StateFile);
        var saved = File.Exists(StateFile)
            ? JsonSerializer.Deserialize<List<ManagedMod>>(File.ReadAllText(StateFile)) ?? []
            : [];
        var result = saved.Where(mod => mod.Source == "Nexus Mods").ToList();
        var steamApps = Directory.GetParent(gamePath)?.Parent;
        if (steamApps?.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) == true)
        {
            string workshop = Path.Combine(steamApps.FullName, "workshop", "content", "208580");
            if (Directory.Exists(workshop))
            {
                UpdateFiles.NoLinks(workshop);
                foreach (string folder in Directory.EnumerateDirectories(workshop).Order(StringComparer.OrdinalIgnoreCase))
                {
                    string id = Path.GetFileName(folder);
                    if (!ulong.TryParse(id, out _) || !IsPackage(folder)) continue;
                    var prior = saved.FirstOrDefault(mod => mod.Source == "Steam Workshop" &&
                        string.Equals(mod.Path, folder, StringComparison.OrdinalIgnoreCase));
                    result.Add(new(folder, prior?.Name ?? "Workshop #" + id, "Steam Workshop", prior?.Enabled ?? false));
                }
            }
        }
        var order = saved.Select((mod, index) => (mod.Path, index))
            .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        return result.OrderBy(mod => order.GetValueOrDefault(mod.Path, int.MaxValue)).ToList();
    }

    internal static bool IsPackage(string folder) =>
        Directory.Exists(Path.Combine(folder, "Override")) ||
        Directory.Exists(Path.Combine(folder, "Modules")) ||
        Directory.Exists(Path.Combine(folder, "Lips"));

    internal static void Save(List<ManagedMod> mods, string gamePath)
    {
        var previous = File.Exists(StateFile)
            ? JsonSerializer.Deserialize<List<ManagedMod>>(File.ReadAllText(StateFile)) ?? []
            : [];
        string? steamApps = Directory.GetParent(gamePath)?.Parent?.FullName;
        string prefix = steamApps is null ? "" : Path.Combine(steamApps, "workshop", "content", "208580") + Path.DirectorySeparatorChar;
        mods = [.. mods, .. previous.Where(mod => mod.Source == "Steam Workshop" &&
            (prefix.Length == 0 || !mod.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))];
        UpdateFiles.NoLinks(StateFile);
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        string pending = StateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(mods));
            File.Move(pending, StateFile, true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
}

