# DropSpace Website

The official ten-language static website for [DropSpace](https://github.com/airanluo-dot/DropSpace) is generated from `website/_source`. Generated production files exist only in the Pages artifact and are never committed to `main`.

## Pages and language selection

The homepage keeps the three Windows package choices together. Its Mac links open the dedicated [Mac page](https://airanluo-dot.github.io/DropSpace/macos/) with a channel label, a separate release history, chip and OS requirements, DMG and ZIP downloads, checksums, and installation and upgrade instructions. The generic header button takes visitors to the download options. On a detected Windows desktop it retains the direct stable installer shortcut. The explicitly labelled Windows download always opens that installer.

Both builds use `macWebsiteRelease` in `src/platform.js`. The page and sitemap entry become available with a validated public Mac Beta 2 or later. A Windows-only snapshot or the historical Beta 1 feed retains the previous redirect. The Windows update routes stay under `/api/v1/` and the Mac routes under `/api/macos/v1/`, even when the Mac page is hidden. The Mac illustration combines native music and Island windows with sample lyrics and a simulated camera area. Not notarized by Apple. No Developer ID signature. Locally ad-hoc signed.

After publishing a Mac release, run `gh workflow run deploy-website.yml --ref main -f macos_tag=macos-v0.1.0-beta.2` with its exact tag. The protected Pages environment permits deployments from main. This invocation verifies the published Mac assets and feeds alongside the current Windows Stable.

The official homepage is `https://airanluo-dot.github.io/DropSpace/`; its changelog is `https://airanluo-dot.github.io/DropSpace/changelog/`. Each content page has one canonical address shared by all ten languages. Canonicals and the sitemap list only these pages; there are no language-specific `hreflang` promises.

`localization/languages.json` is the shared App/website source for supported language codes, native names, matching rules and product terms. English source strings and complete translations live in `src/locales/<language>.json`; templates bind stable semantic resource IDs through `data-i18n` and `data-i18n-attrs`. Reword existing resources without replacing their IDs.

The runtime uses a saved manual language first, then walks `navigator.languages` in preference order, matching an exact code before language/script/region fallbacks. Traditional and Simplified Chinese remain distinct. English is the final fallback. The selector displays native names and changes text, accessibility attributes, controls, dates and the page language immediately.

`src/localization-runtime.js` is bundled with all ten resources as a content-hashed, local asset. An early initialization limits wrong-language flashes; a bounded visibility fallback keeps interrupted loads usable. Browser storage failures do not prevent switching. In that case internal navigation carries a temporary `ds-language` query parameter, which the destination consumes and removes. The page's canonical address is unchanged. Without JavaScript, complete English content, navigation and download links remain available.

Legacy `/en/`, `/zh-cn/` and their `changelog/` pages remain compatibility documents. They select the old link's language and forward to the matching unified page, preserving query parameters and fragments. They are excluded from the sitemap and carry unified canonicals. Both directory routes and explicit `index.html` legacy documents work on Pages.

## Content boundaries

Evergreen features, interface labels, demonstration controls and accessibility text use the ten resources. Sample file names, copied user content, song names, original sample lyrics, brand names and fixed protocol identifiers keep their actual content. No lyric body, generated translation, model instruction or AI protocol belongs in the interface resource catalogs.

The lyric story describes two permanent translation targets: Simplified Chinese and English, chosen independently of the interface language. The illustration does not perform website AI inference. Only its interface explanation and controls are localized; the original sample lyrics and translated sample pair remain unchanged.

The full changelog and homepage highlights use the shared, hand-edited
[`localization/release-history.json`](../../localization/release-history.json). The changelog lists
all dated Windows entries. When enabled, the Mac page lists all dated Mac entries. Both use the same editorial comparison rule as GitHub and the app. The homepage pairs the latest release from the validated feed with its entry by tag.
English is the static default. The language selector renders Simplified or Traditional Chinese
summaries in those interfaces. The [release history guide](../../docs/dev/interface-localization.md#release-history)
covers new entries and Island design. The homepage refreshes from the same curated highlights in `latest-change.json`. Stable download links and the updater feed
continue to use validated release metadata.

## Build and focused verification

```bash
npm ci
npm run sync-releases
npm run build
```

Both `build` and `build:static` execute the lightweight localization completeness gate before generating output and verify route/resource contracts in the built artifact afterward. The gate uses the shared language catalog and reviewed source fingerprints. Missing, empty, stale or placeholder-invalid required translations block publication; English runtime fallback is never counted as a completed translation. It also checks references, XML/JSON, native menus, packaging consistency, unified routes and new visible text that bypasses resources. Failures identify language, resource ID, file and issue. Structural completeness does not establish translation semantic quality.

For subsequent copy changes: extract new/changed text, update only affected translations, record a genuine revision or explicit per-resource confirmation, run the completeness gate, and review changed wording and affected layouts as needed. Never copy English into translations or refresh fingerprints in bulk to clear stale entries. Release bodies and explicit fixed/sample-content exceptions are excluded from ten-language completeness.

`npm test` builds the site offline, checks the Windows installer and release-feed exclusions, and verifies the light/dark wallpaper candidates, CSP, and static control fallbacks.

The browser revalidates releases while the page is visible, after reconnecting and on a history restore. The homepage applies Windows links and highlights together only when both feeds identify the same build and latest publication. A malformed, older or partial response leaves the last verified data in place. The Mac channel updates independently and uses the same manifest for the homepage badge, system requirements and downloads.

Production sync is fail-closed: `sync-releases` must fetch and validate authoritative GitHub Releases before deployment. Network, HTTP, JSON, contract, Stable-release or required-asset failures retain the previous successful Pages deployment. The committed `data/releases.json` is only a local/PR fixture and is never a production fallback. Asset names are content-hashed, Pages deployment is atomic, and the existing per-document CSP remains enforced.

## Page and interaction architecture

The homepage, Mac page and changelog share `src/header.html` and `src/footer.html`. The build resolves their links for each page and hosting target. Keep two-line product headlines short and free of punctuation. The Simplified Chinese title uses two spaces in `拖进来  暂存好` and none in `需要时再取走`. Center each line independently.

- `src/styles.css` owns the typography, layout and accessible control defaults. `navigation.css`, `showcase.css`, `stories.css`, `downloads.css`, `liquid-glass.css` and `accessibility.css` cover navigation, the desktop preview, product stories, downloads, materials and accessibility preferences. The build combines them into one content-hashed stylesheet. Inter and Noto Sans SC are local subsets. The remaining characters use the platform fonts.
- `src/navigation.js` retains the menu motion adapted from [HOYOPRO at 767f967](https://github.com/airanluo-dot/HOYOPRO/tree/767f9678efaf832f4301ce8ab9a7c56f331be05d/public). Features leads to the first story. On desktop, hover or press Arrow Down to see the feature previews. On mobile the drill-in button opens that list. Back and a right swipe return to the main menu. Escape dismisses the menu and restores focus.
- `scripts/showcase.mjs` bundles the React components in `src/showcase/` with Preact’s compatibility renderer for the browser. React DOM renders the beam at build time. Preact mounts only in the sample desktop. The optional React 19 material renderer mounts in isolated `ds-glass` decorations and attaches a presentation-only canvas to each segmented control. The original generator still creates the static page, the localization payload, app navigation, download links, release history and both update APIs. The initial illustration remains visible when the enhancement is unavailable.
- The desktop accepts its three sample photographs by pointer, touch or keyboard. It never handles local file transfers or reads the system clipboard. The guide pauses out of view. Visitors can stop it, catch the moving photo, open the Island, inspect an image, switch images, remove a reference and reset. The photo viewer uses a native modal and restores focus to the triggering item.
- `src/stories.js` handles the illustrated Explorer selection, sample widget arrangement, clipboard pins and filters, and the changelog search. The 11-second illustrative walkthrough has a 1080p60 MP4, a compact 720p60 MP4 and a 900p60 WebM fallback with localized step labels. Its video source starts only on request.
- `src/script.js` preserves explicit Island selection through click, Arrow Left, Arrow Right, Home and End without wraparound or autoplay. Old `#widgets` and `#music` links open the matching panel. The four states share one surface. Motion never intercepts page scrolling.
- `src/lyrics-demo.js` keeps the original instrumental, lyric pair and logical 560 × 340 app surface. Both playback controls require a user gesture and are mutually exclusive. Hiding the active panel or tab stops playback. Reduced motion, high contrast and forced colors have static alternatives.
- The history filter covers Stable, Beta and historical Preview entries. The Beta selection includes prereleases. Filtering uses the displayed translation, version and date. The original complete history remains in the HTML.

### Component sources

| Library | Component used | Where it runs |
|---|---|---|
| [React Bits](https://reactbits.dev/animations/magnet) | Magnet, adapted for pointer capture | Photo strip |
| [Aceternity UI](https://ui.aceternity.com/components/3d-card-effect) | 3D Card Effect, adapted to the native page and photo controls | Explorer layers and photograph depth |
| [Motion Primitives](https://motion-primitives.com/docs/transition-panel) | TransitionPanel, adapted to live status text | Ready and resting Island states |
| [Cult UI](https://cult-ui.com/docs/components/dynamic-island) | Dynamic Island, adapted to three responsive sizes | Staging and expanding the shelf |
| [Animate UI](https://animate-ui.com/) | RippleButton and RippleButtonRipples | Island and playback controls in the hero |
| [Libraries.dev](https://libraries.dev/) | Border Beam and Distortion Waves | Build-time beam CSS and an optional, interaction-loaded wallpaper wave |
| [Liquid Glass UI](https://github.com/bilalgursen/liquid-glass/tree/eb79ea775ff7f099145a2731c4468dc756337fbf/src/components/liquid-glass) | GlassLayer, GlassLens, engine and DOM snapshot | Navigation groups, buttons, photo tray, tab selection, media controls, filters, search and menus |

The build extracts Border Beam styles into the external stylesheet to keep the CSP intact. The optional wave processes a local wallpaper only. It does not capture the page. Low-power and software-rendered browsers can use a short highlight instead. All assets, components and fonts are served locally. See [credits.txt](src/assets/credits.txt) for licenses and upstream revisions. The thumbnail artwork comes from the site's own demonstrations. The Mac page uses a WebP export of its native window in addition to the original Island image.

### Reviewing the full site independently

Use the normal build with the preview origin for a complete, isolated copy. From `website/_source`, run `SITE_PREVIEW=1 SITE_ORIGIN=http://localhost:4302 npm run build` and serve `dist/` at the root. `SITE_PREVIEW=1` adds a noindex directive to the review build. The host controls who can open the link. The preview includes Windows and Mac feeds and the complete changelog. A desktop session on ChatGPT Sites reads only the bundled release endpoints. Production Pages publication still requires a successful GitHub release sync and uses its original deployment path.

## Appearance and accessibility

The site follows the system appearance as described in [Apple’s Dark Mode guidance](https://developer.apple.com/design/human-interface-guidelines/dark-mode). The shared palette in `src/styles.css` separates page, group, elevated window, control, label and accent colors. The product covers keep their dark presentation. Menu thumbnails, Explorer, the clipboard, release history, downloads and secondary pages adapt to the active appearance. `src/accessibility.css` also handles increased contrast, reduced transparency and forced colors.

The sample desktop uses separate Big Sur day and night sources. The same media query selects the preloaded image and the responsive source so an initial visit needs only one wallpaper. `src/showcase/refraction.js` uses the actual image crop and discards the cached effect when the selected asset changes. Check both system modes, switch them while the page is open, and verify a direct link below the cover. The compact and full-resolution images and their source credits are in `src/assets/`.

### Optional glass controls

The [upstream installation notes](https://liquidglass.onemorethink.dev/llms.txt) describe copying component sources. The four files in `src/vendor/liquid-glass/` are based on [bilalgursen/liquid-glass at eb79ea7](https://github.com/bilalgursen/liquid-glass/tree/eb79ea775ff7f099145a2731c4468dc756337fbf/src/components/liquid-glass). Keep the MIT license there and in the published `assets/credits.txt`. The build computes the CSP hash from the actual embedded stylesheet. The renderer uses the existing React 19 integration.

The local changes share one WebGL2 context with the upstream lighting, springs and texture sampling.

- `engine.ts` exposes optional transmission at the curved bezel. The same surface normal shapes both the bend and the highlight. A signed luminance limit protects the label on the face while letting the thin rim pick up light. Both options default to off.
- `dom-snapshot.ts` reads the content behind a lens, including gradient lettering. Ink contrast is adjusted only inside that texture. The three decorative scene gradients are visible to both the browser and the sampling code. Keep these as noninteractive DOM layers because the sampler does not draw pseudo-elements.
- `GlassLayer` passes the optical options through and skips redundant page-scroll redraws on controls anchored to their own static background. Floating controls reuse a strip of local page content by shifting the texture coordinates while the scene is static. The tray updates to its measured size before paint, keeps a consistent bezel depth and uses the CSS material if its old texture no longer fits. Both material components check the active wallpaper again at capture time.
- `GlassLens` uses one canvas per track. It shares the HTML gesture controller, follows both pointer coordinates on a wrapped track and samples the track behind the HTML label at rest. Size, pressure and release use the upstream springs.

[Apple’s material guidance](https://developer.apple.com/design/human-interface-guidelines/materials) informs placement. The implementation is a third-party web effect. The optical values in `src/liquid-glass.jsx` are specific to this site. Only the action layer uses glass.

- A shared navigation group, independent actions and an anchored desktop flyout follow the grouping visible in [Safari, Files and Music](https://www.macstories.net/stories/ios-and-ipados-27-review/2/). The controls start without a frame, float on shadow-free glass during scrolling and return to plain labels at the end. A label can protect its own contrast where text crosses it. The page keeps its natural opacity, layout and hit targets. The gaps between controls remain visible and clickable. Keyboard focus brings a partially covered launch control back into view. The mobile full-height menu keeps a solid reading surface.
- The primary and secondary launch actions share a tiny, locally sampled image of the displayed desktop. Only the primary hero download has the blue tint. Day and night reflections are cached separately and selected by the wallpaper media query. A pointer shifts the rim light without moving the click target. The separate floating photo tray reads the wallpaper directly.
- Playback, close, reset and media toolbars have context-specific material. Grouped actions use one surface. File contents, body text, download rows and individual widgets remain ordinary content. Only the trailing download action in each row has glass.
- The search field and version filters use separate surfaces and exclude input text from sampling. The select, search input, focus and link destinations stay native. Use the Island tabs for panel navigation and the three radio groups for the lyrics glow, clipboard and release channel. The same GlassLens follows all four sets of buttons.
- `src/segments.js` shares a single interaction model across the optical and fallback paths. The current selection is the only tab stop in each group. Arrow keys, Home and End select directly. Dragging previews the destination. Releasing over the group commits once through its existing click handler. Escape, pointer cancellation and an outside release leave the previous choice in place.
- On a wrapped track, dragging the current lens can take it directly to a different row. Starting a horizontal scrub on any other cell also allows changing rows. A vertical swipe on an unselected cell scrolls the page. The moving lens has no hit target of its own.

`src/material-controls.js` defers the renderer until after load. The shared graphics check avoids identified software drivers and data-saving sessions. Contrast, transparency and motion preferences disable the effect when the browser exposes them. Support for the transparency preference varies, so an unsupported query supplies no information about the system setting. A fallback marker remains draggable if the GPU is unavailable or lost. Scroll position sets the optical target at both ends of the page. A slow drag follows the distance curve directly. The renderer fills in missing distances on a discrete wheel tick, including the return trip, and can reverse on the next frame. Reduced motion skips interpolation. The glass remains mounted at zero opacity. The foreground, pointer targets and content below the navigation remain in place. On a cover crossing the header updates its ink before the next draw. The engine receives its existing `glass-measure` event. Until that view is redrawn, its fitted HTML surface stays visible and only the old canvas is withheld. The label backing at the foot of a list is independent of the glass. Scrolling never changes the demo or pauses its beam. Sections use their intrinsic height so jumping straight to a control cannot replace a guessed height during a gesture. With scripting disabled the header scrolls with its cover and keeps its real links in a compact grid. The menu waits for its opening transition. The renderer excludes form values and video from background sampling. A local contrast check can retire an individual lens. No imagery is sent off the device.

For a regression check, toggle appearances with the tray open, drag across each group, exchange widgets with Space and Enter, then change channels with a search term in place. Check diagonal and vertical movement on a narrow two-row clipboard, cancellation, and the next tap after a canceled drag. Repeat with WebGL disabled and with a lost context. Check desktop menu close and reopen, the Mac feature previews, keyboard focus after closing a photo, and larger text sizes.

## Static showcase

`npm run build:static` creates `dist-static/` using the same template, complete ten-language resources and a unified `/index.html` homepage. It excludes live release polling, version stamps, latest-change content, changelog snapshots and release JSON endpoints. Its navigation uses explicit files, so hosts need no directory-index rewrite. Legacy `/en/index.html` and `/zh-cn/index.html` redirect to the unified file; release-history links lead to GitHub. The default origin remains `https://dropspace-static.arenvox.chatgpt.site`; `SITE_ORIGIN` can override it. Generating this artifact does not publish a Site or change sharing. The public Sites project uses its own evergreen build. It reads the official Windows and Mac feeds in the browser and falls back to the official download pages on failure. Keep that deployment separate from this generic export.
