# Apple Music for Discord

Show friends what you're listening to on Windows. This small C# tray app reads Apple Music playback through Windows media controls and updates Discord Rich Presence with the song, artist, progress and matching album artwork.

**[Download the Windows installer](https://github.com/arunxdev-007/AppleMusicDiscord/releases/latest/download/AppleMusicDiscord-Setup.exe)** · [Releases and checksums](https://github.com/arunxdev-007/AppleMusicDiscord/releases)

> [!IMPORTANT]
> I don't have a code-signing certificate yet, so the installer and app are unsigned. Windows may show **Unknown publisher** or a SmartScreen warning. Download only from this repository's Releases page. Check the SHA-256 value against the release before installing. A matching hash verifies the file contents, but doesn't certify the publisher or guarantee safety. Keep Windows security protections enabled.

## Get started

1. On Windows 10 or 11, open the Apple Music and Discord desktop apps.
2. Run `AppleMusicDiscord-Setup.exe` and confirm installation. Open **Apple Music for Discord** from Start. You can discard the downloaded installer afterwards.
3. In the [Discord Developer Portal](https://discord.com/developers/applications), create an application and copy its numeric **Application ID** from General Information. Keep your client secret and tokens private.
4. Paste the ID into **Settings** and select **Save**. Play a song in Apple Music. If friends can't see your status, check activity sharing in Discord's privacy settings.

## Using the app

- Pause playback to clear the shared song. Choose **Stop sharing** to keep listening privately for the current session. Saving settings or reopening with a valid ID starts sharing again.
- Click the artwork to open Apple Music. Use the progress bar to seek, or skip tracks with the player controls.
- Show optional Apple Music and YouTube search buttons on your status.
- Minimize to the system tray. Right-click the tray icon to toggle sharing or exit. Starting with Windows is optional.

## Privacy and installation

The app connects locally to Discord's desktop client. Shared activity can include the track, artist, album, timestamps, cover URL and listening links. Even with Discord sharing stopped, the player sends song titles and artists to Apple's iTunes Search service for artwork and links while the app is open. Exit the app to stop lookups.

Setup installs for the current user under `%LOCALAPPDATA%\Programs\AppleMusicDiscord`. To remove it, exit the tray app and uninstall **Apple Music for Discord** in Windows Settings under Apps. Preferences and your Application ID remain in `%APPDATA%\AppleMusicDiscord`.

## Build from source

Run `build.cmd` on Windows with .NET Framework 4.8 and Windows PowerShell. It compiles the player and installer into `dist` and writes `SHA256.txt`. To check a downloaded installer, run this in PowerShell in your download folder and compare the result with the release checksum.

```powershell
Get-FileHash .\AppleMusicDiscord-Setup.exe -Algorithm SHA256
```

Independent project by Arun Kumar. Unaffiliated with Apple or Discord.
