# DropSpace Design System

Status: Fluent design specification v1. No visual prototype was generated in this phase.

## Direction

Use Windows 11 Fluent design as a native utility, drawing structural cues from Windows Settings and PowerToys: calm Mica foundation, restrained cards, compact rows, clear status, and native menus. Avoid dashboard metrics, oversized marketing headings, floating glass panels, and excessive gradients.

## 1.1 Beta4 island material

The island's background defaults to liquid glass: blur 2, refraction 100%,
dispersion 75, dark overlay 0%, and Ink glass (black-to-glass gradient) enabled. Only the
background changes. Content, typography, toolbar, geometry, hit targets and motion
retain their existing implementation. Settings can select the previous Desktop
Acrylic material. Unavailable capture, high contrast, reduced effects, disabled
transparency and remote sessions retain the existing Acrylic/solid fallback policy.
Live glass excludes the island from screenshots/recordings to prevent capture feedback.

The material selector offers Acrylic and Liquid Glass. Acrylic collapses all five
glass parameters and the refresh-rate selector, retaining their values. Liquid Glass
offers Ink glass, vertically flipped Ink glass and Ultra-clear glass. Flipping the ink
reverses only the vertical tint. All three use light text and controls through the dark content theme,
independent of the saved Acrylic theme. High-contrast resources remain system-owned. Switching back to
Acrylic restores its original theme choices and saved selection. Resident display
defaults to off. The idle content selector defaults to None and also offers Logo and local time.

On Windows, a compact Island with no content uses the same 290:110 proportion when
resident, temporarily awake or waiting to hide. The optional 24-DIP logo is centered
inside that shape. If a resident module supplies text, the Island uses its 180 × 40 DIP
text layout with either logo setting. The three-dot music interlude uses 476:110.
Compact scale and monitor fitting apply to the entire capsule.

