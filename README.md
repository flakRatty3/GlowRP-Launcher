# Glow RP Launcher

[Download the signed launcher for Windows](https://github.com/flakRatty3/GlowRP-Launcher/releases/latest/download/GlowRP-Launcher.zip) · [All releases and checksums](https://github.com/flakRatty3/GlowRP-Launcher/releases) · [How to join](https://glowrp.online/)

Glow RP is a Fallout 4 multiplayer roleplay server. This repository contains the Windows launcher source and its interface assets. You'll need your own Steam copy of Fallout 4.

## Install

1. Download **GlowRP-Launcher.zip** from Releases. GitHub's automatic source archives are for developers.
2. Extract **Glow RP.exe** into a folder you can write to. Open its Properties and check the digital signature. If Windows flags the file, keep protection on and report the exact alert, filename and version to staff.
3. Open Steam, run the launcher, and wait for the game files to finish updating. Select **Play**.

Compare the ZIP's SHA-256 hash with the value on the release page using PowerShell.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\GlowRP-Launcher.zip
Get-AuthenticodeSignature -LiteralPath '.\Glow RP.exe'
```

## Graphics

On first launch, choose Performance, Vanilla or High. You can change your choice under **Files > Graphics** or from the title screen. Restart the game to apply it. VRAM estimates depend on resolution and the scene.

## Return to vanilla Fallout 4

1. Close Fallout 4 and its loader. Extract the current launcher and open **Glow RP.exe**.
2. Choose **Files > Uninstall**. This also works after an older uninstall, without reinstalling Glow.
3. If prompted, let Steam verify Fallout 4 to restore missing original videos. Verification can update the game. You can also do this in **Fallout 4 > Properties > Installed Files > Verify integrity of game files**.
4. Start Fallout 4 through Steam. Choosing Play in the Glow launcher will install Glow again.

The uninstaller removes the managed install's links and Glow content. It moves recognized legacy files out of the Steam game folder into a backup beside it, and keeps saves and screenshots. A mod manager can put deployed files back. Disable any separate Glow package there before launching vanilla.

## Launcher troubleshooting

- **High refresh rates**. Above 240 Hz, the launcher uses Glow's frame limiter for the session when enabled. If the first loading screen still freezes, close the game, select 60 Hz in Windows Advanced display settings and reopen Glow. Keep your native resolution.
- **Ultrawide displays**. Set the monitor you play on as the primary display before launching. The launcher checks the size of that one display when starting the game.
- **Steam file metadata**. For supported Steam builds the launcher can use a built-in list if a local depot manifest is missing. If detection fails, send staff the manifest name shown in the launcher.
- **Old Creation Club files**. Recognized extras in the managed install move to a dated backup beside Glow RP Managed. Leave your Steam files in place.

- **Numbered loader logs**. Version 1.5.3.3 recognizes Glow's own files such as `FO4RelayLoader-pid12345.log` in the root of `Glow RP Managed`. Leave them in place. If a different file blocks launch, send staff the exact filename before moving anything.
- **OneDrive**. If Windows cannot open your synced Fallout 4 settings, the launcher can open OneDrive for you. Sign in, resume syncing, and right-click `Documents\My Games\Fallout4` in File Explorer. Choose **Always keep on this device**. Wait for the green checkmark and select **Retry**.

## What runs on your PC

The launcher finds your Steam installation, prepares a managed game folder and temporarily switches the Fallout 4 profile. It checks for updates, fetches game files from Glow infrastructure, starts the Glow loader, and restores the profile when the session ends. It also sends recent client, loader and crash logs to Glow for troubleshooting. Log uploads can continue after the window closes.

GitHub hosts the initial launcher download. Version 1.5.3.11 contacts Glow for updates and diagnostics. Some requests, including the launcher update manifest and log uploads, use HTTP. The self-updater checks the file against the hash in that manifest. Review the code in `installer/LauncherForm.Detect.cs` and `installer/LauncherForm.Install.cs` before running.

## Build from source

Use Windows PowerShell with Visual Studio or Visual Studio Build Tools, the .NET desktop build tools, and the .NET Framework targeting pack installed. From the repository root run

```powershell
.\build_launcher.ps1
```

The script writes `Glow RP.exe` in the repository root. Local builds are unsigned. They may replace themselves with the official build during the normal update check. The public source substitutes a documentation address for one retired residential host used in old config migration. A build from source therefore differs from the signed release. Server code, game data and signing keys are outside this repository.
