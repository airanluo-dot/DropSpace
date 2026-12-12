---
name: dropspace-maintainer
description: Maintain DropSpace app features, optional modules, native UI, website, updater, packaging and releases.
---

# DropSpace maintenance

Use the [repository guide](../../../AGENTS.md) for worktrees, verification and releases.
Follow the current implementation of the affected feature. The [Windows app map](references/app-ui.md),
[macOS app map](../../../macos/README.md) and [website and release API map](references/website-api.md)
identify entry points.

## Feature placement

Core owns domain contracts, Infrastructure implements adapters and App owns native behavior.
Keep shared state, low-latency integration and default features in the host, including music,
lyrics, AI, files, clipboard, settings, animation, displays, hotkeys, downloads and updates.
Preserve existing model, CUDA and NetEase behavior outside the requested change.

Use an official optional module for independently useful functionality that fits the
[feature-module contract](../../../docs/dev/feature-modules.md). Start with
`modules/templates/worker` or `modules/sample`. v1 runs trusted official code with the
user's permissions. Separate processes isolate worker faults and lifetime.

## Module owners

- `src/DropSpace.Core/Dlc/ModuleContracts.cs` defines manifests, capabilities, versions,
  dependencies and module translations. Keep lowercase IDs stable. Version contracts
  independently of app tags and use explicit `omit` behavior for optional capabilities.
- `src/DropSpace.Infrastructure/Dlc/OfficialModuleCatalog.cs` and `official-modules.json`
  describe official packages. Generate entries from release ZIPs with
  `scripts/register-official-module.mjs`. Publish immutable bytes at the declared URL.
- `ModulePackageStore.cs` stages downloads with shared transfer budgets. Verify source,
  inventory, size, hash, OS, x64, dependencies and protocol compatibility before switching.
  v1 uses matching data formats. Retain the previous version through handshake and durable
  commit, then register UI. Record outstanding cleanup as `PendingCleanup` for recovery.
- `ModuleWorkerClient.cs` and `ModuleProcessJob.cs` own each worker session. Use bounded IPC,
  request and session IDs, deadlines, cancellation, error codes and confirmed exit.
- `src/DropSpace.App/Services/Dlc/FeatureModuleRuntime.cs` owns generations, rollback,
  settings and expiring contributions. Keep an empty installation idle. On disable, withdraw
  UI, retire requests, stop the worker and confirm exit. On uninstall, remove only that
  package's owned files. Retain data until the user separately confirms removal.
- `Views/MainPage.Modules.cs` and `Views/Settings/FeatureModule*.cs` render validated data
  declarations for active modules. Restore a built-in page when withdrawing a selected page.
  `WidgetsExpandedView.xaml.cs` and `OverlayWindow.xaml.cs` keep Island geometry, motion,
  focus, drag, Music/Space priority and manual choices in the host. Limit v1 contributions
  to idle compact text and bounded Widgets chips or flyouts.

## Localization

Follow [interface localization](../../../docs/dev/interface-localization.md) and
`localization/languages.json` for all ten offline UI languages. Use host `.resw` resources
and review changed IDs with `scripts/check-localization.mjs`. Keep module catalogs separate
with English fallback. Use owned installer ISL resources and pinned Inno checks.

Render long-lived status from `AppUiMessage` keys, copied arguments and nested reasons in the
current language. Keep filenames, external errors, lyrics and user text literal. Lyric targets
remain Simplified Chinese and English independently of the UI language.

## Verification and delivery

Identify the observable result and check the affected behavior, stored data or upgrade path.
For prompt changes, compare representative inputs with the same model and settings when
available. Report format checks separately from measured model quality.

For publication, check live branches, PRs, tags and assets for existing work and collisions.
Preserve signing, installer, portable, MSIX, updater and component contracts. Reuse unchanged
model and CUDA assets. `Build-NextBetaCandidate.ps1` and `next-beta-release-validation.mjs`
cover PR App/XAML compilation and merged-main packaging. `ci-release-promotion.mjs` binds
the reusable bundle. Resolve known regressions and compatibility failures before publication.
Verify affected downloads, update feeds, Pages and module catalog against the live release.

Write Island and website highlights in Simplified Chinese, Traditional Chinese and English.
Use English for GitHub release notes and updater summaries, and Chinese for maintainer
reports unless the user specifies another language.
