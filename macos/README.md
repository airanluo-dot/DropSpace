# DropSpace for macOS 0.1.0 Beta 2

The Apple Silicon candidate targets macOS 26 or newer. Its Windows reference is
[1.4.0 Beta 1](https://github.com/airanluo-dot/DropSpace/releases/tag/v1.4.0-beta.1)
at `5bc2a79`. The working branch started from `f0febba`, which has the same Windows
`src` tree. The Mac product has independent versions and update feeds.

- [功能逐项核对及平台差异](docs/beta2/PARITY.md) · [灵动岛与摄像头区域](docs/beta2/ISLAND.md)
- [设置对照](docs/beta2/SETTINGS.md) · [本机 Agent 使用说明](docs/beta2/AGENT.md)
- [Build evidence and limits](docs/beta2/VERIFICATION.md) · [Install and upgrade notes](docs/RELEASE-NOTES.md)
- [Candidate builds](https://github.com/airanluo-dot/DropSpace/actions/workflows/macos-beta.yml)
  · [Published Beta 1](https://github.com/airanluo-dot/DropSpace/releases/tag/macos-v0.1.0-beta.1)

## Install the development build

Download the DMG and matching `SHA256SUMS-macos.txt` from the same build.
Quit DropSpace. If upgrading, back up **the entire** `~/Library/Application Support/DropSpace/macOS`
folder first. Drag the app to Applications and eject the disk image. Open the copy in
Applications. The separate ZIP contains the same signed application.

Beta 2 migrates the workspace database and retains a pre-migration SQLite snapshot.
External payloads and settings require the complete backup to roll back. The Beta 1
updater can reject manifests naming a newer Windows reference, so use the DMG.

**Locally ad-hoc signed. No Developer ID signature or Apple notarization.**
If macOS blocks a trusted copy on first launch, see [Apple's per-app instructions](https://support.apple.com/en-us/102445)
and the [distribution notes](docs/DISTRIBUTION.md). Previously granted per-app permissions
can require renewal. This branch does not publish a release or modify public feeds.

## Source map

| Layer | Main entry points |
|---|---|
| Native app | [DropSpaceApp](App/DropSpaceApp.swift), [WorkspaceModel](App/WorkspaceModel.swift), [MainView](App/MainView.swift), [SettingsView](App/SettingsView.swift) |
| Floating panels | [NativeIslandController](App/NativeIslandController.swift), [IslandWings](App/IslandWings.swift), [IslandRetrieval](App/IslandRetrieval.swift), [MusicWindowView](App/MusicWindowView.swift) |
| Domain | [DropSpaceCore](Sources/DropSpaceCore) owns settings, selection, search and transfer contracts, media policies, geometry and localizations. |
| Persistence and transport | [DropSpaceInfrastructure](Sources/DropSpaceInfrastructure) owns SQLite, payloads, downloads, signed package checks, module workers and device links. |
| System services | [DropSpacePlatform](Sources/DropSpacePlatform) contains AppKit, Core Audio, file events, networking and accessibility adapters. |
| Tools | [Update helper](Sources/DropSpaceUpdateHelper), [local Agent helper](Sources/DropSpaceAgentClient), [native workers](Workers) and [packaging](scripts/package.py) |

SwiftUI and AppKit render the app. The optional optical effect uses Metal, and QQ
authentication opens the provider's own pages in an isolated WebKit view. DropSpace
uses the native macOS menu bar and window system. Windows taskbar placement is excluded.

## Build from the repository root

Use an Apple Silicon Mac with full Xcode (validated with 26.6), Swift 6.2 or newer,
the official Metal toolchain, Python 3 and CMake 3.25 or newer. The first full build
fetches pinned worker sources and the verified fastText language model. The large
translation models remain optional downloads.

```sh
export CMAKE_BIN="$(command -v cmake)"
# Only if xcrun cannot find metal
xcodebuild -downloadComponent MetalToolchain
macos/scripts/build.sh
DROPSPACE_DATA_DIRECTORY="$(mktemp -d)" macos/build/Build/Products/Debug/DropSpace.app/Contents/MacOS/DropSpace
```

For Xcode development, build the helper products once with the script above, then
open `macos/DropSpace.xcodeproj` and select the DropSpace scheme. Run
`python3 macos/scripts/generate-project.py` after changing app source membership.
Run `python3 macos/scripts/import-localization.py` after updating the ten language
catalogs, native labels or shared release history. Use `macos/scripts/check-native.sh`
for Swift package compilation and native type checking without downloading the models.

## Produce a candidate

```sh
export CMAKE_BIN="$(command -v cmake)"
python3 macos/scripts/package.py --output macos/dist/candidate
(cd macos/dist/candidate && shasum -a 256 -c SHA256SUMS-macos.txt)
```

Choose a fresh output directory for every build. The package has one main executable
and five helpers. Packaging checks arm64, minimum macOS version, embedded resources,
code signatures, the ZIP and DMG and writes a platform manifest and build receipt.
The receipt records the exact commit and working tree state. A candidate package
does not establish Gatekeeper acceptance, real player permissions or device interoperability.

The [audit](scripts/audit-beta2.py) reads the Windows tag. Use a checkout with that tag
and run `python3 macos/scripts/audit-beta2.py --check` when the comparison changes.
The [Beta 1 release record](docs/BETA1-RELEASE.md) and earlier ledgers are historical.
