<div align="center">
  <img src="logo.png" width="112" alt="Force Bond logo">

# Force Bond

**The official launcher for the unofficial co-op mod for Knights of the Old Republic II — The Sith Lords.**

[Download the launcher](../../releases/latest) · [Website](https://force-bond.pages.dev) · [Discord](https://discord.gg/9bPWjkaqBn)

</div>

## Play together

| Mode | Players | How it works |
| --- | --- | --- |
| **Story** | Up to 3 | Play the campaign together with a shared inventory. |
| **Story+** | Up to 8 | Play the campaign together with your own characters and inventories. |

## Get started

The launcher has three tabs. **Story** and **Story+** are the co-op modes. **Roleplay** is a separate persistent mode with its own install, settings, patch log and update feed. Roleplay needs both **KOTOR I and KOTOR II on Steam** and installs into `%LOCALAPPDATA%\ForceBond-Roleplay`, apart from the co-op files. Players sign in with Discord, as for Story and Story+, and need the **Syndicate Team** role on the Force Bond Discord to download or play Roleplay.

1. Install **KOTOR II on Steam** on Windows.
2. Download and extract the launcher ZIP into a folder you can write to.
3. Keep `ForceBond.exe` and `ForceBond.Updater.exe` together and start `ForceBond.exe`.
4. Follow the launcher prompts to install Force Bond and get updates.

This repository distributes the launcher. You need your own Steam copy of KOTOR II.

## Follow development

- [Website and roadmap](https://force-bond.pages.dev/#roadmap)
- [Discord community](https://discord.gg/9bPWjkaqBn)
- [YouTube devlogs](https://www.youtube.com/@Syndicate_Corp)
- [Support Syndicate Corp. on Patreon](https://www.patreon.com/cw/syndicate_corp)

*Force Bond is an independent community project by Syndicate Corp.*

## Build from source

On Windows with the .NET 10 SDK, run:

```powershell
dotnet build Launcher/ForceBond.Launcher.csproj
dotnet build Updater/ForceBond.Updater.csproj
```

The source export includes the Windows launcher and updater. The game engine and game files are distributed separately. Discord authorization and automatic updates are disabled in source builds by default. The official launcher downloads are configured for the official update service.

To check a published build against Windows Defender, run `powershell -NoProfile -File tools/defender_scan.ps1 <file or folder> ...`. To list or unpack the files inside a single-file `ForceBond.exe` and scan them one by one, run `python tools/bundle_list.py ForceBond.exe [folder]`.

The launcher and updater source code is licensed under [GPL-3.0-only](LICENSE). Project artwork, logos, and third-party marks are excluded from that license.
