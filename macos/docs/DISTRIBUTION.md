# macOS Beta distribution policy

The current candidate is `macos-v0.1.0-beta.2`. Its Windows reference is
`v1.4.0-beta.1`. It requires an Apple Silicon Mac running macOS 26 or later.
This development branch produces downloadable artifacts without updating public feeds.
Windows and Mac packages have separate version numbers and application formats.

The application and every embedded executable use local **ad-hoc code signing**.
This detects changes to the signed contents. It does **not** establish the
developer's identity, provide a Developer ID signature, or constitute Apple
notarization. All public Mac download and release surfaces must say:

> Not notarized by Apple. No Developer ID signature. Locally ad-hoc signed.

Chinese disclosure: **未获 Apple 公证、无 Developer ID 签名；使用本地 ad-hoc 签名。**

## Installation instructions to validate against the final download

1. Obtain the Mac DMG and the matching checksum file from the same build.
   Compare its SHA-256 with that release's `SHA256SUMS-macos.txt` when checking
   download integrity. A checksum is not Apple identity authentication.
2. Open the DMG, then drag DropSpace into Applications (or your own Applications
   folder). Eject the disk image and open the copied application.
3. macOS may report that the developer cannot be verified or that Apple cannot
   check the application. After an attempted launch, if you trust this specific
   download, open System Settings → Privacy & Security → Open Anyway and confirm
   Open. macOS may request your local administrator authentication.
4. A managed Mac can disallow this exception. Follow its administrator's policy.
   If macOS reports damage or malware, stop and verify the download; do not treat
   that warning as ordinary proof of an unsigned developer.

These steps follow [Apple's opening guidance](https://support.apple.com/en-us/102445).
They do not require disabling Gatekeeper, SIP, or other system-wide protections.
Do not provide quarantine-removal commands as an installation step.

## Permissions after an ad-hoc update

An ad-hoc rebuild changes its code identity. During local development, the existing
DropSpace Accessibility switch remained on while macOS rejected the newer executable's
code requirement. Removing the stale DropSpace entry and adding the actual current
application in System Settings restored trust after the user unlocked the panel.
A new build may therefore require a renewed per-app authorization. Do not interpret
an enabled old entry as proof that the running build has permission, or modify the
system permission database to preserve access. The production downloaded update
and its permission experience still require validation.

## Evidence boundaries

`codesign --verify --deep --strict` checks signed bundle integrity. A successful
local unquarantined launch does not validate a browser-downloaded first install.
`spctl` policy rejection is expected for this distribution identity and must not
be relabeled as a passing Gatekeeper check. Record the actual warning, per-app
exception, copied location, launch, restart and update behavior on each tested
system. The policy initially had no downloaded-install evidence. On 2026-10-21, the public Beta 1 DMG was downloaded with Chrome quarantine, copied using Finder, and opened through the documented per-app Open Anyway flow with owner administrator authentication on macOS27.0.1. The welcome window and subsequent isolated workspace launch were observed; no global protection was disabled. Other OS versions remain unverified.

Earlier Beta 1 results are historical evidence. Beta 2 has a separate [comparison and verification record](beta2/PARITY.md).
Mac releases use `macos-v…` tags and `/api/macos/v1/` feeds. Windows packages keep the `v…` tags and `/api/v1/` feeds.

## Manual updates

Quit DropSpace and back up the whole `~/Library/Application Support/DropSpace/macOS` folder. Replace the application in Applications and reopen it. Renew per-app permissions if requested. Beta 2 creates a pre-migration SQLite backup before upgrading a Beta 1 database. Older versions cannot open the new schema. To downgrade, quit the app and restore the complete previous profile, including payloads and preferences. The SQLite backup alone covers database records.

Beta 1 can reject a manifest with a later Windows reference, so use the DMG for this upgrade. Posting a development branch never changes the public update feed.
