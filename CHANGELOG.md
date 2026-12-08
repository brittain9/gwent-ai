# Changelog

Notable changes to the project. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/).

## [1.0.2] - 2026-12-07

### Fixed

- Replaced macOS CoreML static-shape compilation with ONNX Runtime's native
  WebGPU (Apple Metal) execution provider, eliminating slow first-run
  compilation, large on-disk model caches, and CoreML runtime errors (`-9`).
- Removed `os.nice(10)` throttling on the macOS search worker so Apple silicon
  keeps inference off efficiency cores.

## [1.0.1] - 2026-12-07

### Changed

- Local Casual AI matchmaking (`GWENT_AI_CASUAL=1`) is now enabled by default
  across macOS, Linux, and Windows launchers (set `GWENT_AI_CASUAL=0` to disable).

### Fixed

- macOS neural search worker now runs CoreML `MLProgram` static-shape buckets
  with persistent on-disk caching (offloading ~99% of transformer nodes to the
  Apple Neural Engine / GPU instead of falling back to CPU) and sizes CPU
  fallback threads to Apple Silicon performance cores.
- macOS setup downloads the pinned Wine build from its current asset URL.
- Setup reads the card tiers and factions from the supported client's XML and
  preserves legal bronze copies when importing decks.

## [1.0.0] - 2026-12-06

Complete replacement of the previous AI with a neural opponent running on a
single `.NET 10` ONNX search worker across Windows, Linux, and macOS.

### Added

- Neural move selection, position evaluation, and hidden-card belief networks
  (`data/model/v2-onnx/`), with card metadata computed locally from your own
  client at startup.
- Six neural search budgets in **Settings → Mod**, from **Fast** (512
  simulations, default in the download) up to **Max** (6,144 simulations),
  changeable between games without restarting.
- Six opponent deck filters (**Ultra Meta**, **Meta**, **Meta + Variants**,
  **Off-meta**, **All decks**, and **Copy my deck** for mirror matches) with
  even faction selection.
- Optional corner diagnostics overlay (`Dev overlay` in **Settings → Mod**,
  off by default) showing search timing and top candidate evaluations.

### Changed

- Replaced the previous AI and its embedded models completely; every platform
  now runs the single `.NET 10` search host (`GwentHost.Core.dll`) instead of
  multi-process Mono/CoreCLR worker pools.
- Removed the Mono runtime requirement across Linux and macOS (including the
  67 MB macOS Mono download).
- Streamlined setup, launch scripts, and all platform guides around `.NET 10`
  and the neural opponent.

### Fixed

- The search worker reuses verified match history across turns instead of
  replaying from turn 0 on every decision.
- In-game mod settings remain available between games.
- Linux sandbox now overrides `/etc/nsswitch.conf` inside the private namespace
  so `systemd-resolved` systems resolve local GOG hostnames cleanly.

### Removed

- The previous AI search engine, its `.pnet`/`.vnet`/round-evaluator models,
  the Mono headless host (`GwentHost.exe`), and time-based/worker-count
  options.
- The custom Rivals ladder (Practice, Casual, Ranked progression, opponent
  profiles, personalities, Coach, and Arena remain).

### Known limits

- On 5 December 2026, the neural AI scored **71.9%** (69–0–27, 95% interval
  63.5–79.2%) over **96 paired games** against the standard previous AI
  benchmark on unfamiliar constructed decks at 2,048 simulations per decision,
  **54.2%** (48 games, inconclusive) against the larger-budget benchmark, and
  **60.4%** (48 games, inconclusive) in Arena. Those benchmarks ran on the
  fixed-work benchmark runtime; the downloadable ONNX worker has been checked
  against it on recorded positions, and a full head-to-head match comparison
  of the downloadable worker is pending. [Full results](results/v1.0.0.md).
- Higher neural search budgets take longer on CPU; the download starts on
  **Fast** (512 simulations).
- `1.0.0` has been exercised on Linux (x86-64); native Windows and macOS play
  await end-to-end verification.
- Arena still defaults to random drafting and has no complete end-of-run
  rewards screen; restart the client for the next ticket.

## [0.5.0] - 2026-11-04

An updated opponent, new ways to practise, and more character in local games.

### Added

- An in-game settings page (**F9** between games).
- Four difficulty levels (Easy, Normal, Hard, Impossible), Mirror decks, and
  Surprise deck mode.
- A fair-view coach for Practice and local Casual (`H` for hints, optional
  timed hints, end-of-game review).
- Optional opponent profiles, personalities, local Casual games, good-game
  exchanges, named recurring rivals, and optional Scored/Learned Arena
  drafters.

### Changed

- Updated policy and value networks and neighbour-slot search (+24 Elo, 95%
  range +7 to +41, 1,160 games / 580 pairs at 6,000 simulations vs its
  immediately preceding build, 4 November 2026). [Results](results/v0.5.0.md).

### Fixed

- Retained partial records for interrupted games; snapshotted decisions before
  saving; improved worker reply handling, Practice setup, and Arena result
  submission.

## [0.4.0] - 2026-10-18

Same AI as 0.3.0, with emotes, early Arena mode, and a Windows `lz4` wheel
setup check.

## [0.3.0] - 2026-10-13

Trained value network from round 2 onward (56% of points, +40 Elo vs 0.2.0
over 490 games / 245 pairs at 6,000 simulations, 13 October 2026;
[results/v0.3.0.md](results/v0.3.0.md)). Fixed pending-action settlement and
Windows line endings in card tables.

## [0.2.0] - 2026-10-12

Native Windows 11 support (`scripts\setup.cmd`, `scripts\run-local.cmd`) with
in-process routing, per-install certificates, and vendored local server. Fixed
Windows card-data loading ([#5](https://github.com/brittain9/gwent-ai/issues/5)).

## [0.1.0] - 2026-10-11

First release: downloadable mod, matching search workers, deck roster and
source. Tested on macOS (Apple silicon).
