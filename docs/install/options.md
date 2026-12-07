# Options and updating

Set any environment variable below before running `scripts/run-local.sh` (or
in PowerShell before `scripts\run-local.cmd`). All are optional. Settings
saved through **Settings → Mod** (**F9 between games**) are stored in
`.runtime/playtest/env` and override launch defaults. See
[Playing and features](playing.md) for usage examples.

## Launch flags

| Flag | Platforms | What it does |
|---|---|---|
| `--windowed` | All | Starts the game in a 1280×720 window instead of borderless fullscreen |
| `--username NAME` | All | Plays as (or creates) the local profile `NAME` with the full card collection |
| `--stock-ai` | All | Plays against the client's original built-in AI (sets `GWENT_STOCK_AI=1`) |
| `--smoke` | All | Checks the local server, network isolation, Wine (Linux/macOS), and neural worker without starting the game |
| `--eco` | macOS | Battery/fan saver: 40 FPS (10 unfocused), 2:1 non-Retina scaling, low-power DXVK/Unity (`GWENT_MAC_ECO=1`) |
| `--fps N` | macOS | Caps foreground frame rate (`0` uncapped; default `60`, or `40` with `--eco`; `GWENT_FPS`) |
| `--retina` / `--no-retina` | macOS | Full Retina resolution or 2:1 scaling (`GWENT_RETINA=1` / `0`) |

## Gameplay variables

| Variable | Default | What it does |
|---|---|---|
| `GWENT_V2_BUDGET` | `512` *(download)* | Neural search budget per main move: `512` (Fast), `1024` (Strong), `2048` (Master), `3072` (Ultra), `4096` (Grandmaster), or `6144` (Max) |
| `GWENT_AI_TIER` | `hard` | Difficulty cap: `easy` (128 sims), `medium` (up to 512 sims), or `hard` (full budget) |
| `GWENT_AI_DEAL` | `meta` | Opponent deck filter: `ultra-meta`, `meta`, `meta-variants`, `off-meta`, `all`, or `mirror` |
| `GWENT_AI_EMOTES` | `1` | `1` enables opponent taunts; `0` silences emotes and replies |
| `GWENT_AI_EMOTE_RATE` | `normal` | `quiet`, `normal`, or `chatty` (when emotes are on) |
| `GWENT_AI_PROFILES` | `0` | `1` enables generated opponent handles, avatars, borders and titles |
| `GWENT_AI_PERSONALITY` | *(tier default)* | `polite`, `quiet`, `cocky`, `friendly`, or `mixed` |
| `GWENT_AI_ARENA` | `1` | `1` enables local Arena against the AI; `0` disables it (requires restart) |
| `GWENT_AI_ARENA_DRAFT` | `random` | AI Arena drafter: `random`, `scored`, or `learned` (applies next draft) |
| `GWENT_AI_CASUAL` | `1` | `1` routes Casual/Ranked buttons to local AI matches; `0` disables local Casual (requires restart) |
| `GWENT_AI_GG` | `0` | `1` enables local end-screen good-game exchange (requires restart) |
| `GWENT_AI_COACH` | `0` | `1` enables fair-view Coach hints and post-game review (requires restart) |
| `GWENT_AI_COACH_HINT_S` | `25` | Seconds before an automatic Coach hint (`0` = hint key only) |
| `GWENT_AI_COACH_KEY` | `H` | Key that requests an immediate Coach hint |
| `GWENT_AI_SETTINGS_KEY` | `F9` | Key that opens the Mod settings tab (`off` disables the Mod tab) |
| `GWENT_DEV_OVERLAY` | `0` | `1` shows the top-right search diagnostics HUD during matches |
| `GWENT_PRACTICE_DECKS` | *(unset)* | Set to `practice` to face the client's seven original Practice decks instead of the roster |
| `GWENT_WORKER_MEMORY_MB` | `4096` | Restart the neural worker if its RSS exceeds this limit (MB) |

## Paths, builds and diagnostics

| Variable | What it does |
|---|---|
| `GWENT_CLIENT` | Overrides the client directory (default `../client`) |
| `GWENT_WINE_ROOT` | Overrides the Wine installation on Linux/macOS |
| `GWENT_HOST_CORE` | Path to an alternate `GwentHost.Core.dll` |
| `GWENT_MODEL_DIR` | Path to an alternate ONNX model folder containing `v2_ensemble.onnx` and `v2_midturn.onnx` |
| `GWENT_ORT_PROVIDER` | Source builds only: ONNX Runtime provider (`cpu` default, `cuda`, or `directml`) |
| `GWENT_BUILD_JOBS` | Parallel jobs when building nginx from source (default `8`) |
| `GWENT_WINE_DEBUG` | Wine `WINEDEBUG` channels (default `-all`) |
| `GWENT_HOST_DEBUG_LOG` | `1` enables verbose engine debug logging in the host |
| `GWENT_ENGINE_PATCHES` | Engine speed-ups in the host: `2` (default), `1`, or `0` (off; changes no move) |
| `GWENT_ENGINE_PACK` | Comma-separated subset of host engine speed-ups (default all) |
| `GWENT_USHORT_SAFE_INDEXOF` | `0` disables the 16-bit lookup safety patch |
| `GWENT_EPHEMERAL` | `1` (Linux): copy-on-write sandbox overlay discarded on exit (for parallel sessions; games not recorded) |
| `GWENT_EPHEMERAL_KEEP` | Colon-separated directories still written through when `GWENT_EPHEMERAL=1` |
| `GWENT_SESSION_PROGRAM` | Alternate Python session script run inside `run-local.sh` (default `scripts/local_session.py`) |

The session manages `GWENT_PLAYER`, `GWENT_GAMES_DIR`, `GWENT_PROJECT_ROOT`,
`GWENT_SEARCH_WORKERS`, and `GWENT_SANDBOX` itself; do not set them manually.

## Updating safely

Close the game before updating. Keep your existing `client/` folder and a
backup of its saves. Extract the new release into a **separate** folder beside
`client/` and run its setup script (`scripts\setup.cmd` or
`scripts/setup.sh --play --prebuilt`)—never mix mod and worker files from
different releases. Keep the old folder until the update runs cleanly; local
server progress, settings and game reports stay inside each release folder and
are not automatically migrated.
