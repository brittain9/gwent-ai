# Gwent AI

**A strong, fair neural opponent for the 2018 Gwent public beta
(client 0.9.24.3.432), for local Practice, Casual, Ranked and Arena.**

You play inside the real 2018 game client. Every simulated move runs through
the game's own rules engine, so every card works the way it did in 2018. The
AI plays strictly fair: it sees only what a human in its seat sees, estimates
your hidden hand and deck from public play, and plans ahead with neural tree
search.

This is a hobby project. It is not affiliated with CD PROJEKT RED. Gwent,
its client, cards and art belong to CD PROJEKT RED, and none of them is in
this project.

https://github.com/user-attachments/assets/1965eb60-be3c-4b64-966a-d2e328a0172e

## Support the project

If it gave you a good game, buy me a coffee. It helps make the next version
stronger.

<a href="https://buymeacoffee.com/alexbrittaq"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me a Coffee" width="217"></a>

## Why

The community has kept the 2018 public beta alive: players saved the client,
built a community server, and kept it running on modern systems. What was
missing was a real opponent. The built-in AI is weak, plays seven fixed decks,
and peeks at your hand. This project replaces it.

## How it plays

Before every move, a neural network evaluates the board, proposes candidate
plays, and estimates what cards you may be holding or have left in your deck.
A `.NET 10` search worker samples hidden hands consistent with public
information and explores lines through the game's own rules engine. Card
metadata is derived locally from your copy of the client at setup and startup.

- **Play right away:** Practice, local Casual, Ranked progression, and Arena
  work out of the box. Generated opponent profiles, personalities, emotes,
  good-game exchanges, and a fair-view Coach (`H` for hints) are built in.
- **Tune between games:** Open **Settings → Mod** (or press **F9** between
  games) to choose a search budget from **Fast (512 sims)** to **Max (6,144
  sims)**, filter opponent decks from **Ultra Meta** to **Copy my deck**
  (mirrors), or adjust Arena drafting and coaching.

## How strong

- An earlier version beat the game's built-in AI **30–0** on 7 October 2026.
- On **5 December 2026**, the `1.0.0` neural opponent scored **71.9% over 96
  paired games** (69–0–27, 95% interval 63.5–79.2%) against the standard
  previous AI benchmark on unfamiliar constructed decks at 2,048 simulations
  per decision. That benchmark ran on the fixed-work benchmark runtime; the
  downloadable ONNX worker has been checked against it on recorded positions,
  and a full head-to-head match comparison of the downloadable worker is
  pending. [Full results and test conditions](results/v1.0.0.md).

## Quick start

[Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest)
(`gwent-ai-v1.0.1.zip`). It includes the mod, the `.NET 10` neural search
host, the ONNX models, the 2018 deck roster, and the local server. See
[CHANGELOG.md](CHANGELOG.md) for release history.

1. Extract the ZIP beside your own [Gwent 0.9.24.3.432 client](docs/install/client.md)
   so the two folders sit next to each other as `gwent-ai/` and `client/`.
2. Install the **.NET 10 runtime** (all platforms) and follow your platform guide:
   [Windows](docs/install/windows.md) · [macOS](docs/install/macos.md) · [Linux](docs/install/linux.md).
3. Launch and choose **Single-player → Practice**, **Multiplayer → Casual**, or
   **Arena**. On macOS, turn premium cards off in the game's settings so card
   art renders properly.

**Windows** (64-bit Python 3.10–3.14 and .NET 10 runtime):

```powershell
scripts\setup.cmd       # once: downloads pinned deps and prepares your client
scripts\run-local.cmd   # starts the local server, neural worker and game
```

**Linux and macOS (Apple silicon)** (.NET 10 runtime; Linux also needs Python
3.10+, uv, Wine, nginx, OpenSSL, bubblewrap, user namespaces and Vulkan; macOS
needs Rosetta 2):

```sh
scripts/setup.sh --play --prebuilt
scripts/run-local.sh
```

Setup never needs administrator rights and changes nothing outside `gwent-ai/`
and `client/`. Prefer building from source? See the
[Linux](docs/install/linux.md#build-from-source) or
[macOS](docs/install/macos.md#build-from-source) build sections.

> **Platform status:** `1.0.0` has been exercised on Linux (x86-64), and
> `1.0.1` on macOS (Apple silicon). Native Windows play awaits end-to-end
> verification.

## Guides

- [Playing and features](docs/install/playing.md) — budgets, deck filters, Coach, Arena, Casual, opponent character
- [Options and updating](docs/install/options.md) — environment variables, CLI flags and safe updates
- [Architecture](docs/install/architecture.md) — how the mod, `.NET 10` ONNX host, local server and scripts fit together
- [Results](results/v1.0.0.md) · [Releases](RELEASES.md) · [Changelog](CHANGELOG.md)

## What is in the project

| Part | What it is |
|---|---|
| `GwentAI/` | The MelonLoader mod (`GwentAI.dll`) for Practice, Casual, Arena, Coach, and in-game settings |
| `GwentHost.Core/` | The `.NET 10` headless search host (`GwentHost.Core.dll`) running ONNX inference and tree search over the client's rules engine |
| `data/model/v2-onnx/` | Neural ensemble and mid-turn ONNX models plus search configuration (card metadata is computed locally from your client) |
| `data/decks/` | Credited 2018 ladder decks and pool layers |
| `server/` | Local stand-in server and restoration mod (originated from Somnia41205's community server, MIT) |
| `scripts/` & `docs/` | Setup, sandboxed launch, game-report packing and platform guides |

## Tell us how it played

Open an issue titled **"Game report"** with your deck, the opponent's deck,
the round and turn where something looked off, and what you would have played.
Run `scripts/game-report.py --pack` to zip your most recent Practice game: it
includes card IDs, moves, scores, deal seed, search settings, timings and UTC
start time—no deck name you typed, no account and no file paths. Do not attach
files from the game client.

Fixes to install steps and docs are welcome. Changes to how the AI plays are
made after head-to-head measurement, so we do not accept code PRs for them.

## Licence and credits

Code and models: **PolyForm Noncommercial 1.0.0** (run, study, modify and
share noncommercially with notice; no commercial use). Documents: **CC BY-NC-ND
4.0**. Share your games, screenshots and videos freely with a link. Full
details and third-party notices: [LICENSE](LICENSE), [NOTICE.md](NOTICE.md).

The local server began as Somnia41205's community server (MIT). Community deck
lists are credited to their authors. MelonLoader (Apache-2.0) and ONNX Runtime
(MIT) are downloaded by setup from their official sources.
