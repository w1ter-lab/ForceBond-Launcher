using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ForceBond.Updates;

namespace ForceBond.Launcher;

// Everything the Roleplay tab shares between the window and the Roleplay product: where it lives, its feed, its settings.
internal static class RoleplayApp
{
    // Developer switches, read only from the environment: FORCEBOND_RP_ROOT moves the Roleplay folder (screenshots and tests use a scratch folder),
    // FORCEBOND_RP_SOURCE points at another feed configuration, FORCEBOND_RP_LOCAL_FEED reads the feed from a folder instead of the web,
    // FORCEBOND_RP_TEST_GAMES ("k1=<folder>;k2=<folder>") replaces game detection, FORCEBOND_RP_PREVIEW_STATE fakes a busy state for screenshots.
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    public static RoleplayStore Store { get; } = new(Env("FORCEBOND_RP_ROOT") ?? RoleplayStore.DefaultRoot);
    public static RoleplaySource Source { get; } = LoadSource();
    public static string? LocalFeed => Env("FORCEBOND_RP_LOCAL_FEED");
    public static string? PreviewState => Env("FORCEBOND_RP_PREVIEW_STATE");
    public static string? TestGames => Environment.GetEnvironmentVariable("FORCEBOND_RP_TEST_GAMES");
    // FORCEBOND_RP_PREVIEW_ACCESS (open, signedout, norole, unverified) fakes the access result in --preview runs only; a preview run with no value shows Open.
    public static string? PreviewAccess => Env("FORCEBOND_RP_PREVIEW_ACCESS");
    public static string Server => RoleplayLaunch.DefaultServer(Store, Source);

    private static RoleplaySource LoadSource()
    {
        if (Env("FORCEBOND_RP_SOURCE") is string file) return RoleplaySource.Parse(File.ReadAllBytes(file));
        using var stream = typeof(RoleplayApp).Assembly.GetManifestResourceStream("ForceBond.RoleplaySource")!;
        using var memory = new MemoryStream(); stream.CopyTo(memory);
        return RoleplaySource.Parse(memory.ToArray());
    }

    public static RoleplaySettings Settings() => RoleplaySettings.Load(Store);
    public static void SaveSelected(bool selected) { var current = Settings(); if (current.Selected != selected) (current with { Selected = selected }).Save(Store); }

