# Lazuli repository layout

## Maintained source

- `src/` — desktop application, shared contracts, diagnostics and MCP diagnostics service.
- `backends/` — backend plugins, shared build targets and the development fixture.
- `tests/` — regression harness.
- `vendor/` — vendored AvaloniaEdit sources.
- `scripts/` — user notes and UI quality checks.
- `docs/` — architecture and maintenance notes.

## Local build and release data

- `dist/` — current update channel manifests and package chunks.
- `release/` — local release executable and versioned snapshots (current: 1.2.8).
- `artifacts/` — generated QA evidence, candidate builds and archived publications.
- `artifacts/publish-archives/` — prior `publish-main` outputs, grouped by version.

Generated output, signing keys and release-publishing tools are kept out of the public Git history. Keep source changes in the maintained folders above; place new screenshots and QA reports under `artifacts/qa/`.
