# Interface localization and publication contract

`localization/languages.json` is the single offline definition of language codes, native names,
immutable App enum values, matching rules and product terms. Support exactly en-US, zh-CN,
zh-TW, ja-JP, ko-KR, de-DE, fr-FR, es-ES, pt-BR and ru-RU. Use native names, Taiwan terminology
and Brazilian Portuguese. Character conversion or copying English is not completed translation.

## Permanent lyrics boundary

Interface language and lyric target are independently saved. The lyric target is permanently
**Simplified Chinese or English**, forwarded in the existing Chinese/English target formats.
New and unset targets default to Simplified Chinese when the effective interface is zh-CN or
zh-TW, and English otherwise. Until explicitly selected, this default follows interface changes.
Existing saved targets migrate as explicit choices, and subsequent interface changes preserve
an explicit target. `LyricsTranslationTargetExplicit` persists this distinction independently
of lyric configuration. Changing the effective target reuses established
cancellation and stale-result isolation. Never pass new interface locales into lyric/AI paths.
The target selector belongs in general Lyrics settings because it governs both provider
translations and AI output; its label is “Lyrics target language” without explanatory copy.

Only settings labels/bindings and necessary target forwarding may change. Preserve sources,
queries, matching, sorting, fallback, timeout, language detection, provider translation priority,
AI admission/skipping, model, prompt bytes, protocol, segmentation, inference, scheduling,
cancellation, async/per-line results, cache keys/versions/data, acceleration, model downloads
and independent components. Do not add target extensibility, model capability lists, cache
cleanup, unrelated refactoring or model evaluations. Lyrics, AI output, prompts and protocols
are not UI resources. Report the exact conflict and wait for the owner if a change requires
crossing this boundary; do not publish a known broken lyric path.

## Resources and runtime

Keep existing `.resw` and static-template/JSON systems: App strings under
`src/DropSpace.App/Strings/<code>/Resources.resw`, installer UI under
`installer/localization/<code>.isl`, website stable semantic IDs under
`website/_source/src/locales/<code>.json`. Ship every language offline in Installer and Portable,
without language DLC. English runtime fallback avoids blank UI but is not a completed translation.
Keep System=0, English=1 and SimplifiedChinese=2 stable; unknown settings recover safely.
Match ordered system/browser preferences by exact code, explicit Chinese script/region rules,
language aliases, then English. Refresh windows, tray/menu, dynamic prompts and accessibility
together. Allow long text to grow/wrap and use system font fallback; do not shrink all type.
Locale-format dates/numbers/units without changing data. File/song names, brands, shortcuts,
protocols and diagnostics keep actual data with narrow exceptions in `localization/policy.json`.

## Website and release content

Each content page has one canonical URL for all languages. Home and changelog may differ.
Saved manual language wins, otherwise match browser preferences then English; never use IP.
Switch immediately and persist across pages/reloads while tolerating unavailable storage.
When storage rejects a manual choice, keep it in the current page's history state for refresh
and pass it through internal links for navigation. Preserve unrelated history state, query
parameters and fragments, and remove the temporary language hint on arrival.
Legacy `/en/`, `/zh-cn/` and their changelog entries select the link locale and redirect to the
corresponding unified page with query/fragment preserved. Preserve static-showcase navigation
and resource paths. Default HTML provides usable English body, navigation and downloads without
scripts. Initialize early; update UI, accessible attributes and document language together.
Keep canonical/sitemap entries unique, no nonexistent language alternates and no promise of ten
separately indexed languages at one URL.

## Release history

Before building each app version, add its tag at the top of `localization/release-history.json`.
Include every published app release, including Preview, Beta, Stable and platform-specific tags.
Follow Windows 1.1 Beta 4–6 for the length and tone of public highlights. Pick the two or three
changes people will notice most; one is enough for a single change. Lead with a new feature,
then improvements or fixes. Group related fixes by their visible result. Write one short sentence
per item, naming the feature and what changed (for example, “优化专辑封面清晰度。”).
Check the proposed highlights against every already published entry on that platform, including
intervening Stable releases when a new Beta series starts. Omit a feature that readers already
saw unless this release changes it again. Describe one visible outcome once. A compact taskbar
fit fix needs one line; anchor coordinates, animation origins and lists of similar states belong
in development notes. One highlight is enough even when several code changes produced it.
Aim for about 25 Chinese characters or fewer per item. Skip introductions, subheadings,
step-by-step instructions, edge cases, implementation and test details.