Glass refresh settings offer Standard (the existing 30 Hz consumption cadence), High
(60 fps), Very high (120 fps) and Ultra (the island monitor's current refresh rate).
Standard remains the default. Higher tiers consume fresh frames with bounded,
coalesced notifications; unavailable frames are never interpolated or replayed.

Expanded glass refraction width is adjustable from 25% to 150%, defaulting to
100%. Beta5 defines the previous 200% visual effect as the new 100% baseline.
Persisted renderer units remain unchanged (UI percent × 2), preserving existing
custom settings and appearance without a settings migration. The setting
extends the inward influence range without multiplying displacement strength;
compact glass remains at 100%. Existing expanded-content animation progress blends
the width smoothly; no new content animation, geometry or hit target is introduced.

The following Beta.25 shape and theme rules remain in force; its Acrylic-only
material description is superseded by the user-requested Beta4 default above.

## Beta.25 island surface

The fixed host remains transparent. Only the bounded SystemBackdropElement owns
Desktop Acrylic, using an island-specific input-active configuration so unfocusing
the no-activate window does not replace its material. Surface has no outer stroke
or shadow. The island owns an independent Follow Windows/light/dark appearance preference.
Follow Windows uses the existing WinUI app-appearance source, while the main
window retains its own theme. Theme resources refresh all content and interaction
states, including outgoing content during transitions.
High contrast and reduced-effects policies retain a readable solid fallback.
IslandGeometry supplies the visible shape; animated values feed both XAML material
corners and the native region. SetWindowRgn coordinates include the actual client
inset and use exclusive right/bottom bounds, avoiding a one-pixel dark rim.

Music surfaces keep a bounded lyric viewport with explicit loading, not-found and
failure states. Current-line highlighting and compact auto-scroll use the same
track-relative clock as the expanded player, and session/DPI/theme changes clear
stale presentation state before the next frame is rendered.

## Preview.14 transient motion and material (historical)

The Dynamic Island is a bounded transient surface, not a general glass layer. On capable Windows 11 systems it may use `SystemBackdropElement` with `DesktopAcrylicBackdrop`; the main window remains on its existing Mica/base policy. Windows 10, high contrast, disabled advanced effects, and unavailable backdrop APIs use the opaque solid surface.

Motion tokens are `OverlayMotionTokens.InstantMilliseconds=0 ms`, `OverlayMotionTokens.FasterMilliseconds=83 ms`, `OverlayMotionTokens.FastMilliseconds=167 ms`, `OverlayMotionTokens.NormalMilliseconds=250 ms`, and `OverlayMotionTokens.SlowMilliseconds=333 ms`. Geometry uses a critically damped, low-overshoot morph; opacity/content/elevation use their own profiles. Incoming content waits about 35–60 ms and fades over 120–167 ms with a 4 DIP visual offset; outgoing content fades in about 83–100 ms. Hover is a low-opacity overlay, never a replacement for the Acrylic/base brush. Press uses a 0.985 content scale, and accepted-drop confirmation compresses inward to 0.97 and returns to 1.0 without outward expansion.

Reduced motion removes bounce, overshoot, noticeable translation, and noticeable scale. Geometry is immediate or completes within roughly 83 ms; content uses a 0–83 ms opacity transition; drop confirmation is an instant state change with a short border/highlight cue. High contrast owns the final colors and stroke resources.

## Design principles

- Content first; material stays behind content.
- Density supports scanning without becoming cramped.
- State is communicated by text/icon/shape, never color alone.
- Native control behavior beats custom visual novelty.
- Privacy and errors remain visible but non-alarming.

## Typography

Use system Segoe UI Variable through WinUI theme resources.

| Role | Size | Weight | Use |
|---|---:|---:|---|
| Display | 28 | 600 | Empty-state/title moments only |
| Page title | 24 | 600 | Top-level page |
| Section title | 18 | 600 | Groups and settings sections |
| Body strong | 14 | 600 | Item title |
| Body | 14 | 400 | Standard content |
| Caption | 12 | 400 | Metadata/status |
| Code | 13 | 400 | Code/path preview, Cascadia Mono fallback |

Respect Windows text scaling; do not clamp user accessibility sizes.

## Color

Use theme resources and system accent rather than fixed palette values.

- Window foundation: Mica with system fallback.
- Content layer: `LayerFillColorDefaultBrush`/equivalent theme resource.
- Cards: `CardBackgroundFillColorDefaultBrush` and standard stroke.
- Accent: system accent for focus, selection edge, and primary actions.
- Error, warning, success: system semantic brushes with accompanying icon/text.
- Color swatches show a checker/outline when very light or transparent.

Custom hard-coded colors are limited to content previews such as a captured color value.

## Spacing

Base grid: 4 effective pixels.

- 4: icon/text micro-gap.
- 8: control internal gap.
- 12: compact row padding.
- 16: card/group spacing.
- 24: page gutters on compact widths.
- 32: page gutters on wide widths and major section separation.

## Corner radius

Use platform tokens where available.

- Small controls/chips: 4 px.
- Cards, search box, dialogs: 8 px.
- Quick Panel window content: 12 px only if the window chrome supports it naturally.
- Do not nest several rounded containers without a hierarchy reason.

### Widget and settings layout on Windows

Use `WidgetFace.Radius` (12 DIP) on the outside of editor cells, drag previews,
action buttons and data tiles. A multi-cell item owns one uninterrupted surface.
Measure its primary content first. Keep a complete caption when it fits, use the
widget symbol for a long data label, and retain names and actions for assistive
technology. Restrict downscaling to readings and artwork inside the fixed grid.
Preserve the full labels in the editor selection, automation names and tooltips.

Use `SettingsLayout` for section headings, related rows, cards and disclosures.
Allow explanatory text to wrap. Let the actual pane width determine whether a
control belongs beside its label or below it. Keep slider rails stable as values
change. Use native WinUI focus, menu, navigation and contrast behavior.

## Materials

### Mica

Legacy primary-window backdrop. The current local design uses focus-independent Desktop Acrylic for the main window as well as the island.

### Acrylic

Use a dedicated focus-independent Acrylic instance for the main window and the bounded island. Losing activation must not deliberately select a solid material. Keep page roots transparent; content cards may retain legibility surfaces. System accessibility and unsupported-composition fallbacks still apply.

### Fallback

High contrast, battery saver, remote sessions, unsupported hardware, or OS policy may remove transparency. Every surface must remain complete with solid theme brushes.

## Icons

- Every new Windows app icon must use [Framework7 Icons](https://github.com/framework7io/framework7-icons) directly or adapt a Framework7 base. Record the upstream name and any drawing changes in the [DropSpace Symbols catalog](src/DropSpace.App/Controls/SymbolPaths.cs). Use the [contribution guide](docs/dev/windows-symbols.md) for sources, geometry and review.
- Reuse the same semantic keys as the Mac app. macOS continues to draw native SF Symbols. Keep Apple assets out of the Windows build. Do not add other icon libraries, private font codes or emoji.
- Use 16 DIP in rows and menus, 20 DIP for navigation and 24 DIP for supporting graphics. Preserve the existing button targets, keyboard focus, localized accessible names and tooltips. Check light, dark, high contrast and reduced motion.
- Keep the brand, file previews, external app identities and control chrome supplied by Windows intact.

## Layout components

### App shell

`NavigationView` left pane, integrated title bar, global search, transparent page root, bounded content width only for Settings.

### Item row

48–64 px minimum height depending on preview. Structure: type icon/thumbnail, title and metadata, state badge, primary action, overflow. Multi-line text caps at two lines in collection views.

### Card

Use for settings groups, empty states, and image previews—not every list row. Border and background come from theme resources.

### Buttons

- Primary: one per focused surface.
- Standard: normal actions.
- Subtle: row actions and toolbar icons.
- Destructive: confirmation surface only; removal from DropSpace is not styled like deleting a disk file.

### Context menu

Native `MenuFlyout`, standard ordering, separators by action group, keyboard access, Acrylic/system backdrop.

## Interaction states

- Hover: theme hover fill; never reveal the only way to perform an action.
- Pressed: theme pressed fill and subtle scale only if platform control provides it.
- Selected: accent edge/fill plus selection semantics.
- Focused: visible system focus rectangle, not replaced by selection.
- Disabled: platform disabled resources and explanatory tooltip when useful.
- Missing: warning icon, neutral tinted surface, explanatory text.
- Dragging: source opacity change plus standard drag visual.
- Drag over: 2 px accent border, soft accent fill, explicit operation text.
- Paused: persistent status chip and text; not red unless recording failed.

## Motion

- Prefer system connected/entrance animations and theme transitions.
- 100–200 ms for local state changes; no decorative loops.
- Quick Panel should appear promptly with restrained opacity/scale using platform composition.
- Honor system animation and reduced-motion settings; correctness never depends on animation completion.

## Light and dark modes

- All colors come from theme resources except user content.
- Thumbnails have a neutral boundary in both themes.
- Validate contrast of accent selection with custom system accent colors.
- Images and color swatches are not automatically tinted.

## High contrast and accessibility

- Support high-contrast themes without Mica/Acrylic dependency.
- Minimum text contrast follows WCAG AA where platform resources do not already ensure it.
- Controls expose name, role, state, value, and help text via UI Automation.
- Reading order equals visual order.
- Status changes important to the current task use live-region announcements without announcing every clipboard event.
- Never expose captured clipboard text through an accessibility announcement unless the user focused it.

## Responsive and scaling rules

- Under 840 px width, collapse NavigationView and details pane.
- Under 720 px, toolbar actions move into overflow; minimum window prevents unusable layouts.
- Use effective pixels, XAML layout, and rasterization-scale-aware thumbnails.
- Test 100%, 125%, 150%, 200%, mixed-DPI display moves, RTL readiness, and 200% text scaling.

## Gradient text

Use `BrandTextStyle` for colored text and `.brand-ink` on the website. Each text element uses its
own static gradient from `branding/text-gradients.json`. Key recycled elements by content so
scrolling and loading more entries preserve their colors. Use the system text color in high contrast.

## Content language

- Short, direct, non-technical.
- Say “Remove from DropSpace,” never “Delete file.”
- Say “Clipboard recording is paused,” not “Listener disabled.”
- Explain best-effort limits near exclusions and sensitive-data controls.
- Do not show full sensitive payloads in transient messages.

## Visual review checklist

- Does the UI still work with transparency off and high contrast on?
- Are Space and Clipboard distinguishable without relying on page location?
- Are hover-only actions reachable by keyboard/touch?
- Are long file paths and text constrained without hiding critical status?
- Is one primary action visually clear per surface?
- Do density, corners, icons, and typography use Windows tokens consistently?
