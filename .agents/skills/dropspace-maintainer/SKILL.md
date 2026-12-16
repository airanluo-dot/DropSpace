---
name: dropspace-maintainer
description: Maintain DropSpace apps, modules, website, updater and releases.
---

# DropSpace maintenance

Follow [AGENTS.md](../../../AGENTS.md) for worktrees, previews and verification.
Use the relevant map for [Windows](references/app-ui.md), [macOS](../../../macos/README.md)
or the [website and release API](references/website-api.md).

## Feature placement

Core defines domain behavior and contracts. Infrastructure implements adapters. App owns
native UI and integration. Keep shared state, latency-sensitive behavior and built-in
features in the host. Preserve model, CUDA and NetEase behavior outside the requested change.

For independently installable features, follow the [module contract](../../../docs/dev/feature-modules.md)
and start from `modules/templates/worker` or `modules/sample`. Official v1 workers run with
the user's permissions in separate processes.

## Module owners

- `src/DropSpace.Core/Dlc/ModuleContracts.cs` defines manifests, capabilities and versioning.
- In `src/DropSpace.Infrastructure/Dlc`, `OfficialModuleCatalog.cs` reads the catalog,
  `ModulePackageStore.cs` verifies and switches packages, and `ModuleWorkerClient.cs`
  and `ModuleProcessJob.cs` manage worker communication and lifetime. Register the final
  ZIP with `scripts/register-official-module.mjs`.
- In `src/DropSpace.App`, `Services/Dlc/FeatureModuleRuntime.cs` manages activation, rollback,
  settings and contributions. Uninstall preserves user data unless separately removed.
  `Views/MainPage.Modules.cs` and `Views/Settings/FeatureModule*.cs` display module
  declarations. The host controls Island placement, focus, motion and content priority.

## Localization

Follow the [localization guide](../../../docs/dev/interface-localization.md) for the ten
offline UI languages. Review changed IDs with `scripts/check-localization.mjs`.
Use `AppUiMessage` keys and arguments for status that survives a language switch.
Keep filenames, external errors, lyrics and user content literal. Lyric translation
targets remain Simplified Chinese and English, independent of the interface language.

## Verification and delivery

For model prompt changes, compare representative inputs with the same model and settings
when available. Report output format and model quality separately.

Before publishing, reconcile `RELEASE_VERSION` with main, open PRs, tags and assets.
For Windows Betas, `scripts/Build-NextBetaCandidate.ps1` and
`scripts/next-beta-release-validation.mjs` cover PR compilation and final main packaging.
`scripts/ci-release-promotion.mjs` binds publication to the verified bundle. Reuse unchanged
model and CUDA assets. Check the affected packages, signatures
and hashes. Verify live downloads, feeds, website and module catalog after publication.

Write Island and website highlights in Simplified Chinese, Traditional Chinese and English.
Use English for GitHub release notes and updater summaries, and Chinese for maintainer
reports unless the user specifies another language.