    public static PatchRelease[] PatchReleases() => Store.History().Select(h => new PatchRelease(h.Version, h.Date,
        h.Notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => new PatchNote("notes", line, line, line)).ToArray())).ToArray();

    public record Games(string? K1, string? K1Problem, string? K2, string? K2Problem)
    {
        public bool Ready => K1Problem is null && K2Problem is null;
    }

    public static Games ResolveGames()
    {
        if (TestGames is string forced)
        {
            string? Pick(string key) => forced.Split(';').Select(part => part.Split('=', 2)).Where(p => p.Length == 2 && p[0].Trim() == key).Select(p => p[1].Trim()).FirstOrDefault();
            string? a = Pick("k1"), b = Pick("k2");
            return new(a, SteamGames.Problem(SteamGame.Kotor1, a), b, SteamGames.Problem(SteamGame.Kotor2, b));
        }
        var settings = Settings();
        var (steamPath, steamExe) = SteamGames.SteamClient();
        var libraries = SteamGames.Libraries(steamPath, steamExe is null ? null : Path.GetDirectoryName(steamExe));
        string? Resolve(SteamGame game, string? saved) =>
            SteamGames.Problem(game, saved) is null ? saved : SteamGames.Find(game, libraries) ?? saved;
        string? k1 = Resolve(SteamGame.Kotor1, settings.K1Path), k2 = Resolve(SteamGame.Kotor2, settings.K2Path);
        return new(k1, SteamGames.Problem(SteamGame.Kotor1, k1), k2, SteamGames.Problem(SteamGame.Kotor2, k2));
    }

    public static void Log(string message)
    {
        try { Directory.CreateDirectory(Store.Root); File.AppendAllText(Store.LogPath, $"{DateTime.UtcNow:O} {message}\n"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed partial class LauncherForm
{
    private Label? _hero, _modeLabel, _tagline;
    private StyledButton? _modsButton;
    private Button? _chooseButton;
    private RoleplayStore.Installed? _rpInstalled;
    private string? _rpInstalledError;
    private (SignedRelease Signed, ReleaseManifest Manifest)? _rpOffered;
    private bool _rpLoaded, _rpLoadStarted, _rpBusy, _rpFeedFailed, _rpAccessBusy;
    private RoleplayAccessState _rpAccess = RoleplayAccessState.Checking;
    private DateTime _rpAccessChecked = DateTime.MinValue;
    private string? _rpLastStatus;
    private DateTime _rpFeedChecked = DateTime.MinValue;
    // A screenshot run must never take the keyboard focus from whatever the player is doing.
    protected override bool ShowWithoutActivation => IsPreviewRun;
    private static bool IsPreviewRun => Environment.GetCommandLineArgs().Any(a => a.StartsWith("--preview", StringComparison.Ordinal));

    private void ApplyProductUi()
    {
        bool rp = _sessionProgress.RoleplaySelected;
        if (_hero is not null) _hero.Text = rp ? "EXPLORE THE GALAXY.\nYOUR STORY." : "EXPLORE THE GALAXY.\nTOGETHER.";
        if (_tagline is not null) _tagline.Text = rp ? "ONE GALAXY. YOUR STORY." : "ONE PARTY. ONE GALACTIC JOURNEY.";
        if (_modeLabel is not null) _modeLabel.Text = rp ? "ROLEPLAY" : "STEAM CO-OP";
        if (_modsButton is not null) _modsButton.Visible = !rp;
        _accessButton.Text = rp ? "ROLEPLAY ACCESS" : L.T("UPDATES");
        if (_chooseButton is not null) _chooseButton.Text = rp ? "CHANGE GAME FOLDERS" : "CHANGE GAME FOLDER";
        _pathLabel.Size = rp ? new Size(525, 36) : new Size(525, 24);
        _patchLog.Roleplay = rp; _patchLog.Reload();
        _rpLastStatus = null;
        if (rp) { if (_startupComplete || IsPreviewRun) StartRoleplayLoad(); }
        else if (IsHandleCreated) SetStatus(_sessionView.Description, _sessionView.Warning ? Gold : Teal);
    }

    // Reads the installed Roleplay files (every file is hashed, so this runs once in the background) and asks the feed what is new.
    private void StartRoleplayLoad()
    {
        if (_rpLoadStarted) { CheckRoleplayAccessAgain(); return; }
        _rpLoadStarted = true;
        if (IsPreviewRun)
        {
            // Screenshots: read the installed files on the spot, never touch the network.
            try { if (RoleplayApp.Source.Enabled) _rpInstalled = RoleplayApp.Store.ResolveCurrent(RoleplayApp.Source.PublicKeyPem); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException) { _rpInstalledError = ex.Message; }
            _rpAccess = RoleplayApp.PreviewAccess?.ToLowerInvariant() switch { "signedout" => RoleplayAccessState.SignedOut, "norole" => RoleplayAccessState.NoRole, "unverified" => RoleplayAccessState.Unverified, _ => RoleplayAccessState.Open };
            _rpLoaded = true; return;
        }
        _ = Task.Run(() =>
        {
            RoleplayStore.Installed? installed = null; string? error = null;
            try
            {
                var store = RoleplayApp.Store;
                if (RoleplayApp.Source.Enabled) { store.Recover(); installed = store.ResolveCurrent(RoleplayApp.Source.PublicKeyPem); }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or FormatException or UnauthorizedAccessException)
            { error = ex.Message; RoleplayApp.Log("Installed files failed verification: " + ex.Message); }
            if (!IsDisposed) BeginInvoke(() => { _rpInstalled = installed; _rpInstalledError = error; _rpLoaded = true; RefreshEnvironment(); CheckRoleplayAccessAgain(); });
        });
    }

    private void CheckRoleplayFeedAgain()
    {
        if (IsPreviewRun || _rpAccess != RoleplayAccessState.Open || !RoleplayApp.Source.Enabled || _rpBusy || DateTime.UtcNow - _rpFeedChecked < TimeSpan.FromMinutes(10)) return;
        _rpFeedChecked = DateTime.UtcNow;
        _ = CheckRoleplayFeedAsync();
    }

    // Roleplay opens only when the access service says the signed-in account is allowed and holds the Syndicate Team role.
    private void CheckRoleplayAccessAgain()
    {
        var limit = _rpAccess == RoleplayAccessState.Open ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(20);
        if (IsPreviewRun || _rpAccessBusy || DateTime.UtcNow - _rpAccessChecked < limit) { CheckRoleplayFeedAgain(); return; }
        _ = CheckRoleplayAccessAsync();
    }

    private async Task CheckRoleplayAccessAsync()
    {
        if (_rpAccessBusy) return;
        _rpAccessBusy = true;
        if (_rpAccess != RoleplayAccessState.Open) _rpAccess = RoleplayAccessState.Checking;
        var state = RoleplayAccessState.Unverified;
        try
        {
            if (BetaAccess.Configured)
            {
                if (BetaAccess.Session() is null) state = RoleplayAccessState.SignedOut;
                else
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token); deadline.CancelAfter(TimeSpan.FromSeconds(90));
                    var decision = await BetaAccess.Account(deadline.Token);
                    state = RoleplayGate.Evaluate(BetaAccess.Session() is not null, decision.Allowed, decision.Reason, decision.RoleplayAllowed);
                    RoleplayApp.Log("Access check: " + state);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_shutdown.IsCancellationRequested) { RoleplayApp.Log("Access check failed: " + ex.GetType().Name); }
        if (IsDisposed) return;
        _rpAccess = state; _rpAccessChecked = DateTime.UtcNow; _rpAccessBusy = false;
        if (state == RoleplayAccessState.Open) _rpFeedChecked = DateTime.MinValue; else _rpOffered = null;
        _rpLastStatus = null;
        if (IsHandleCreated) RefreshEnvironment();
        CheckRoleplayFeedAgain();
    }

    private async Task ShowRoleplayAccessAsync()
    {
        if (_rpAccessBusy) return;
        _rpAccessBusy = true;
        try { using var dialog = new BetaAccessWindow(roleplay: true); dialog.ShowDialog(this); }
        finally { _rpAccessBusy = false; }
        if (!IsDisposed) await CheckRoleplayAccessAsync();
    }

    private async Task<(SignedRelease Signed, ReleaseManifest Manifest)> FetchRoleplayOfferAsync(CancellationToken token)
    {
        SignedRelease signed;
        if (RoleplayApp.LocalFeed is string folder) signed = UpdateFiles.Read<SignedRelease>(Path.Combine(folder, "roleplay-manifest.json"));
        else
        {
            using var client = RoleplayStore.Client();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(60));
            signed = await RoleplayStore.FetchManifestAsync(client, RoleplayApp.Source.ManifestUrl, deadline.Token);
        }
        return (signed, RoleplayStore.Verify(signed, RoleplayApp.Source.PublicKeyPem));
    }

    private async Task CheckRoleplayFeedAsync()
    {
        try
        {
            var offer = await FetchRoleplayOfferAsync(_shutdown.Token);
            bool newer = _rpInstalled is null || RoleplayStoreExtensions.IsNewer(offer.Manifest, _rpInstalled.Manifest);
            if (IsDisposed) return;
            _rpOffered = newer ? offer : null; _rpFeedFailed = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_shutdown.IsCancellationRequested)
        {
            _rpFeedFailed = true; RoleplayApp.Log("Feed check failed: " + ex.Message);
        }
        if (!IsDisposed && IsHandleCreated) RefreshEnvironment();
    }

    private void RefreshRoleplay()
    {
        var steam = SteamGames.SteamClient();
        using var steamProcesses = new ProcessList("steam");
        _steamStatus.Text = steamProcesses.Any ? "STEAM RUNNING" : steam.SteamExe is not null && File.Exists(steam.SteamExe) ? "STEAM INSTALLED / CLOSED" : "STEAM NOT FOUND";
        _steamStatus.ForeColor = steam.SteamExe is not null ? Teal : Gold;

        CheckRoleplayFeedAgain();
        var games = RoleplayApp.ResolveGames();
        _gameStatus.Text = games.Ready ? "KOTOR I AND II FOUND" : games.K1Problem is not null && games.K2Problem is not null ? "KOTOR I AND II NOT FOUND" : games.K1Problem is not null ? "KOTOR I NOT FOUND" : "KOTOR II NOT FOUND";
        _gameStatus.ForeColor = games.Ready ? Teal : Gold;
        _pathLabel.Text = "KOTOR I: " + (games.K1Problem is null ? games.K1 : L.T("not found")) + "\nKOTOR II: " + (games.K2Problem is null ? games.K2 : L.T("not found"));

        using Process? running = RoleplayApp.PreviewState is null ? OdysseyEngine.FindRunningUnder(RoleplayApp.Store.Root) : null;
        bool isRunning = running is not null;
        bool coopRunning = !isRunning && RoleplayApp.PreviewState is null && CoopGameRunning();
        bool configured = RoleplayApp.Source.Enabled;
        bool busy = _rpBusy || _working || RoleplayApp.PreviewState == "installing";
        bool upToDate = _rpInstalled is not null && _rpOffered is null;
        bool update = _rpInstalled is not null && _rpOffered is not null;
        bool damaged = _rpInstalledError is not null;

        string runtime, button, title, detail, status; bool statusWarn = false; bool enable;
        if (isRunning) { runtime = "RUNNING"; button = "ROLEPLAY RUNNING"; enable = false; title = "YOU ARE IN THE GALAXY"; detail = "Roleplay is running."; status = "Roleplay is running. Choose your character in its window."; }
        else if (!configured) { runtime = "NOT AVAILABLE YET"; button = "NOT AVAILABLE YET"; enable = false; title = "COMING SOON"; detail = "The Roleplay download is not ready yet."; status = "The Roleplay download is not available yet. Check back soon."; statusWarn = true; }
        else if (!_rpLoaded) { runtime = "CHECKING"; button = "CHECKING..."; enable = false; title = "ENTER THE GALAXY"; detail = "Checking your Roleplay files."; status = "Checking your Roleplay files..."; }
        else if (_rpAccess != RoleplayAccessState.Open)
        {
            title = "ROLEPLAY ACCESS NEEDED"; statusWarn = true; enable = !busy && _rpAccess != RoleplayAccessState.Checking;
            switch (_rpAccess)
            {
                case RoleplayAccessState.Checking: runtime = "CHECKING"; button = "CHECKING..."; title = "ENTER THE GALAXY"; detail = "Checking your Roleplay access."; status = "Checking your Roleplay access..."; statusWarn = false; break;
                case RoleplayAccessState.SignedOut: runtime = "SIGN IN REQUIRED"; button = "SIGN IN WITH DISCORD"; title = "SIGN IN TO CONTINUE"; detail = "Roleplay needs a Discord sign-in."; status = "Sign in with Discord to check your Roleplay access."; break;
                case RoleplayAccessState.Unverified: runtime = "NOT VERIFIED"; button = "CHECK ACCESS AGAIN"; detail = "Your access could not be checked."; status = "Could not verify your Roleplay access. Check your connection and try again."; break;
                default: runtime = "ACCESS NEEDED"; button = "ROLEPLAY ACCESS"; detail = "Your account does not have access to Roleplay."; status = "Roleplay needs the Syndicate Team role on the Force Bond Discord server."; break;
            }
        }
        else if (damaged) { runtime = "NEEDS REPAIR"; button = "REPAIR ROLEPLAY"; enable = !busy; title = "ONE MORE STEP"; detail = "Some Roleplay files are damaged."; status = "Some Roleplay files are damaged. Press Repair Roleplay to download them again."; statusWarn = true; }
        else if (_rpInstalled is null && _rpFeedFailed) { runtime = "NOT AVAILABLE YET"; button = "NOT AVAILABLE YET"; enable = false; title = "COMING SOON"; detail = "The Roleplay download is not ready yet."; status = "The Roleplay download is not available yet. Check back soon."; statusWarn = true; }
        else if (_rpInstalled is null) { runtime = "NOT INSTALLED"; button = "INSTALL ROLEPLAY"; enable = !busy && games.Ready; title = "ENTER THE GALAXY"; detail = "Roleplay is not installed yet."; status = _rpFeedFailed ? "Press Install Roleplay to download it." : "Press Install Roleplay to download it."; }
        else if (update) { runtime = "UPDATE " + _rpOffered!.Value.Manifest.Version + " READY"; button = "UPDATE ROLEPLAY"; enable = !busy; title = "AN UPDATE IS READY"; detail = "Version " + _rpInstalled.Manifest.Version + " is installed."; status = "A new version of Roleplay is ready. Press Update Roleplay."; }
        else if (coopRunning) { runtime = "VERSION " + _rpInstalled.Manifest.Version; button = "PLAY ROLEPLAY"; enable = false; title = "ONE MORE STEP"; detail = "A co-op game is running."; status = "Close the co-op game before starting Roleplay."; statusWarn = true; }
        else { runtime = "VERSION " + _rpInstalled.Manifest.Version; button = "PLAY ROLEPLAY"; enable = !busy && games.Ready; title = games.Ready ? "READY WHEN YOU ARE" : "ONE MORE STEP"; detail = games.Ready ? "Version " + _rpInstalled.Manifest.Version + " is installed." : "Roleplay needs both games."; status = games.Ready ? "Ready. Press Play Roleplay to enter the galaxy." : games.K1Problem ?? games.K2Problem!; statusWarn = !games.Ready; }
        if (RoleplayApp.PreviewState == "installing") { runtime = "INSTALLING"; button = "INSTALLING..."; enable = false; title = "PREPARING ROLEPLAY"; detail = "Downloading and checking the files."; status = "Downloading Roleplay... 42%"; }
        // Missing games also block installing's last step, so say so up front without stopping the download.
        if (!isRunning && configured && _rpLoaded && _rpAccess == RoleplayAccessState.Open && !games.Ready && _rpInstalled is null && !damaged) { status = games.K1Problem ?? games.K2Problem!; statusWarn = true; }
        bool good = isRunning || (configured && _rpLoaded && _rpAccess == RoleplayAccessState.Open && _rpInstalled is not null && !damaged && !update && !coopRunning);
        _runtimeStatus.Text = runtime; _runtimeStatus.ForeColor = good ? Teal : Gold;
        _playButton.Text = button; _playButton.Enabled = enable;
        _sessionProgress.SetRoleplayState(title, detail, isRunning, busy);
        string key = status + "|" + statusWarn;
        if (!_rpBusy && key != _rpLastStatus) { _rpLastStatus = key; SetStatus(status, statusWarn ? Gold : Teal); }
        else if (RoleplayApp.PreviewState == "installing") SetStatus(status, Teal);
    }

    // The co-op engine is also called OdysseyMP.exe, so it is found by its own folder.
    private static bool CoopGameRunning()
    {
        using Process? coop = OdysseyEngine.FindRunning();
        using var original = new ProcessList("swkotor2");
        return coop is not null || original.Any;
    }

    private async Task RoleplayPrimaryAsync()
    {
        if (_working || _rpBusy || !RoleplayApp.Source.Enabled || !_rpLoaded) return;
        if (IsPreviewRun) return; // a preview run fakes the access result for screenshots, so it never downloads or starts anything
        if (_rpAccess != RoleplayAccessState.Open) { await ShowRoleplayAccessAsync(); return; }
        if (_rpInstalled is null || _rpInstalledError is not null || _rpOffered is not null) await RoleplayInstallAsync();
        else await RoleplayPlayAsync();
    }

    private async Task RoleplayInstallAsync()
    {
        _rpBusy = true; _playButton.Enabled = false; string? folder = null; long lastPercent = -1;
        RefreshEnvironment();
        try
        {
            SetStatus("Contacting the Roleplay download...", Teal);
            var (signed, manifest) = _rpOffered ?? await FetchRoleplayOfferAsync(_shutdown.Token);
            var store = RoleplayApp.Store;
            folder = store.NewDownloadFolder();
            string zip = Path.Combine(folder, "package.zip");
            if (RoleplayApp.LocalFeed is string local) File.Copy(Path.Combine(local, Path.GetFileName(new Uri(manifest.PackageUrl).AbsolutePath)), zip);
            else
            {
                using var client = RoleplayStore.Client(); using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token); timeout.CancelAfter(TimeSpan.FromMinutes(60));
                await RoleplayStore.DownloadAsync(client, manifest, zip, (done, total) => { long percent = done * 100 / total; if (percent != lastPercent) { lastPercent = percent; SetStatus($"Downloading Roleplay... {percent}%", Teal); } }, timeout.Token);
            }
            SetStatus("Checking and installing Roleplay...", Teal);
            string key = RoleplayApp.Source.PublicKeyPem;
            var installed = await Task.Run(() => store.Install(zip, signed, key));
            _rpInstalled = installed; _rpInstalledError = null; _rpOffered = null; _patchLog.Reload();
            RoleplayApp.Log("Installed Roleplay " + manifest.Version);
            _rpLastStatus = null; SetStatus("Roleplay installed. Press Play Roleplay when you are ready.", Teal);
        }
        catch (OperationCanceledException) { SetStatus("Download cancelled. Your installed version is unchanged.", Gold); }
        catch (Exception ex)
        {
            RoleplayApp.Log("Install failed: " + ex);
            string message = ex is HttpRequestException or System.Net.Sockets.SocketException || ex is IOException && ex.Message.Contains("HTTPS") || ex is IOException && ex.InnerException is not null
                ? "Could not reach the Roleplay download. Check your connection and try again."
                : ex is InvalidDataException ? "The Roleplay download did not pass its safety checks, so it was not installed. Your installed version is unchanged."
                : "Roleplay could not be installed. Your installed version is unchanged.";
            SetStatus(message, Gold);
        }
        finally
        {
            try { if (folder is not null && Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _rpBusy = false;
            if (!IsDisposed && IsHandleCreated) { _rpLastStatus = _status.Text + "|" + (_status.ForeColor == Gold); RefreshEnvironment(); }
        }
    }

    private bool _waitForRoleplayInvite;
    private async Task RoleplayPlayAsync()
    {
        _rpBusy = true; _playButton.Enabled = false; Process? game = null;
        try
        {
            var games = RoleplayApp.ResolveGames();
            if (games.K1Problem is not null) throw new InvalidOperationException(games.K1Problem);
            if (games.K2Problem is not null) throw new InvalidOperationException(games.K2Problem);
            var installed = _rpInstalled ?? throw new InvalidOperationException("Roleplay is not installed.");
            if (CoopGameRunning()) throw new InvalidOperationException("Close the co-op game before starting Roleplay.");
            if (OdysseyEngine.FindRunningUnder(RoleplayApp.Store.Root) is Process existing) { existing.Dispose(); throw new InvalidOperationException("Roleplay is already running."); }
            SetStatus("Starting Roleplay...", Teal);
            var bounds = Screen.PrimaryScreen?.Bounds;
            string server = RoleplayApp.Server;
            bool discord = LauncherSettings.Load().DiscordEnabled;
            if (_waitForRoleplayInvite && !discord) throw new InvalidOperationException("Enable Discord Rich Presence to accept a Roleplay invitation.");
            game = RoleplayLaunch.Start(RoleplayApp.Store, installed, games.K2!, games.K1!, server, RoleplayApp.Settings(), bounds?.Size, discord,
                string.Equals(server, RoleplayApp.Source.Server, StringComparison.OrdinalIgnoreCase), _waitForRoleplayInvite);
            _waitForRoleplayInvite = false;
            await WaitForMainWindowAsync(game, _shutdown.Token);
            SetStatus("Roleplay started. Choose your character.", Teal);
        }
        catch (OperationCanceledException) { SetStatus("Launch cancelled.", Gold); }
        catch (Exception ex) { RoleplayApp.Log("Launch failed: " + ex.Message); if (!IsDisposed) SetStatus(ex.Message, Gold); }
        finally
        {
            game?.Dispose(); _rpBusy = false;
            if (!IsDisposed && IsHandleCreated) { _rpLastStatus = _status.Text + "|" + (_status.ForeColor == Gold); RefreshEnvironment(); }
        }
    }

    private void ChooseRoleplayFolders()
    {
        var menu = new ContextMenuStrip { BackColor = PanelColor, ForeColor = Teal, ShowImageMargin = false };
        foreach (var game in new[] { SteamGame.Kotor1, SteamGame.Kotor2 })
        {
            var g = game;
            menu.Items.Add(L.T(g == SteamGame.Kotor1 ? "KOTOR I folder..." : "KOTOR II folder..."), null, (_, _) => ChooseRoleplayFolder(g));
        }
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(_chooseButton ?? (Control)this, new Point(0, _chooseButton?.Height ?? 0));
    }

    private void ChooseRoleplayFolder(SteamGame game)
    {
        string name = SteamGames.Name(game);
        using var dialog = new FolderBrowserDialog
        {
            Description = L.T($"Select the {name} installation folder (the folder containing {SteamGames.Executable(game)})."),
            UseDescriptionForTitle = true, ShowNewFolderButton = false,
            SelectedPath = (game == SteamGame.Kotor1 ? RoleplayApp.ResolveGames().K1 : RoleplayApp.ResolveGames().K2) ?? string.Empty
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string? problem = SteamGames.Problem(game, dialog.SelectedPath);
        if (problem is not null) { SetStatus(problem, Gold); _rpLastStatus = problem + "|True"; return; }
        var settings = RoleplayApp.Settings();
        string path = Path.GetFullPath(dialog.SelectedPath);
        (game == SteamGame.Kotor1 ? settings with { K1Path = path } : settings with { K2Path = path }).Save(RoleplayApp.Store);
        _rpLastStatus = null; RefreshEnvironment(); SetStatus(name + " folder saved.", Teal);
    }

    private void ShowRoleplaySettings()
    {
        using var window = new RoleplaySettingsWindow(RoleplayApp.Settings(), LauncherSettings.Load().Language, VerifyRoleplayFilesAsync);
        if (window.ShowDialog(this) != DialogResult.OK) return;
        L.Language = LauncherSettings.Load().Language;
        L.Apply(this); _patchLog.Reload(); _rpLastStatus = null; RefreshEnvironment();
        SetStatus("Settings saved.", Teal);
    }

    private async Task<string> VerifyRoleplayFilesAsync()
    {
        if (_rpBusy) throw new InvalidOperationException("Another launcher operation is in progress.");
        if (!RoleplayApp.Source.Enabled) throw new InvalidOperationException("The Roleplay download is not available yet. Check back soon.");
        if (OdysseyEngine.FindRunningUnder(RoleplayApp.Store.Root) is Process running) { running.Dispose(); throw new InvalidOperationException("Close Roleplay before checking its files."); }
        _rpBusy = true;
        try
        {
            var installed = await Task.Run(() => RoleplayApp.Store.ResolveCurrent(RoleplayApp.Source.PublicKeyPem));
            _rpInstalled = installed; _rpInstalledError = installed is null ? null : null;
            return installed is null ? L.T("Roleplay is not installed yet.") : L.T("Every Roleplay file is present and correct.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            _rpInstalledError = ex.Message; throw new InvalidOperationException("Some Roleplay files are damaged. Press Repair Roleplay to download them again.");
        }
        finally { _rpBusy = false; _rpLastStatus = null; }
    }

    private void OpenRoleplayLog()
    {
        string target = File.Exists(RoleplayApp.Store.LogPath) ? RoleplayApp.Store.LogPath : RoleplayApp.Store.UserData;
        if (!File.Exists(target) && !Directory.Exists(target)) { SetStatus("No Roleplay log yet. Launch Roleplay first.", Gold); return; }
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    private string RoleplayDiagnostics()
    {
        var games = RoleplayApp.ResolveGames(); var sb = new StringBuilder();
        sb.AppendLine("ROLEPLAY");
        sb.AppendLine("Selected=" + _sessionProgress.RoleplaySelected);
        sb.AppendLine("Feed=" + (RoleplayApp.Source.Enabled ? RoleplayApp.Source.ManifestUrl : "NOT_CONFIGURED"));
        sb.AppendLine("Server=" + RoleplayApp.Server);
        sb.AppendLine("Installed=" + (_rpInstalled?.Manifest.Version ?? "none") + (_rpInstalledError is null ? "" : " (" + _rpInstalledError + ")"));
        sb.AppendLine("Offered=" + (_rpOffered?.Manifest.Version ?? "none"));
        sb.AppendLine("Folder=" + RoleplayApp.Store.Root);
        sb.AppendLine("KOTOR1=" + (games.K1 ?? "none") + (games.K1Problem is null ? "" : " (not usable)"));
        sb.AppendLine("KOTOR2=" + (games.K2 ?? "none") + (games.K2Problem is null ? "" : " (not usable)"));
        return sb.ToString();
    }
}

internal static class RoleplayStoreExtensions
{
    public static bool IsNewer(ReleaseManifest offered, ReleaseManifest installed) => UpdateFiles.VersionOf(offered.Version) > UpdateFiles.VersionOf(installed.Version);
}

internal sealed class ProcessList : IDisposable
{
    private readonly Process[] _processes;
    public ProcessList(string name) => _processes = Process.GetProcessesByName(name);
    public bool Any => _processes.Length > 0;
    public void Dispose() { foreach (var process in _processes) process.Dispose(); }
}

internal sealed class RoleplaySettingsWindow : UtilityWindow
{
    private sealed record Choice(string Code, string Name);
    public RoleplaySettingsWindow(RoleplaySettings current, string language, Func<Task<string>> verify) : base("Roleplay settings", new Size(540, 420))
    {
        Caption("Language", 91);
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(280, 86), Size = new Size(230, 30), BackColor = Color.FromArgb(16, 36, 37), ForeColor = Ink, FlatStyle = FlatStyle.Flat,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 22, DisplayMember = nameof(Choice.Name), ValueMember = nameof(Choice.Code), AccessibleName = "Language",
            DataSource = new[] { new Choice("en", "English"), new Choice("uk", "Українська"), new Choice("ru", "Русский") } };
        box.DrawItem += (_, e) =>
        {
            using var fill = new SolidBrush(box.BackColor); e.Graphics.FillRectangle(fill, e.Bounds);
            string name = e.Index >= 0 ? box.GetItemText(box.Items[e.Index]) ?? "" : box.Text;
            TextRenderer.DrawText(e.Graphics, name, box.Font, e.Bounds, Teal, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        };
        box.SelectedValue = language; Controls.Add(box);
        var borderless = new CheckBox { Text = "Borderless Fullscreen (restart required)", Checked = current.BorderlessFullscreen, Location = new Point(26, 140), Size = new Size(488, 30), ForeColor = Ink };
        Controls.Add(borderless);
        Controls.Add(new Label { Text = "Roleplay keeps its own settings. Your co-op settings are not changed.", Location = new Point(26, 180), Size = new Size(488, 44), ForeColor = Color.FromArgb(143, 166, 160), Font = new Font("Segoe UI", 9) });
        var check = MakeButton("CHECK ROLEPLAY FILES", new Point(26, 244), new Size(488, 36));
        var checkStatus = new Label { Text = "Checks that every Roleplay file is present and correct.", Location = new Point(26, 288), Size = new Size(488, 42), ForeColor = Color.FromArgb(143, 166, 160), Font = new Font("Segoe UI", 9) };
        check.Click += async (_, _) =>
        {
            check.Enabled = false; checkStatus.Text = L.T("Checking Roleplay files..."); UseWaitCursor = true;
            try { checkStatus.Text = await verify(); }
            catch (Exception ex) { checkStatus.Text = L.T(ex.Message); }
            finally { UseWaitCursor = false; check.Enabled = true; }
        };
        var save = MakeButton("SAVE SETTINGS", new Point(334, 360), new Size(180, 36));
        save.Click += (_, _) =>
        {
            try
            {
                (current with { BorderlessFullscreen = borderless.Checked }).Save(RoleplayApp.Store);
                string chosen = LauncherSettings.NormalizeLanguage((string)box.SelectedValue!);
                if (chosen != LauncherSettings.Load().Language) (LauncherSettings.Load() with { Language = chosen }).Save(); // the launcher's own language, shared by every tab
                DialogResult = DialogResult.OK; Close();
            }
            catch (Exception ex) { MessageBox.Show(this, L.T(ex.Message), L.T("Could not save settings"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        Controls.Add(check); Controls.Add(checkStatus); Controls.Add(save); AcceptButton = save;
        L.Apply(this);
    }
}