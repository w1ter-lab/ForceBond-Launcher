using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ForceBond.Updates;

namespace ForceBond.Launcher.Tests;

internal static class Program
{
    private static int _passed, _failed;
    private static void Check(string name, bool ok, string detail = "") { if (ok) _passed++; else _failed++; Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || detail == "" ? "" : " :: " + detail)); }
    private static void Throws(string name, Action action, string? contains = null)
    {
        try { action(); Check(name, false, "did not throw"); }
        catch (Exception ex) when (contains is null || ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)) { Check(name, true); }
        catch (Exception ex) { Check(name, false, "wrong error: " + ex.Message); }
    }
    private static string MakePackage(string folder, string marker = "a", bool launcherFile = false, bool noModroot = false)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "OdysseyMP.exe"), "exe-" + marker);
        File.WriteAllText(Path.Combine(folder, "shaderpack.erf"), "erf-" + marker);
        File.WriteAllText(Path.Combine(folder, "SDL3.dll"), "dll-" + marker);
        if (!noModroot) { Directory.CreateDirectory(Path.Combine(folder, "modroot")); File.WriteAllText(Path.Combine(folder, "modroot", "mod.json"), "{\"v\":\"" + marker + "\"}"); }
        if (launcherFile) File.WriteAllText(Path.Combine(folder, "ForceBond.exe"), "x");
        return folder;
    }
    private static string Snapshot(string dir) => !Directory.Exists(dir) ? "(none)" : string.Join("|", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(p => p).Select(p => Path.GetRelativePath(dir, p) + ":" + UpdateFiles.Hash(p)));

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "make-feed") return TestFeed.Run(args);
        if (args.Length == 4 && args[0] == "install")
        {
            // install <Roleplay root> <feed folder> <public key file>: installs a test feed into a scratch Roleplay folder.
            var signed = UpdateFiles.Read<SignedRelease>(Path.Combine(args[2], "roleplay-manifest.json"));
            string pubKey = File.ReadAllText(args[3]);
            var manifest = RoleplayStore.Verify(signed, pubKey);
            new RoleplayStore(args[1]).Install(Path.Combine(args[2], "roleplay-" + manifest.Version + ".zip"), signed, pubKey);
            Console.WriteLine("Installed " + manifest.Version + " into " + args[1]);
            return 0;
        }
        string work = Path.Combine(Path.GetTempPath(), "rp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try { Tests(work); } finally { try { Directory.Delete(work, true); } catch { } }
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Tests(string work)
    {
        using var key = TestFeed.NewKey(); using var otherKey = TestFeed.NewKey();
        string pub = key.ExportSubjectPublicKeyInfoPem(), otherPub = otherKey.ExportSubjectPublicKeyInfoPem();
        string coop = Path.Combine(work, "KOTOR2_Coop"); Directory.CreateDirectory(Path.Combine(coop, "Updates")); File.WriteAllText(Path.Combine(coop, "Updates", "current.json"), "coop-pointer"); File.WriteAllText(Path.Combine(coop, "forcebond_user.ini"), "Mode=story+");
        string coopBefore = Snapshot(coop);
        var store = new RoleplayStore(Path.Combine(work, "ForceBond-Roleplay"));

        // First install
        var (s1, z1) = TestFeed.Build(MakePackage(Path.Combine(work, "p1"), "1"), Path.Combine(work, "o1"), key, "0.1.0", notes: "First release.");
        Check("nothing installed at first", store.ResolveCurrent(pub) is null);
        var inst = store.Install(z1, s1, pub);
        Check("first install resolves", store.ResolveCurrent(pub)?.Manifest.Version == "0.1.0");
        Check("engine file present", File.Exists(Path.Combine(inst.Path, "OdysseyMP.exe")) && File.Exists(Path.Combine(inst.Path, "modroot", "mod.json")));
        Check("patch history recorded", store.History().Length == 1 && store.History()[0].Notes == "First release.");
        Check("install is inside Roleplay root", Path.GetFullPath(inst.Path).StartsWith(store.Root + Path.DirectorySeparatorChar));

        // Rejections
        var (sBadSig, zBadSig) = TestFeed.Build(MakePackage(Path.Combine(work, "p2"), "2"), Path.Combine(work, "o2"), otherKey, "0.2.0");
        Throws("signature from another key rejected", () => store.Install(zBadSig, sBadSig, pub), "signature");
        var tampered = new SignedRelease(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(s1.Payload)).Replace("0.1.0", "9.9.9"))), s1.Signature);
        Throws("tampered manifest rejected", () => RoleplayStore.Verify(tampered, pub), "signature");
        var (s2, z2) = TestFeed.Build(Path.Combine(work, "p2"), Path.Combine(work, "o2b"), key, "0.2.0");
        File.AppendAllText(z2, "junk");
        Throws("damaged package (size and hash) rejected", () => store.Install(z2, s2, pub), "damaged");
        Check("failed install left current untouched", store.ResolveCurrent(pub)?.Manifest.Version == "0.1.0");
        Check("failed install left no stray version folder", Directory.EnumerateDirectories(store.UpdateRoot, "version-*").Count() == 1);
        var (sNoProd, zNoProd) = TestFeed.Build(Path.Combine(work, "p2"), Path.Combine(work, "o3"), key, "0.2.0", product: null);
        Throws("manifest without a product rejected", () => store.Install(zNoProd, sNoProd, pub), "not a Roleplay");
        var (sCoopProd, zCoopProd) = TestFeed.Build(Path.Combine(work, "p2"), Path.Combine(work, "o4"), key, "0.2.0", product: "coop");
        Throws("Co-op product manifest rejected by Roleplay", () => store.Install(zCoopProd, sCoopProd, pub), "not a Roleplay");
        Throws("Roleplay manifest rejected by the Co-op checks", () => UpdateFiles.Verify(s2, pub), "different product");
        var (sLauncher, zLauncher) = TestFeed.Build(MakePackage(Path.Combine(work, "p3"), "3", launcherFile: true), Path.Combine(work, "o5"), key, "0.3.0");
        Throws("package holding launcher files rejected", () => store.Install(zLauncher, sLauncher, pub), "launcher");
        var (sNoMod, zNoMod) = TestFeed.Build(MakePackage(Path.Combine(work, "p4"), "4", noModroot: true), Path.Combine(work, "o6"), key, "0.3.0");
        Throws("package without the mod root rejected", () => store.Install(zNoMod, sNoMod, pub), "incomplete");
        var (sSlip, zSlip) = TestFeed.Build(MakePackage(Path.Combine(work, "p5"), "5"), Path.Combine(work, "o7"), key, "0.3.0",
            tweak: m => m with { Files = m.Files.Append(new PackageFile("../evil.dll", 1, new string('0', 64))).ToArray() });
        Throws("path outside the install rejected", () => store.Install(zSlip, sSlip, pub), "unsafe");
        var (sHttp, zHttp) = TestFeed.Build(Path.Combine(work, "p2"), Path.Combine(work, "o8"), key, "0.2.0", url: "http://example.invalid/x.zip");
        Throws("non-HTTPS package address rejected", () => store.Install(zHttp, sHttp, pub), "HTTPS");
        Throws("same version rejected", () => store.Install(z1, s1, pub), "already installed");
        var (sOld, zOld) = TestFeed.Build(Path.Combine(work, "p1"), Path.Combine(work, "o9"), key, "0.0.9");
        Throws("older version rejected", () => store.Install(zOld, sOld, pub), "already installed");

        // Update, with the previous version kept for rollback
        var (s2ok, z2ok) = TestFeed.Build(MakePackage(Path.Combine(work, "p6"), "6"), Path.Combine(work, "o10"), key, "0.2.0", notes: "Second release.");
        var inst2 = store.Install(z2ok, s2ok, pub);
        Check("update installs", store.ResolveCurrent(pub)?.Manifest.Version == "0.2.0");
        Check("history lists both releases, newest first", store.History().Select(h => h.Version).SequenceEqual(["0.2.0", "0.1.0"]));
        Check("previous pointer kept", File.Exists(Path.Combine(store.UpdateRoot, "previous.json")));

        // Interrupted activation is undone
        string bogus = "version-" + Guid.NewGuid().ToString("N");
        UpdateFiles.BeginActivation(store.UpdateRoot, new CurrentRelease(bogus, s2ok), 2147483000, 0);
        Check("interrupted update leaves a broken pointer", store.ResolveCurrentSafe(pub) is null);
        store.Recover();
        Check("recovery restores the working version", store.ResolveCurrent(pub)?.Manifest.Version == "0.2.0");
        Check("recovery clears the journal", !File.Exists(Path.Combine(store.UpdateRoot, "pending.json")));

        // A corrupted install is noticed
        File.AppendAllText(Path.Combine(inst2.Path, "OdysseyMP.exe"), "x");
        Throws("a changed engine file fails verification", () => store.ResolveCurrent(pub), "failed verification");
        var (s3, z3) = TestFeed.Build(MakePackage(Path.Combine(work, "p7"), "7"), Path.Combine(work, "o11"), key, "0.2.0", notes: "Repair.");
        store.Install(z3, s3, pub);
        Check("a damaged install can be replaced by a package of the same version", store.ResolveCurrent(pub)?.Manifest.Version == "0.2.0");

        // Isolation from Co-op
        Check("Co-op data and settings untouched", Snapshot(coop) == coopBefore);
        Check("Co-op update pointer not read as a Roleplay install", new RoleplayStore(Path.Combine(coop)).ResolveCurrentSafe(pub) is null);

        // Settings and launch
        var settings = new RoleplaySettings(Selected: true, BorderlessFullscreen: true, K1Path: "C:\\k1");
        settings.Save(store);
        Check("settings round trip in the Roleplay folder", RoleplaySettings.Load(store) == settings && store.SettingsPath.StartsWith(store.Root));
        var launch = RoleplayLaunch.Arguments("C:\\rp\\v", "C:\\k2", "C:\\k1", "137.23.12.47:28100", settings, new System.Drawing.Size(1920, 1080));
        Check("launch arguments follow the contract", launch.Take(8).SequenceEqual(["--game", "C:\\k2", "--k1game", "C:\\k1", "--forcebond-mod-root", Path.Combine("C:\\rp\\v", "modroot"), "--rp-server", "137.23.12.47:28100"]));
        Check("borderless setting reaches the engine", launch.SequenceEqual(launch) && string.Join(" ", launch).Contains("--fullscreen 0 --borderless 1"));
        Check("no Co-op switches in the launch", !launch.Any(a => a is "--coop-mode" or "--steam" or "--forcebond-settings" or "--forcebond-debug-menu"));
        Check("server addresses validated", RoleplaySource.ValidServer("137.23.12.47:28100") && RoleplaySource.ValidServer("play.example.com:1") && !RoleplaySource.ValidServer("evil;calc:80") && !RoleplaySource.ValidServer("host:99999") && !RoleplaySource.ValidServer("host") && !RoleplaySource.ValidServer("--game:5"));
        Check("feed without a key stays disabled", !RoleplaySource.Parse("{\"Product\":\"roleplay\",\"ManifestUrl\":\"https://x\",\"PublicKeyPem\":\"\",\"Server\":\"a:1\"}"u8.ToArray()).Enabled);

        // Access gate (Discord sign-in plus the Syndicate Team role)
        Check("signed out is asked to sign in", RoleplayGate.Evaluate(false, false, "sign-in-required", false) == RoleplayAccessState.SignedOut);
        Check("no saved session is signed out even if the service said allowed", RoleplayGate.Evaluate(false, true, null, true) == RoleplayAccessState.SignedOut);
        Check("rejected session is signed out", RoleplayGate.Evaluate(true, false, "sign-in-required", false) == RoleplayAccessState.SignedOut);
        Check("beta access without the Roleplay role is refused", RoleplayGate.Evaluate(true, true, null, false) == RoleplayAccessState.NoRole);
        Check("Roleplay role without beta access is refused", RoleplayGate.Evaluate(true, false, "missing-role", true) == RoleplayAccessState.NoRole);
        Check("beta access with the Roleplay role opens Roleplay", RoleplayGate.Evaluate(true, true, null, true) == RoleplayAccessState.Open);
        Check("public mode: an allowed account without the Roleplay role is still refused", RoleplayGate.Evaluate(true, true, "public", false) == RoleplayAccessState.NoRole);
        Check("public mode: an allowed account with the Roleplay role opens Roleplay", RoleplayGate.Evaluate(true, true, "public", true) == RoleplayAccessState.Open);
        Check("an unreachable service does not open Roleplay", RoleplayGate.Evaluate(true, true, "verification-unavailable", true) == RoleplayAccessState.Unverified);
        var policy = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "access-policy.json"))).RootElement;
        Check("policy lists the Syndicate Team role for Roleplay", policy.GetProperty("roleplayRoles").EnumerateArray().Any(r => r.GetProperty("name").GetString() == "Syndicate Team" && r.GetProperty("id").GetString()!.Length > 0));
        Check("policy keeps the Story roles unchanged", policy.GetProperty("allowedRoles").EnumerateArray().Select(r => r.GetProperty("name").GetString()).SequenceEqual(["Playtester", "Syndicate Corp."]));

        // Steam games
        string lib = Path.Combine(work, "SteamLib"); Directory.CreateDirectory(Path.Combine(lib, "steamapps", "common"));
        Check("both games missing", SteamGames.Problem(SteamGame.Kotor1, null)!.StartsWith("KOTOR I was not found") && SteamGames.Problem(SteamGame.Kotor2, "C:\\nope")!.StartsWith("KOTOR II was not found"));
        string k1 = Path.Combine(lib, "steamapps", "common", "swkotor"); Directory.CreateDirectory(k1);
        Check("KOTOR I not detected without its Steam manifest", SteamGames.Find(SteamGame.Kotor1, [lib]) is null);
        File.WriteAllText(Path.Combine(lib, "steamapps", "appmanifest_32370.acf"), "x"); File.WriteAllText(Path.Combine(k1, "swkotor.exe"), "x");
        Check("KOTOR I found in a library", SteamGames.Find(SteamGame.Kotor1, [lib]) == k1);
        Check("KOTOR I with no data files explained", SteamGames.Problem(SteamGame.Kotor1, k1)!.Contains("chitin.key"));
        File.WriteAllText(Path.Combine(k1, "chitin.key"), "x"); File.WriteAllText(Path.Combine(k1, "dialog.tlk"), "x");
        Check("complete KOTOR I accepted", SteamGames.Problem(SteamGame.Kotor1, k1) is null);
        Check("KOTOR I folder offered as KOTOR II is refused", SteamGames.Problem(SteamGame.Kotor2, k1)!.Contains("swkotor2.exe"));
        Check("KOTOR II still missing while KOTOR I present", SteamGames.Find(SteamGame.Kotor2, [lib]) is null);
        string second = Path.Combine(work, "Lib2"); Directory.CreateDirectory(Path.Combine(second, "steamapps")); File.WriteAllText(Path.Combine(second, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\" { \"0\" { \"path\" \"" + lib.Replace("\\", "\\\\") + "\" } }");
        Check("extra library found through libraryfolders.vdf", SteamGames.Libraries(second).Contains(lib, StringComparer.OrdinalIgnoreCase));
    }
}