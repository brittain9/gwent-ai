# Gwent AI

**A strong, fair opponent for the 2018 Gwent public beta
(client 0.9.24.3.432), for the game's Practice mode.**

You play it in the real game client. It uses the game's own rules engine, so
every card works the way it did in 2018. It plays fair: it sees only what a
human in its seat would see, and it guesses your hand and deck from the
cards it has seen.

This is a hobby project. It is not affiliated with CD PROJEKT RED. Gwent,
its client, cards and art belong to CD PROJEKT RED, and none of them is in
this project.

https://github.com/user-attachments/assets/1965eb60-be3c-4b64-966a-d2e328a0172e

## Support the project

If it gave you a good game, buy me a coffee. It helps make the next version
stronger.

<a href="https://buymeacoffee.com/alexbrittaq"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me a Coffee" width="217"></a>

## Why

The community has kept the 2018 public beta alive: players saved the
client, built a community server, and made it run on modern systems. What was missing was a good
opponent. The built-in AI is easy, it knows seven decks, and it can see your
hand. This project replaces it.

## How it plays

- **Search.** Before each move it runs a Monte Carlo Tree Search: it
  imagines thousands of possible continuations of the game with the real
  rules, and picks the move that did best across them.
- **Hidden cards.** Your hand is hidden, so each imagined game first fills
  in a guess for it. The variant used is information-set MCTS: one search
  tree over what the AI actually knows, so it never plans with knowledge it
  does not have.
- **Belief.** The guesses come from a belief model. A deck posterior says
  which known 2018 deck you are most likely playing, given the cards seen so
  far. An opponent model, fitted on recorded games, makes the imagined
  opponent keep its gold cards and answer threats the way real players do.
- **Learned parts.** A policy network guides which moves the search tries
  first. A value network scores positions from round 2 onward; round 1 uses
  a simpler position scorer. This release updates both learned components
  compared with the previous release.
- **Fair play.** It sees its own hand and public events. Its guesses about
  your hidden cards come from known deck lists and the cards revealed so
  far. It does not know every card you put in a custom deck.
- **More ways to play.** Practice and Arena work out of the box. Optional
  difficulty levels, mirror decks, local Casual games and a coach let you
  change the challenge. Named rivals keep a local record of your matches.
- **More character.** Optional opponent profiles and personalities give
  the AI a name, look, replies to your emotes and reactions to the board.
  A good-game exchange is available at the end of local matches. These
  presentation features do not choose its cards.
- **Arena.** Draft through the game's own screens and play a local run.
  The default opponent still drafts randomly. Optional rated drafters weigh
  card value and synergy; they do not establish expert Arena play.
- **Decks and time.** It draws from the credited 2018 deck roster and
  searches with several helper processes. At the default think time, clear
  decisions can stop around 10 seconds and hard decisions can use up to
  30 seconds. Actual speed depends on your processor.

Press **F9 between games** to adjust the available settings. See
[Playing and features](docs/install/playing.md) for the new modes and
[settings](docs/install/options.md) for defaults and enable commands.

## How strong

This is still an early release. An earlier version won 30 of 30 games
(100%; 95% range 88.6% to 100%) against the built-in AI on 7 October 2026.
It can punish mistakes and experimental play, but a strong player with a
familiar deck can beat it.

The final policy update in this release scored **+24 Elo** (descriptive 95%
range +7 to +41) against the immediately preceding build over **1,160 games
in 580 seat-swapped pairs**, at 6,000 simulations per move on 4 November
2026. This compares that policy update, not the complete release against
the previous public release. It does not establish a gain at your machine's
think time or on unfamiliar decks. The test used the native engine; the
download uses managed client-engine workers and was not the player tested
in that comparison. [Measurement and limits](results/v0.5.0.md).

## Play against it

[Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest).
The ZIP includes the mod DLL, matching search workers, the deck roster and
the local server. What changed in each release: [CHANGELOG.md](CHANGELOG.md).

1. Extract the ZIP. Put your own client 0.9.24.3.432 in a folder named
   `client` beside the extracted `gwent-ai` folder.
2. Follow the guide for [Windows](docs/install/windows.md),
   [macOS](docs/install/macos.md) or [Linux](docs/install/linux.md).
3. Start the game and choose **Single-player, then Practice**. On macOS,
   turn premium cards off in the game's settings: their animations do not
   render on a Mac, and the cards show no art.

Quick start on Windows, from the extracted `gwent-ai` folder (needs 64-bit
Python 3.10 to 3.14 and the .NET 10 runtime):

```powershell
scripts\setup.cmd       # once: downloads what it needs and prepares your client
scripts\run-local.cmd   # starts the server, the game and the search workers
```

On Linux and macOS:

```sh
scripts/setup.sh --play --prebuilt  # downloads what it needs and prepares your client
scripts/run-local.sh                # starts the server, game, and search workers
```

You need your own client. On macOS (Apple silicon) you also need only
Rosetta 2; setup downloads the rest. Linux needs Mono 6, Python 3.10+ with
uv, Wine, nginx, OpenSSL, bubblewrap, unprivileged user namespaces, and a
Vulkan driver. The platform guides cover the details. Setup never needs
administrator rights and changes nothing outside the project and client
folders.

Prefer to build from source? Follow the [Linux build steps](docs/install/linux.md#build-from-source)
or [macOS build steps](docs/install/macos.md#build-from-source).

[Settings](docs/install/options.md) include the think time.
[Architecture](docs/install/architecture.md) explains how the code is organised.

The current build has been exercised on Linux (Fedora). Earlier releases
were tested on macOS (Apple silicon); Windows 11 was tested for 0.2.0.
The new features have not all been checked on macOS or Windows.

## What is in the project

| Part | What it is |
|---|---|
| Source code and model files | The AI: the search, the guesses about hidden cards, the learned move suggestions, the helper processes |
| Local server | The server that stands in for the game's online services on your PC, with its restoration mod, built from source; it began as Somnia41205's unofficial server for the beta (MIT) |
| Deck roster | The 2018 ladder decks the AI plays and guesses from, credited to their authors |
| Results | The measured numbers of each release, with sample sizes and dates |
| Install steps | How to run the AI against your own copy of the game |

## Tell us how it played

Open an issue titled "Game report": your deck, the opponent's deck, the
round and the turn where the AI did something odd, and what you would have
played. A pass at the wrong time, an overcommit, or a card used badly are
the most useful reports. To attach the game itself, run
`scripts/game-report.py --pack`: it packs your last Practice game into a
zip for the issue. The zip holds the decks as card ids, the moves, the
scores, the deal's seed, the AI's settings, search statistics and timings,
the start time in UTC and the number of search workers. It holds no deck
name you typed, no account and no path. Do not send anything from the
game's own files. We read every report. Fixes to the
install steps and the docs are welcome. Changes to how the AI plays are made
after head-to-head measurement, so we do not take code for them.

## Licence and credits

Code and models: PolyForm Noncommercial 1.0.0. In plain words: run it,
study it, change it and share it for noncommercial purposes, and keep the
notice; do not sell it or use it commercially. Documents: CC BY-NC-ND 4.0.
Share your games, screenshots and videos freely, with a link. Details and
third-party notices: [LICENSE](LICENSE), [NOTICE.md](NOTICE.md).

The local server began as Somnia41205's community server (MIT); thank
you for making the 2018 client playable again. Community deck lists are
credited to their authors where used. The mod loader is MelonLoader
(Apache-2.0), not included.
