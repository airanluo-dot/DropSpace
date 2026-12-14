# DropSpace Agent Guide

Use the repository [maintenance skill](.agents/skills/dropspace-maintainer/SKILL.md) directly.
Keep this single copy current when the project map changes or the user requests an update.

## Working in the repository

- Start from the requested baseline on a new branch in a separate Git worktree. Preserve user
  edits and keep the daily app running. Build and run previews in the new worktree.
- Before its first interactive preview build, save a fresh GUID in N format (32 hex digits)
  in `.local/preview-id`. Reuse it to isolate preview data and processes. Prepare public
  releases from a clean checkout free of preview IDs.
- Use the request, current source and relevant project documents to resolve routine choices.
  Check disputed assumptions against evidence and correct mistakes.
- Choose a method that achieves the requested outcome. If blocked, try another approach
  within scope and finish independent work. Confirm any change of deliverable with the user.
- Verify the affected behavior using the [testing rules](docs/dev/passive-test-budget.md)
  and [core cases](TEST_PLAN.md). Reuse existing boundary checks.

## Project sources

- Product behavior and terminology — `PRODUCT.md`, `FEATURES.md`, `UX.md`.
- Windows UI and C#/.NET/WinUI 3/MVVM boundaries — `DESIGN_SYSTEM.md`, `ARCHITECTURE.md`.
- New Windows icons must use Framework7 Icons or an adaptation of a documented Framework7 base.
  Follow [DropSpace Symbols](docs/dev/windows-symbols.md) and keep macOS on native SF Symbols.
- Website and public release API — `website/_source/README.md`.
- Language resources and incremental reviews — [interface localization](docs/dev/interface-localization.md).
- Historical behavior — the notes or audit for the relevant version.

## Releases

Update the [shared release history](docs/dev/interface-localization.md#release-history)
for the Island and website with each app version. Across the app, website and GitHub, compare
each Beta with the previous Beta on that platform and each Stable with the previous Stable.
Include intervening prerelease changes in the Stable comparison. Introduce shipped features
in the first release of a channel. Group public highlights by user-visible result and feature
each announcement once across channels.

## Communication

For longer tasks with progress updates, share meaningful changes about once a minute.
Flag findings that change the approach early. Match the requested format and report the
outcome, relevant verification and any remaining gaps.
