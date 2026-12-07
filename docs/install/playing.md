# Playing and features

Practice, Arena, and emotes are enabled out of the box. Everything else below
is opt-in and runs locally against the AI—nothing connects to online servers
or awards online rewards.

## Settings in the game

Open **Settings → Mod** (or press **F9 between games**). Most changes take
effect on the next game without restarting; items marked **(restart)** apply
next time you launch the client.

### AI search budget

Controls how many neural tree-search simulations the AI runs per main move.
The download starts on **Fast (512)** so CPU turns stay snappy; higher budgets
play stronger and take longer on CPU.

| Budget | Simulations per main move | Worlds × iterations |
|---|---:|---:|
| Fast *(download default)* | 512 | 16 × 32 |
| Strong | 1,024 | 16 × 64 |
| Master | 2,048 | 32 × 64 |
| Ultra | 3,072 | 48 × 64 |
| Grandmaster | 4,096 | 64 × 64 |
| Max | 6,144 | 64 × 96 |

### Difficulty

Sets an optional cap for lighter matches:

- **Hard** *(default)*: uses the full **AI search budget** selected above.
- **Medium**: caps search at 512 simulations.
- **Easy**: caps search at 128 simulations for faster, softer play.

Each difficulty also provides a default personality when none is explicitly
selected. Difficulty names are settings, not calibrated human skill ratings.

### AI deck filter

Controls which lists the AI draws from in Practice and local Casual (with
uniform faction selection across eligible lists):

| Filter | Pool |
|---|---|
| **Ultra Meta** | Top-tier competitive lists |
| **Meta** *(default)* | Standard competitive pool |
| **Meta + Variants** | Competitive lists plus ladder variants |
| **Off-meta** | Experimental and off-meta lists |
| **All decks** | Full roster |
| **Copy my deck** | Exact mirror of your deck (each side still gets its own draw) |

## Coach

Enable **Coach** in **Settings → Mod** and restart (or set
`GWENT_AI_COACH=1` before launch). Works in Practice and local Casual; Arena
is not coached.

While you think, the Coach searches from **your seat's fair view** using the
same neural worker. Press **H** for an immediate suggestion, or wait for an
automatic hint (default **25 s**; configurable to **Key only**, **10 s**,
**25 s**, or **45 s**). At the end of the match, Coach shows a short summary.
Its win-chance estimates and mistake labels are search estimates, not proof of
best play, and coached games are tagged in game records.

## Opponent character

- **Opponent looks** (`GWENT_AI_PROFILES=1`): gives the AI generated fictional
  handles, avatars, borders and titles.
- **Personalities** (`GWENT_AI_PERSONALITY=polite|quiet|cocky|friendly|mixed`):
  shapes emotes, taunt replies, visible-board reactions and move pacing
  without changing card choices.
- **Emotes** (`GWENT_AI_EMOTES=1`, `GWENT_AI_EMOTE_RATE=quiet|normal|chatty`):
  on by default; set `GWENT_AI_EMOTES=0` to silence all taunts and replies.
- **Good game** (`GWENT_AI_GG=1`): adds a local end-screen GG exchange
  (grants no currency or rewards).

## Local Casual and Ranked

Local AI matches from the game's multiplayer Casual and Ranked menus are on by
default (`GWENT_AI_CASUAL=1`; set `GWENT_AI_CASUAL=0` to disable local Casual).
Matchmaking and rank progression are stored only in your local server database.

## Arena

Use the game's normal **Arena** screens to draft a 26-card deck and leader
(runs end at 9 wins or 3 losses, saved locally). The AI drafts its own deck
and plays with the neural worker.

Choose the AI's drafter in **Settings → Mod** (or `GWENT_AI_ARENA_DRAFT`):

- **Random** *(default)*: random picks from the offers.
- **Scored**: hand-rated card values plus synergy with cards already picked.
- **Learned**: learned card scores with the same synergy-aware selection.

Arena has no complete end-of-run rewards screen; at the end of a run it may
wait or time out—restart the client to get a fresh ticket. Set
`GWENT_AI_ARENA=0` to disable Arena on next launch.

## Diagnostics overlay

Toggle **Dev overlay** in **Settings → Mod** (or `GWENT_DEV_OVERLAY=1`, off by
default) for a small non-interactive corner HUD showing the active search
budget, opponent deck name, search time, estimated win chance, and top two
candidate moves. It only reads the AI's own fair search output.

## Examples

Linux and macOS:

```sh
GWENT_V2_BUDGET=2048 scripts/run-local.sh
GWENT_AI_PROFILES=1 GWENT_AI_PERSONALITY=mixed GWENT_AI_GG=1 scripts/run-local.sh
GWENT_AI_COACH=1 scripts/run-local.sh
```

Windows PowerShell:

```powershell
$env:GWENT_V2_BUDGET = "2048"
$env:GWENT_AI_PROFILES = "1"
$env:GWENT_AI_PERSONALITY = "mixed"
scripts\run-local.cmd
```

See [Options](options.md) for every environment variable and CLI flag.
