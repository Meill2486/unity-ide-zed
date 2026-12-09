# Changelog

All notable changes to this package are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [0.2.0] - 2026-12-09

### Added

- Unity-generated `.meta` files for the UPM package.
- EditMode tests for settings sync, CLI discovery, process handling, and project file postprocessing.
- MIT license and third-party notices.

### Changed

- Updated External Tools preferences and the README to document installation, window behavior, and project generation options.
- Expanded cross-platform CLI and release channel discovery, with checks for unsupported paths and malformed macOS bundle metadata.

### Fixed

- Restored Unity 2019.4 compatibility with C# 7.3.
- Limited `.zed/settings.json` sync to Zed projects and preserved JSONC comments, existing exclusions, and user settings.
- Corrected window policy handling, coalesced pending script jumps, and bounded CLI waits in `ZedProcess`.

## [0.1.8]

Baseline release before open-source preparation.
