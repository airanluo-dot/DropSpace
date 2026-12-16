# DropSpace Agent Guide

Use the [maintenance skill](.agents/skills/dropspace-maintainer/SKILL.md) to find project
entry points. Keep that map current when the project changes.

## Working in the repository

- Start a branch in a separate Git worktree from the requested baseline. Preserve local
  edits and keep the daily app running.
- Before building an interactive preview, save a new GUID (32 hex digits) in
  `.local/preview-id`. Reuse it in that worktree to isolate data and processes.
  Build public releases from a clean checkout without a preview ID.
- Use the request and current code to make routine decisions. Reconsider assumptions
  when evidence changes. If blocked, try another approach and finish independent work.
  Confirm any change to the requested outcome.
- Verify the affected behavior using the [testing rules](docs/dev/passive-test-budget.md)
  and [core cases](TEST_PLAN.md).

## Project sources

- Product behavior and terminology — [Product](PRODUCT.md), [Features](FEATURES.md), [UX](UX.md).
- Windows UI and WinUI 3 boundaries — [Design system](DESIGN_SYSTEM.md), [Architecture](ARCHITECTURE.md).
- Windows icons use Framework7 Icons or documented adaptations. Keep native SF Symbols on
  macOS. See [DropSpace Symbols](docs/dev/windows-symbols.md).
- Website and release API — [Website guide](website/_source/README.md).
- Language resources and reviews — [Interface localization](docs/dev/interface-localization.md).

## Release comparison rule

Update the [shared history](docs/dev/interface-localization.md#release-history) for each
version. For the Island, website and GitHub, compare each Beta with the previous Beta on
that platform and each Stable with the previous Stable. Include changes from intervening
Betas that shipped in Stable. Group changes by visible result and announce each feature
once across channels.

## Communication

During longer tasks, share meaningful progress about once a minute and flag changes in
direction early. Report the outcome, relevant checks and remaining gaps.
