# Apple Music for Discord

Windows v3.2.0 · Unsigned. Playback quality detection is experimental. Live Windows and Discord verification is pending.

Show friends what you're listening to on Windows. This small C# tray app reads Apple Music playback through Windows media controls and updates Discord Rich Presence with the song, artist, progress and matching album artwork.

**[Download the Windows installer](https://github.com/arunxdev-007/AppleMusicDiscord/raw/refs/heads/main/windows/AppleMusicDiscord-Setup.exe)** · [SHA-256](windows/SHA256SUMS.txt) · [Releases](https://github.com/arunxdev-007/AppleMusicDiscord/releases)

> [!IMPORTANT]
> I don't have a code-signing certificate yet, so the installer and app are unsigned. Windows may show **Unknown publisher** or a SmartScreen warning. Download from this repository's download link or Releases page. Check the SHA-256 value against the corresponding checksum before installing. A matching hash verifies the file contents, but doesn't certify the publisher or guarantee safety. Keep Windows security protections enabled.

## Get started

1. On Windows 10 or 11, open the Apple Music and Discord desktop apps.
2. Run `AppleMusicDiscord-Setup.exe` and confirm installation. Open **Apple Music for Discord** from Start. You can discard the downloaded installer afterwards.
3. In the [Discord Developer Portal](https://discord.com/developers/applications), create an application and copy its numeric **Application ID** from General Information. Keep your client secret and tokens private.
4. Paste the ID into **Settings** and select **Save**. Play a song in Apple Music. If friends can't see your status, check activity sharing in Discord's privacy settings.

## Using the app

- Pause playback to clear the shared song. Choose **Stop sharing** to keep listening privately across restarts. Ctrl+S toggles sharing from the player. Ctrl+, opens settings. Esc closes them without saving.
- Click the artwork to open Apple Music. Use the progress bar to seek, or skip tracks with the player controls.
- Show optional Apple Music and YouTube search buttons on your status.
- Minimize to the taskbar. A tray icon is also available while minimized. Right-click the tray icon to toggle sharing or exit. Starting with Windows is optional.

## Song quality

Select **Quality** in the top bar, choose **Song quality** from the tray, or press **Ctrl+Q** in the player. The quality controls start off and are separate from your Discord sharing switch.

1. Play a song and leave the Apple Music window visible. Enable **Read Apple Music's visible playback badge** and select **Apply**. Allow a few seconds for two matching readings. The app uses Windows accessibility metadata for the packaged Apple Music app. This experimental check needs recognizable English playback controls, a matching song and artist, and a visible quality badge. Some versions and layouts expose no readable badge.
2. If the quality stays unknown, check what Apple Music shows for the current playback and choose a manual label. You can select High Efficiency, High Quality, Lossless, Hi-Res Lossless or Dolby Atmos. A manual selection takes priority. It shows an asterisk locally and “(manual)” on Discord. Pausing, changing the track, rewinding, losing the session, stopping sharing or restarting clears a manual mark. Choose **No manual label** to clear it yourself.
3. For friends to see quality, enable **Include this quality label on Discord when sharing** and select **Apply**. The normal share switch must also be on. To keep it local leave that checkbox off. Disable automatic reading separately to stop local badge checks.

Only the reading and sharing preferences are saved. The app never saves badge history or opens the audio. An accessible playback label is a UI observation. It does not certify bit-perfect delivery. Album availability, playback preferences and the Windows mix cannot establish actual quality. Dolby Atmos describes a spatial format.

## Choose what friends see

Open **Settings → Activity and preview**. Pick **Classic** for title and artist, **Album** to include album text in the second line, or **Compact** to put title and artist together above any available listening context. Select **Use layout** and then **Save** in Settings. Cancel leaves your prior choices intact. The preview shows the proposed activity object. Check **Show last acknowledged activity** to inspect the latest activity accepted by the current Discord connection. Discord decides the final layout. Ask a second viewer to check buttons.

Apple Music on Windows, output category and Windows mix rate start off. You can hide album text and the progress bar. The artwork and button settings remain independent. Hiding album text does not remove artwork or links that may identify an album. Use Stop sharing for full privacy. The local preview can show a proposed song while sharing is off. It does not start Apple searches just for a preview.

The output check uses active render sessions. Only a single verified Apple Music session matching the packaged Windows app can supply output details. If output is ambiguous or stale, it is omitted. Headphones may be shown without a Bluetooth label when Windows reports no recognized Bluetooth enumerator. No friendly device name, host name or local device ID is shared. No audio is captured.

A displayed **Windows mix 48 kHz** describes the Windows shared audio engine. Windows media controls do not establish the live Apple Music stream's bitrate, codec, bit depth or Lossless, Hi-Res or Atmos status. Check those in Apple Music itself. The app never converts a catalog listing or Windows mix rate into a source-quality claim.

## Privacy and installation

The app connects locally to Discord's desktop client. Shared activity can include the track, artist, album, timestamps, cover URL and listening links. With sharing and cover lookups enabled, titles and artists go to Apple for artwork and links. You can turn off cover lookups independently. Stopping sharing prevents new lookups. Requests already sent may finish. Existing v3.1.0 users with an ID start with sharing and covers enabled unless previously disabled in this build.

Update checks are manual. Settings uses stable releases by default. Check Include beta releases to include beta versions, clear it for stable only and Save to remember. Check for updates uses the current checkbox. Opting out does not downgrade an installed beta. Only newer releases with a compatible setup and GitHub SHA-256 qualify. Download and launch each require confirmation. Leave Windows protections enabled.

Setup installs for the current user under `%LOCALAPPDATA%\Programs\AppleMusicDiscord`. To remove it, exit the tray app and uninstall **Apple Music for Discord** in Windows Settings under Apps. Preferences and your Application ID remain in `%APPDATA%\AppleMusicDiscord`.

## Build from source

Run `build.cmd` on Windows with .NET Framework 4.8 and Windows PowerShell. It compiles the player and installer into `dist` and writes `SHA256.txt`. To check a downloaded installer, run this in PowerShell in your download folder and compare the result with the release checksum.

```powershell
Get-FileHash .\AppleMusicDiscord-Setup.exe -Algorithm SHA256
```

Independent project by Arun Kumar. Unaffiliated with Apple or Discord.

### Build checks

In a fresh Windows checkout run test.cmd with .NET Framework 4.8. This rebuilds both executables, runs offline regression tests, and checks the setup payload against the player. The Windows framework compiler can produce different hashes. To reproduce the Windows binaries on Linux with Mono 6.12, bash, curl, unzip and sha256sum, run **bash rebuild.sh** from a clean source folder. It verifies both Microsoft NuGet packages against the pinned digests before using Roslyn 4.8 and .NET Framework 4.8 reference assemblies. It leaves the temporary compiler workspace at the displayed path. Neither script installs the app.

Use a separate Windows test account. Setup replaces the current account's installed copies. It expects local fixed storage and ordinary directories without junctions. Uninstall leaves preferences and may leave a staging folder in local application data. Returning to the older official build is a separate manual installation. That build can resume sharing automatically with a stored ID and ignores this version's privacy preferences.
