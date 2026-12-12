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

`npm test` builds the site offline and checks that the Windows download buttons on the homepage open the stable installer.

Production sync is fail-closed: `sync-releases` must fetch and validate authoritative GitHub Releases before deployment. Network, HTTP, JSON, contract, Stable-release or required-asset failures retain the previous successful Pages deployment. The committed `data/releases.json` is only a local/PR fixture and is never a production fallback. Asset names are content-hashed, Pages deployment is atomic, and the existing per-document CSP remains enforced.

## Shared controls and illustrations

The homepage and changelog use the same `src/header.html` and `src/footer.html` partials. The build resolves their links for each page and hosting target. Keep the two-line product headlines short and free of punctuation. The Simplified Chinese title uses two spaces in `拖进来  暂存好` and none in `需要时再取走`. Center each line independently. Use the demos to show how the app works and the disclosures for details such as privacy, system requirements and package verification.

Button sizing, icon alignment and interaction states draw on [Fluent UI Button](https://github.com/microsoft/fluentui/blob/master/packages/react-components/react-button/library/src/components/Button/useButtonStyles.styles.ts) and [Radix Themes BaseButton](https://github.com/radix-ui/themes/blob/main/packages/radix-ui-themes/src/components/_internal/base-button.css). The implementation is local HTML and CSS. Standard actions have a minimum height of 48 px, with 44 px for compact controls. Keep keyboard focus and forced-colors outlines visible. The [Octicons GitHub mark](https://github.com/primer/octicons/blob/main/icons/mark-github-24.svg) includes its MIT license in `src/assets/github-mark.svg`.

Motion is adapted from [HOYOPRO at 767f967](https://github.com/airanluo-dot/HOYOPRO/tree/767f9678efaf832f4301ce8ab9a7c56f331be05d/public). The local navigation module and stylesheet use its two-stroke icon, viewport timing, staggered links and forward and back transitions. The Features link leads to the first story. On mobile its arrow opens all four stories. On desktop, hover or press Arrow Down for those links. Escape closes the menu and restores focus.

The two-line introduction uses the chapter keyframes from `style.css`. Section headings use the entry observer from `app.js`. The Island and selection markers share the travel easing from `gallery.mjs`, and the controls use the entrance from `gallery.css`. Reduced motion keeps the same actions and presents their final states immediately. The build serves every animation locally.

The hero animation can be paused and stops outside the viewport. The Island combines widgets, music, files and clipboard in a single showcase. Select a page by pointer or with the arrow, Home and End keys. Selection never wraps or advances automatically. The old `#widgets` and `#music` links still open the matching panel. Clipboard filters use only the sample rows.

The lyric demo retains its logical 560 × 340 geometry, original sample audio and lyrics, opt-in playback, reduced motion and forced-colors behavior. It prepares the halo on first view and pauses playback when it leaves the viewport.

## Static showcase

`npm run build:static` creates `dist-static/` using the same template, complete ten-language resources and a unified `/index.html` homepage. It excludes live release polling, version stamps, latest-change content, changelog snapshots and release JSON endpoints. Its navigation uses explicit files, so hosts need no directory-index rewrite. Legacy `/en/index.html` and `/zh-cn/index.html` redirect to the unified file; release-history links lead to GitHub. The default origin remains `https://dropspace-static.arenvox.chatgpt.site`; `SITE_ORIGIN` can override it. Generating this artifact does not publish a Site or change sharing.
