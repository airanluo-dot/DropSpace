# App and UI guide

For every new Windows app icon, use Framework7 Icons directly or adapt a documented Framework7 base.
See [DropSpace Symbols](../../../../docs/dev/windows-symbols.md) for the shared keys and source rules.

Use this reference when changing the Windows application, its user interface, or an internal
service contract.

## Product surfaces

- The main window has Space, Clipboard, Pinned and Music, with Settings in the navigation
  footer. Item search runs within the current collection. See `src/DropSpace.App/Views`
  and `src/DropSpace.App/ViewModels`. `CardRows` publishes replacements to the main list
  and Island retrieval. The main list keeps folded members in its underlying projection.
- **Dynamic Island:** compact and expanded quick-access surfaces live under
  `src/DropSpace.App/Views/Island`; overlay lifecycle, placement, material, and motion services
  live under `src/DropSpace.App/Services`. Windows Graphics Capture and the glass shaders
  are in `src/DropSpace.MusicBackground/LiquidGlass`. For sampling or presenter changes,
  the optional `-CheckProjection` in `scripts/Measure-LiquidGlass.ps1` checks registration
  after desktop composition. See [Windows motion](../../../../docs/dev/windows-motion.md).
- **Core behavior:** reusable models, policies, state machines, and service contracts live in
  `src/DropSpace.Core`.
- **Infrastructure:** SQLite, payload storage, update transports, previews, lyrics, networking,
  and other concrete adapters live in `src/DropSpace.Infrastructure`.
- **Composition root:** `src/DropSpace.App/App.xaml.cs` registers the implementations used by
  the running app.

## Visual language

Follow the affected WinUI pattern in `DESIGN_SYSTEM.md` and the interaction described in
`UX.md`. Keep Space and Clipboard distinguishable. Pinned and Search share item visuals.
For Island motion changes, inspect the transition when a preview is available, including
interruption or reversal. Check that content stays aligned with the moving window.

## How the application interfaces fit together

The usual flow is:

```text
View -> ViewModel -> use case or Core interface -> App/Infrastructure implementation
```

Core interface entry points are easy to discover in:

- `src/DropSpace.Core/Abstractions` for repositories, settings, storage, localization, startup,
  and updates;
- `src/DropSpace.Core/Media` for media-session and NetEase enhancement contracts;
- `src/DropSpace.Core/Lyrics` for lyric providers and documents;
- `src/DropSpace.Core/Actions` for item actions and image transforms;
- `src/DropSpace.Core/Preview` for preview providers and caches.

Concrete implementations are normally registered in `App.xaml.cs`. When tracing an interface,
search for its registration there, then follow the implementation into `DropSpace.App/Services`
or `DropSpace.Infrastructure`.

## Adding or extending a feature

A built-in feature may involve a Core model or interface, an implementation in App or
Infrastructure, registration in the composition root, a ViewModel-facing operation, and a XAML
surface. Small UI-only changes may need only the existing View and ViewModel. Follow the nearest
working feature.

Optional officially delivered code follows `docs/dev/feature-modules.md`, the worker template under
`modules/templates/worker`, `FeatureModuleRuntime` and the host-rendered `FeatureModulePage`.
Keep package IO, lifecycle and UI separate; keep current music/item behavior built in.
Long-lived statuses own `AppUiMessage` keys and raw arguments.

Localized XAML and imperative strings are under:

```text
src/DropSpace.App/Strings/<code>/Resources.resw
installer/localization/<code>.isl
localization/languages.json
```

Shared visual values should come from the existing resource dictionaries and design tokens. The
current code is the best example of how a specific control, service, or registration is wired.
Core embeds the shared ten-language catalog. The interface localization contract describes
incremental translation review, the independent permanent Chinese/English lyric target and gate.