Use the [release comparison rule](../../AGENTS.md#release-comparison-rule) for the Island,
website and GitHub release notes. Compare the shipped result across the whole interval. Leave
out experimental features that were withdrawn before Stable. The previous installer used to
verify an upgrade is a separate technical detail.

Write the same highlights in the same order in `en`, `zh-CN` and `zh-TW`. Use natural, equally
brief wording in each language. Both Chinese interfaces use their respective
copy. All other interfaces use English summaries with localized controls, channel labels and dates.
Use `date: null` for an unpublished candidate. Set the UTC release date as `YYYY-MM-DD` when
preparing the release build. Publish the app before deploying its dated website entry.

Settings → About shows the version and a hint below the logo. The logo opens the archive in the
existing Island using its material, motion, monitor work area and dismissal behavior. The heading
reads “更新内容” in Simplified Chinese. List the current platform only. Beta shows its entire
history, including Stable and Preview. Stable shows only Stable. Opening the Island or changing
channel starts with at most five entries. A text button after the last visible entry loads the
next five on click and disappears at the end. Keep the scroll position when appending.
In the Island and website archives, number each version’s notes from 1. Use the shared static
gradient on the version number and across each entire note marker (`1:`, `2:`, …), including
the colon. The Island’s load-more label also uses the gradient. Use regular text colors for
the channel, date and note body.
Stack metadata above the notes on narrow screens, show each version once and keep the rows
free of buttons. The close control and Escape dismiss the archive.

The native app embeds the file and the website renders dated entries at build time. The recent
release feed still owns updater and download metadata. Full GitHub notes and updater summaries
continue to use English.

## Incremental review and integrity gate

1. Extract changed IDs: `node scripts/check-localization.mjs --extract --scope app|website
   --language <code>` reports pending IDs without changing records.
2. Update only affected translations; inspect meaning, terms and related layout.
3. Confirm read/revised IDs: `--review --scope app|website --language <code>
   --keys-file <explicit JSON ID array> --reviewer <identity and review scope>`.
4. Run `node scripts/check-localization.mjs` or `scripts/Test-Localization.ps1` before integration.
   App build uses `--scope app`; website build uses `--scope website`, avoiding duplicate scans.
5. Inspect actual Portable/MSIX PRI once with `scripts/Test-PackagedLocalization.ps1`.
   Reused bundles verify their hash-bound `localization-publication.json` using
   `node scripts/check-localization.mjs --artifacts <directory>`.

`localization/reviews/<scope>/<code>.json` records each English source/translation SHA-256 pair.
Source edits make translations pending; translation edits require confirmation too. Missing,
empty, unconfirmed, stale or malformed required translations block publication. Never bulk-copy
English, delete pending records or refresh hashes without reviewing affected translations.
Confirmation requires explicit IDs and rejects unapproved English copies. Initial records cover
only supplied/reviewed initial resources, not future blanket refreshes.

The existing XML/HTML parser and native JSON parser check duplicate/empty IDs, placeholders,
required markup, references, manifest/menu/resource consistency, script/CSS text bypasses, unified
URLs/old links and language markers. Exceptions specify exact IDs/values or file expressions
with reasons, not broad product-file exemptions. English release bodies and lyric/model internals
are separate domains. Failure identifies locale, ID, file and problem. A pass establishes
structure/completeness, **not automatic semantic correctness**.

The installer framework's standard wizard translations come from the existing SHA-256/signature-
pinned Inno Setup 7.0.2 package. Repository-owned ISL language names, CustomMessages and any
future Messages overrides belong to the App resource gate and reviewed fingerprints; an override
cannot silently fall back to English. Preserve Inno `%1`/`%2` variables and `%n` newline markers.
The main installer script's `[Messages]` and `[CustomMessages]` sections must remain empty;
put repository-owned entries in reviewed locale `.isl` files. The [installer gate](installer-localization-gate.md)
uses the pinned compiler's distinct section-specific percent/newline rules for both checking
and confirmation, including `%1` versus `%%1` and `%n` versus `%%n`.

## Focused verification and publication

Keep one truthful project-wide execution ledger including failures, retries, languages and
workflows, without a fixed ceiling. Select necessary checks and avoid unchanged reruns.
A development/release request or manual release
refresh does not authorize broad diagnostics. Do not resume full suites, ten-language browser
matrices, repeated screenshot sweeps or model tests. Resource entry counts are separate:
compilation, source/resource integrity, static package inspection, hashes and publication/API
readback are non-functional production checks under the existing policy. Verify focused
compatibility/matching, representative layouts/old links, English release exceptions and package
inclusion. Review the lyric-boundary diff without full lyric/model suites. Report blockers if
crossing that boundary or exceeding the budget would be necessary.

Read latest main, PRs, tags and actual release state before work and before choosing the next Beta.
Reuse completed work/exact-source bundles; preserve unrelated tasks/tags; increment the actual
latest version. Use existing signing, packages, updater manifest and independent components;
do not rebuild unrelated components. A commit or started workflow is not publication success.
Report permission/credential/external failures with completed work and concrete blockers.
