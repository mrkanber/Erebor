# Erebor

A password vault for Windows, organised by project: every project holds its VPN, RDP, SSH, database and account entries in one place.

English · [Türkçe](README.tr.md)

The vault is a standard KeePass file (KDBX 4, Argon2id), stored only on your own computer. No server, no account, no network access. The same file also opens in KeePassXC or KeePassDX.

The user interface is in Turkish.

## Features

- **Projects** on the left, entries grouped by type in the middle: VPN, RDP, SSH, database, account, note.
- **Fields per type**, e.g. alias / host / port / user / key file for SSH, engine / host / database / schema for databases. Any extra field can be added, and marked secret.
- **Click an entry to copy its password.** Copied values are kept out of the Windows clipboard history and cleared after one minute.
- **One-click actions:** open Remote Desktop, open an SSH session in Windows Terminal, copy a database connection string, open a website.
- **Two-step verification codes** (TOTP), shown live.
- **Drag and drop** entries onto projects or into the trash; Ctrl / Shift / Ctrl+A for multiple entries.
- **Import from Bitwarden** (unencrypted `.json` export): folders become projects, password history and TOTP come along, and the export file can be shredded afterwards.
- **Backup:** "Yedek al" copies the vault wherever you choose and checks the copy. Every save also keeps the previous version next to the file (`.yedek`).
- **Locks** when Windows locks (Win+L), when the PC sleeps, and when the app exits.
- **Mini tile:** a small always-on-top logo you can park on any monitor. Its spot is remembered per monitor layout and it comes back on screen if that monitor is gone. Tray icon included.
- Dark and light theme.

## Install

1. Download `Erebor-<version>-win-x64.zip` from Releases and extract it anywhere (for example `C:\Programs\Erebor`). Keep the `public` folder next to `Erebor.exe`.
2. Run `Erebor.exe`. Windows SmartScreen may warn because the app is not signed: **More info → Run anyway**.
3. Set a master password. The vault is created at `Documents\Erebor\Erebor.kdbx`. **There is no way to recover a forgotten master password.**

Requirements: Windows 10 or 11 (64-bit) with Microsoft Edge WebView2 Runtime, which Windows 11 already has. The release build includes .NET, nothing else needs installing.

Optional:
- Desktop shortcut: right-click `Erebor.exe` → Send to → Desktop.
- Start with Windows: put a shortcut to `Erebor.exe` with the argument `--baslangic` into `shell:startup`. Erebor then starts with only the mini tile, locked.

## Moving from Bitwarden

1. In Bitwarden: **Tools → Export vault → File format: .json** (not the encrypted one).
2. In Erebor: **İçe aktar → Dosyayı seç ve aktar**, pick the file.
3. Click **Dosyayı güvenli sil**: the export contains every password in plain text.

File attachments are not part of Bitwarden's JSON export.

## Where things are

| What | Where |
|---|---|
| Vault | `Documents\Erebor\Erebor.kdbx` (or any `.kdbx` you open) |
| Previous version | same folder, `.kdbx.yedek` |
| Settings, tile position | `%LOCALAPPDATA%\Erebor` |

Opening a specific file: `Erebor.exe C:\path\vault.kdbx` (does not change the saved setting).

## Build

.NET 10 SDK on Windows:

```
cd src\Erebor
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o ..\..\release\Erebor
```

## Security notes

- Encryption, key derivation and the file format come from KeePassLib (the library of KeePass 2.x), not from code written for this app.
- New vaults use Argon2id with 64 MiB memory and 16 iterations.
- The page inside the app is served in-process; nothing listens on a network port.
- Erebor has not been audited. Keep a backup of the vault somewhere other than this computer.

## License

GPL-2.0-or-later, because Erebor uses [KeePassLib.Standard](https://github.com/werdes/KeePassLib.Standard) (GPL-2.0-or-later), a port of the KeePass 2.x library by Dominik Reichl. See [LICENSE](LICENSE).
