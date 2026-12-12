# DropSpace for macOS 0.1.0 Beta 2

- Quick retrieval searches files, clipboard history and results from the Island.
- On compatible Macs, Island content moves to either side of the camera area.
- A separate music window shows synchronized lyrics and playback controls.

## More changes since Beta 1

- Search large histories, expand file batches and see pinned items in the Island and the main window. Retry opening the workspace after fixing a storage or settings error.
- Adjust the Island for each display, switch to Liquid Glass and use the native settings toolbar to customize shortcuts, file handling, clipboard capture and playback.
- Resume interrupted downloads, adjust connections automatically and transfer files and clipboard items between paired devices.
- Use local lyrics or find timed lyrics from supported providers. Local translation can resume unfinished lines after a resource interruption.

## Installation

This build requires an Apple Silicon Mac running macOS 26 or later. Compare the DMG or ZIP with `SHA256SUMS-macos.txt` before use. Copy DropSpace to Applications, eject the DMG, then open the copied application.

**Not notarized by Apple. No Developer ID signature. Locally ad-hoc signed.** If macOS blocks a copy you trust, follow [Apple's per-app instructions](https://support.apple.com/en-us/102445). Leave system-wide protections enabled. Stop if macOS reports malware or damage.

## Upgrading from Beta 1

Quit DropSpace and back up the entire `~/Library/Application Support/DropSpace/macOS` folder before replacing the app. On first launch Beta 2 upgrades the workspace database. It saves a pre-upgrade SQLite snapshot beside the database. The snapshot excludes separate payload files. To return to Beta 1, restore the entire earlier profile while both applications are closed. Beta 1 cannot read the upgraded database.

Use the Mac DMG for this upgrade. The Beta 1 updater can reject the new release metadata because the Windows reference version has changed.

## System features

- Automatic positioning combines the screen’s safe areas with system window geometry and activity signals. A system surface can hide its live bounds. Use extra spacing in Island settings when necessary. The vertical view and expanded panel sit below the reserved area. On other displays, spacing follows the usable screen area and Island scale. Manual positions are saved per display.
- Optional contour measurement uses Screen Recording access to examine only the opacity of a selected system menu bar window near the camera. It is off by default and independent of optical glass. macOS can exclude protected surfaces from capture.
- The Island is black by default, independently of the workspace theme. Liquid Glass, ink gradients and acrylic use native materials. Optional optical effects need Screen Recording access to sample the area behind the Island. Audio spectrum, media control, notification banners and device connections have separate permission requirements.
- Player controls and timing depend on the connected application. Local AI translation needs a separate model download and sufficient memory. The included fastText model identifies languages.
- When connecting to Windows 1.4.0 Beta 1, start pairing from the Mac. The Windows sender currently limits new pairing requests to Windows peers. Confirm the same six digits on both devices.
- Internet sharing needs a compatible HTTPS backend. A managed Mac can restrict local-network discovery, automation or software installation. An ad-hoc update can require renewing permissions for this app.
