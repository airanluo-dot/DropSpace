# App and UI guide

## Product surfaces

- The main window has Space, Clipboard, Pinned and Music, with Settings in the navigation
  footer. Item search spans collections and preserves source labels. See `src/DropSpace.App/Views`
  and `src/DropSpace.App/ViewModels`. `CardRows` publishes replacements to the main list
  and Island retrieval. The main list keeps folded members in its underlying projection.
- The registered `WindowsMediaSessionService` feeds one `MediaPlaybackClock`
  in `MediaExperienceService`. Inspect `RenderFrame`, `MediaViewModel` and
  the view that owns presentation. The production lookup selects Rules.
  `Views/Music/LyricsRowCollection.cs` manages the virtualized rows in
  `MusicPage` and `MusicWindow`. The separate player owns word fill, blur and interludes.
  [Playback and provider checks](../../../../docs/dev/1.4-beta5-verification.md)
  distinguish session timing, recording identity, translation and visible output.
- `AiLyricsSettingsCard.Connections.cs` and `TranslationProfileEditor.cs` own
  translation preferences. Follow `AiLyricsService` to `LyricsTranslationProvider.cs`,
  `ChatTranslationClient.cs` and `TranslationProfileStore.cs`. The built-in runner and
  optional CUDA packages use reviewed files in `scripts/ai-model-qa/evidence`.
  See [credential and network boundaries](../../../../PRIVACY.md).
- Compact and expanded Island views live in `src/DropSpace.App/Views/Island`.
  `OverlayWindow.xaml.cs` and App services handle placement, input and motion.
  Windows Graphics Capture and glass shaders live in `src/DropSpace.MusicBackground/LiquidGlass`.
  For sampling or presentation changes, `-CheckProjection` in `scripts/Measure-LiquidGlass.ps1`
  checks alignment after desktop composition. See [Windows motion](../../../../docs/dev/windows-motion.md).

## Visual language

Follow the affected WinUI pattern in [Design system](../../../../DESIGN_SYSTEM.md) and
the interaction in [UX](../../../../UX.md). Keep Space and Clipboard distinguishable.
Pinned and Search share item visuals. Use [DropSpace Symbols](../../../../docs/dev/windows-symbols.md)
for Windows icons. When previewing Island transitions, check alignment during interruption
and reversal.

## How the application interfaces fit together

Follow the view through its view model to the Core contract. Find the registered implementation
in `src/DropSpace.App/App.xaml.cs` and follow it into App or Infrastructure.

In `src/DropSpace.Core`, use `Abstractions` for repositories, settings, storage, localization,
startup and updates, `Media` for sessions and NetEase integration, `Lyrics` for providers and
documents, `Actions` for item actions and image transforms, and `Preview` for providers and caches.

## Adding or extending a feature

Keep UI-only work in the affected view and view model. For optional workers and their host
integration, see [Module owners](../SKILL.md#module-owners).

Use existing localization resources for user-facing changes.

```text
src/DropSpace.App/Strings/<code>/Resources.resw
installer/localization/<code>.isl
localization/languages.json
```

Core embeds the ten-language catalog. The [localization guide](../../../../docs/dev/interface-localization.md)
covers incremental reviews and lyric translation targets.
