# Website and release API

## Website layout

Edit `website/_source`. The [website guide](../../../../website/_source/README.md) covers the
homepage, changelog, Mac page, language selection and legacy redirects.

- `src/locales/*.json` holds interface text for the ten languages in `localization/languages.json`.
  `scripts/i18n.mjs` loads resources and `src/localization-runtime.js` binds them to the page.
- `src/header.html` and `src/footer.html` are shared across the three pages. `src/stories.js`
  handles the feature demos and release search. `src/showcase/` contains the interactive
  sample desktop, which `scripts/showcase.mjs` bundles separately.
- `scripts/build.mjs` generates the site and runs the website localization checks.
  For local layout and copy changes it reads the committed `data/releases.json` fixture.

```powershell
Set-Location website/_source
npm ci
npm run build
```

Run `npm run sync-releases` before building when you need current GitHub release metadata.

## Public JSON endpoints

`scripts/sync-releases.mjs` converts GitHub Releases into `data/releases.json`.
The Pages build writes the Windows feeds under `/DropSpace/api/v1/`.

- `releases.json` lists recent releases and assets for the updater.
- `latest-change.json` matches the latest release to its highlights in
  `localization/release-history.json`. The homepage, changelog and Island share this
  [release history](../../../../docs/dev/interface-localization.md#release-history).
  Describe what changes for users and any action they need to take.

`scripts/release-contract.mjs` defines the Windows schemas. The Mac feeds use
`scripts/macos-release-contract.mjs` and `/DropSpace/api/macos/v1/`.

## How the Windows app consumes the release API

The update contracts in `src/DropSpace.Core/Abstractions/IUpdateServices.cs` cover release
and manifest lookup, downloads, integrity and publisher checks, installer launch and status.

For feed changes, compare the Windows schema with `OfficialWebsiteReleaseUpdateSource.cs`
in `src/DropSpace.Infrastructure/Updates`. That directory also holds the GitHub fallback,
verifiers, downloader and update service. `src/DropSpace.App/App.xaml.cs` registers them.

## Other internal APIs

The [App and UI guide](app-ui.md) maps Core interfaces to their implementations.
