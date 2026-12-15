# Repository instructions

## Required pre-commit privacy check

- Before every commit, review the exact staged changes and run
  `pwsh -NoProfile -File ./scripts/Test-StagedPrivacy.ps1`. Do not commit if
  the check fails or cannot run. Do not bypass the pre-commit hook.
- Never stage customer names or data, private tenant/application identifiers,
  internal endpoints, personal paths, credentials, reference documents,
  deployment settings, backups, or logs. Use synthetic examples and verified
  public constants instead.
- Review for customer-specific information even when the automated check
  passes. Keep any private search terms in an external denylist, not in this
  repository. Use public-safe Git author details and commit messages, and
  do not print sensitive matches in reports.
- For hook setup and the private denylist, see the
  [development guide](docs/development.md#before-committing).
