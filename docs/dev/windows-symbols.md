# DropSpace Symbols on Windows

Every new Windows product icon must come from Framework7 Icons or be drawn by adapting a documented Framework7 base. This includes modules, action menus, settings, placeholders, players, widgets and the Island. Do not add a second icon library for missing artwork.

## Sources and keys

- `2.3.1/name` refers to [Framework7 Icons v2.3.1, src/name.svg](https://github.com/framework7io/framework7-icons/tree/c975593253c5f115f03ed5186ad422be335b9232/src).
- `5.0.5/f7/name` refers to [Framework7 Icons v5.0.5, src/f7/name.svg](https://github.com/framework7io/framework7-icons/tree/352fd2d56f96aa5f3b3b6882b2f7555126eea16a/src/f7).
- Use those directories for base artwork. Exclude `src/sf`, Apple exports, font dumps and third-party reuploads. Preserve the [MIT notice](../licenses/framework7-icons-MIT.txt) in the Windows payload. Only the selected path data is compiled into the app.
- The [catalog](../../src/DropSpace.App/Controls/SymbolPaths.cs) pairs each key with its source name. Names match the Mac interface where applicable. Windows uses its own drawing, macOS continues to use the system symbol. Windows-only layers and selection variants can have additional keys.

| Meaning | Normal | Active or alternate |
| --- | --- | --- |
| Temporary Space | `tray` | `tray.fill` |
| Folder item | `folder` | keep distinct from the tray |
| Clipboard | `clipboard` | `clipboard.fill` |
| Pinned | `pin` | `pin.fill` |
| Settings | `gearshape` | `gearshape.fill` |
| Remove download history | `trash` with the localized label | keep `xmark.circle` for cancelling an active download |
| Playback action | `play.fill` | `pause.fill` while playing |
| Clipboard capture action | `play.circle.fill` when paused | `pause.circle.fill` while capturing |

Keep widget names aligned with [WidgetID.symbol](../../macos/App/WidgetViews.swift) and quick actions with [QuickAction.symbol](../../macos/App/QuickActionLabels.swift). Never use file names or module strings as path data. Map module declarations through `DropSpaceSymbol.ModuleKey`.

## Native-size checks

The shared control uses the untransformed geometry at 24 DIP. Assigning an
identity scale after the data was set produced empty pixels for all 78 symbols
at this size on the Windows 26100 test desktop. An icon with valid data can
still be blank. The music visual diagnostic reads two rendered discs with
opposite property orders while resizing through 24, 16, 24 and 32 DIP.
Compare the actual layers on both themes when changing this control.

## Adding a symbol

1. Search for an existing key. If none fits, pick the closest approved base above. Keep the same silhouette family, rounded joins and optical weight. Record the version, base and any redrawing above the new catalog entry. Resolve source transforms and expand strokes to closed outlines. Normalize to a 24 by 24 square, center optically, allow about 1–2 units of space and round coordinates to two decimals. Combine overlapping shapes before exporting even-odd path data.
2. Use `<symbols:DropSpaceSymbol SymbolKey="tray" IconSize="20" />` with `xmlns:symbols="using:DropSpace.App.Controls"` or `new DropSpaceSymbol { SymbolKey = "tray", IconSize = 20 }`. For changing actions bind the semantic key and notify when the underlying state changes. Share the same component between XAML and C#.
3. Let the control inherit foreground. Place secondary graphics on separate layers for opacity or theme brushes. Preserve the parent button's native focus, hit area, action label, motion preferences and tooltip. Icon size defaults to 16 DIP. Check small sizes, large scaling, light/dark and high contrast, including checked, disabled and pressed controls. Check missing artwork and real thumbnails independently.
4. Run `node scripts/check-windows-symbols.mjs` and compile the Windows App and XAML. Compare representative before/after renders at the same size. Keep previews and font files out of app resources.

This rule covers artwork supplied by DropSpace. Leave Windows control templates and window chrome, shell file thumbnails, external application identities, user artwork and the DropSpace brand under their respective owners.
