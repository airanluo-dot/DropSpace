# Lyricify Backgrounds attribution and modification notice

Source: https://github.com/WXRIW/Lyricify-Backgrounds

Pinned commit: `cbef8a667c02a01707c78c7e76dc67d65cf161ed`.

Upstream package author: XY Wang; source maintained by WXRIW / Lyricify Backgrounds contributors.
Licensed under Apache License 2.0. The complete original `LICENSE.txt` is included unchanged.
No upstream `NOTICE` file was present at the pinned commit. Upstream copyright/license notices
are retained; this notice identifies the portions incorporated and local modifications.

Incorporated files from that commit:

- `Lyricify.Backgrounds.AppleMusicInspired.Ios.WinUI/AppleMusicIosRenderer.cs`
- `Lyricify.Backgrounds.AppleMusicInspired.Ios.WinUI/SwapChainPanelPresenter.cs`
- `Lyricify.Backgrounds.AppleMusicInspired.Ios.Shared/Rendering/AppleMusicIosMesh.cs`
- `Lyricify.Backgrounds.AppleMusicInspired.Ios.Shared/Resources/AppleMusicIosBackground.hlsl`
- Settings portion of `Lyricify.Backgrounds.AppleMusicInspired.Ios/AppleMusicIosBackground.cs`

DropSpace modifications (2026-10-23):

- Use the existing DropSpace .NET 10 / Windows App SDK 2.5.1 targets, preserving the native
  Direct3D 11 composition swap-chain, mesh and HLSL pipeline. Vortice.Direct3D11 3.2.0 and
  SharpGen.Runtime 2.4.2-beta retain the pinned renderer's API versions.
- Remove upstream global audio analysis/capture and audio-device providers completely.
  Accept only a fresh amplitude supplied by DropSpace's existing process-loopback service.
  Without fresh samples, pulse amplitude decays to zero while the mesh continues ambient motion.
- Remove URL/file artwork loading and host-session/provider abstractions. The public control
  accepts bounded in-memory artwork, uses generation fencing for replacement/close, and releases
  its graphics resources on unload or disposal. No upstream player, lyric UI, or audio engine is included.
- Add reduced-motion/paused/hidden scheduling, bounded recovery and faults, and deterministic
  cleanup. Artwork still crossfades through the upstream texture pipeline.
- Use the .NET 10 `in Guid` COM signature, clean up partial panel attachment, and bound the
  upstream GPU-completion polling loop to 100 ms so a stalled device cannot spin indefinitely.
- Add provenance headers to incorporated source files; keep mesh/shader calculations intact.

DropSpace modifications (2026-10-26):

- Give the four artwork layers different bounded scale responses to the shared audio envelope.
  The host uses the existing island audio-response mapping and process-loopback frames; no
  additional capture source, playback clock or audio monitor is introduced.

DropSpace modifications (2026-10-29):

- Allow an optional swap-chain alpha mode in `SwapChainPanelPresenter`. Music retains
  its original Ignore mode; the independently implemented island material requests
  premultiplied alpha for its existing rounded silhouette.

On 2026-11-12 DropSpace exposed the native swap-chain address to its explicit island
diagnostic so PresentMon events can be matched to the glass surface.

DropSpace modifications for 1.4 Beta 1 (2026-12-12)

- Render the final BGRA8 pass into the Direct3D 11 swap chain. Release its view before
  resize, reuse the transform while scale and size are unchanged, and read diagnostic
  pixels before presenting. Both the mesh and pixel calculations are unchanged.
- Remove per-frame event queries, flushes and CPU polling. Keep synchronized presentation
  and device recovery, including recovery from resize failures.
- Bind the shared quad and blur viewport once per frame. Reuse matching blur
  textures and compute a second backdrop during a transition only when audio
  changes the layer scales. Both composite inputs retain the same pixel values.
- Precompile the twelve unchanged music shaders when FXC is available. The shared
  loader caches bytecode across windows and uses the original shader profiles and
  compiler flags in development builds without FXC.
- Pass the same bitmap conversion result from a single background worker to the
  renderer. Only commit artwork for the current request. Copy tightly packed rows
  together, retaining row-wise copies for other strides.
- Let the host schedule device recovery even when motion is disabled. Size the render
  surfaces on layout, settings and device changes.
- Settle an in-flight artwork crossfade on the current cover and clear the last
  audio pulse when the user switches to reduced motion.

- Let a resized glass frame supersede a queued frame with obsolete dimensions.
  The music presenter retains its existing sync interval.

DropSpace modifications for 1.4 motion review (2026-12-15)

- Bound the opaque lyric mesh from its two endpoint grids at creation. Draw
  the underlying material only where the grid can expose it. Preserve both
  windings, the existing vertex positions, pixel shaders and full blur kernel.

The local `MusicFlowBackground.cs` control, its lifecycle adaptation, and the
`LiquidGlass/` capture/renderer/shader are DropSpace code.
