# Installing DropSpace

## Recommended setup

Download `DropSpaceSetup.exe` from the official Stable GitHub Release and verify it against `SHA256SUMS.txt`. Check the chosen release notes for its signing status. Windows may warn about unsigned or unfamiliar builds; verify the official source and SHA256 checksum before deciding whether to run one. Never disable Defender or SmartScreen for DropSpace.

Setup uses Inno Setup 7.0.2 and installs per user without administrator rights. The default program directory is:

```text
%LOCALAPPDATA%\Programs\DropSpace
```

The wizard permits another writable directory such as `D:\Apps\DropSpace`. It creates a Start Menu shortcut and offers an optional Desktop shortcut. Windows Settings → Apps → Installed apps registers “DropSpace” with an independent uninstaller. The permanent installer identity is:

```text
AppId: E11EC281-BCE7-4F98-8EEF-2387E202CF0F
```

Program files and user data are separate. The selected install directory contains `DropSpace.exe` and the uninstaller. Database, settings, Clipboard payloads, cache, logs, backups and quarantine remain below `%LOCALAPPDATA%\DropSpace` for installed, portable and MSIX builds.

## Clean install

To start over, run `DropSpaceSetup.exe` interactively and select **App data → Clean install** on the additional tasks page. Review the selection, click **Install** and confirm the permanent deletion. The confirmation defaults to **No**. Setup never remembers this option. Silent installs and the updater always keep user data.

This resets all DropSpace editions sharing the current Windows profile. It permanently clears `%LOCALAPPDATA%\DropSpace`, including the database, stored copies, clipboard history, settings, backups, device and agent authorizations, caches, old sign-in files, models and optional components. It also removes DropSpace's startup value and its saved translation credentials from Windows Credential Manager. It leaves the system clipboard, original files, exports outside the data folder and external applications alone. Back up any copies you need outside the data folder first.

Before writing program files, Setup checks for a running instance, locked data and installation paths that lead into the data folder, including through a linked parent directory. After installing the program files, Setup clears the data folder first. It removes translation credentials only after confirming that the folder is gone, then removes the DropSpace startup entry.

If cleanup fails, Setup reports the error, skips launching DropSpace and returns exit code 9. Close the app and any open files, resolve access errors, then select and confirm **Clean install** again. Setup can retry remaining credentials or the startup entry even if the data folder is already gone. It cannot recover deleted files or roll back installed program files.

## Windows Share identity

DropSpace's permanent external-location package identity is:

```text
Name: AiranLuo.DropSpace.Identity
Publisher: CN=airanluo-dot
Application Id: DropSpace
```

The identity package contains only activation metadata and visual assets; the actual self-contained EXE remains in the selected Inno install directory. Microsoft requires the identity package to have a trusted signature. Consequently, an unsigned Preview Setup omits registration completely. It does not create or trust a self-signed certificate. When Artifact Signing credentials whose certificate subject matches the stable Publisher are configured, CI signs the EXE/MSIX/identity first, embeds the signed identity in Setup, and Setup registers it with the chosen install directory as `ExternalLocation`.

Windows Share registration guarantees availability in the full Share UI, not a fixed position in the Drop Tray suggestion strip. DropSpace Settings opens `ms-settings:multitasking` for the public Drop Tray option and never reads undocumented Shell state.

On first run, DropSpace asks whether to record the clipboard locally and start at Windows sign-in; neither checkbox is preselected. It saves that choice before recording or registering startup. Existing explicitly saved choices are preserved. Enabled startup uses the current-user entry and launches future sign-in instances with `--startup` hidden to the tray. Settings can change it without elevation. Uninstall always removes only DropSpace's startup value.

## Uninstall

Normal uninstall removes program files, the Start Menu/Desktop shortcuts, DropSpace install metadata and any future DropSpace-owned startup/protocol entries, but preserves `%LOCALAPPDATA%\DropSpace` for reinstall.

The uninstaller also presents “Also delete all DropSpace local data and settings”. Selecting it removes DropSpace translation credentials and deletes the exact `%LOCALAPPDATA%\DropSpace` app-owned root. It never reads `dropspace.db` for deletion targets and never follows Temporary Space references, so original files and folders elsewhere are outside the deletion scope. A signed Setup also unregisters `AiranLuo.DropSpace.Identity` in both uninstall modes so no orphan Share Target remains.

Silent equivalents for isolated automation are:

```powershell
unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PURGEDATA=0
unins000.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PURGEDATA=1
```

## Other channels

- `DropSpace.exe`: portable self-contained x64 build; no install/uninstall registration.
- `DropSpace-x64.msix`: unsigned alternative package for environments with an appropriate trust/signing policy.

No channel needs a separate .NET Runtime or Windows App SDK Runtime, PowerShell, a certificate install, or administrator privileges to run the application payload.

Current prerelease naming and compatibility are defined in [Beta migration](docs/dev/beta-migration.md). New releases use Beta; historical Preview identities remain unchanged.
