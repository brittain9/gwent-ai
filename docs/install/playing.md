# Playing and features

Practice and Arena are enabled when you start the downloaded release.
The additional features on this page are opt-in. They run locally against
the AI; they do not connect you to other players or award online rewards.

## Settings in the game

Press **F9 between games**. The page offers think time, emotes and their
frequency, opponent looks, Arena drafting, and coach options. It marks
settings that need a client restart; other changes apply to the next game
or draft. Difficulty is displayed on the page and selected before launch.

Saved settings take precedence over the same environment variables at
launch. If a shell setting appears to have no effect, check the saved
setting on the page. Keep AI and search workers from the same release.

## Difficulty and decks

Set `GWENT_AI_TIER` to `easy`, `normal`, `hard` or `impossible` before
launch. With no setting, the opponent uses its full default search budget,
which is the Hard configuration.

| Difficulty | What changes |
|---|---|
| Easy | A short search and a varied choice among promising moves. |
| Normal | More search than Easy, with a shorter clock than Hard. |
| Hard | The default search budget. |
| Impossible | A longer clock and higher simulation cap. |

These labels describe search settings, not measured human skill levels.
Impossible does not guarantee a particular win rate.

`GWENT_AI_DEAL` selects the Practice opponent's deck:

| Value | Deck |
|---|---|
| `roster` (default) | A draw from the normal roster population. |
| `mirror` | Your own deck, card for card. |
| `surprise` | A draw from the wider roster, with a faction chosen evenly. |

Mirror copies the deck list for the match, not your hand or draw order.
The AI still guesses your hidden cards through its normal belief model.
Surprise changes the roster draw; it is not an arbitrary-deck generator.

## Coach

Enable `GWENT_AI_COACH=1` before launch, or enable Coach on the settings
page and restart. It works in Practice and local Casual games with search
workers; Arena is not coached.

The coach searches from **your seat's view** while you think. Press **H**
for a move suggestion. By default a hint also appears after 25 seconds;
select a different delay or **Key only** on the settings page. A hint may
need a few seconds for its search to finish.

The coach compares your move with its own search result and shows a short
review at the end. Its win-chance estimates and mistake labels can be
wrong. It does not see the opponent's hidden hand, and the advice is not
a proof of the best move. Coached games are marked in game reports.

## Opponent character

`GWENT_AI_PROFILES=1` gives opponents generated handles, avatars, borders
and titles. These are local fictional profiles, not other players.

`GWENT_AI_PERSONALITY` can be `polite`, `quiet`, `cocky`, `friendly` or
`mixed`. Mixed selects a personality each game. Personalities shape
emotes, replies, visible-board reactions and pauses; they do not change
card choices. A selected difficulty supplies a personality when you have
not explicitly chosen one.

`GWENT_AI_EMOTE_RATE` can be `quiet`, `normal` or `chatty`.
`GWENT_AI_EMOTES=0` silences emotes, including personality replies.

`GWENT_AI_GG=1` adds the good-game exchange to a local game's end screen.
The AI may send or answer a GG according to its persona. It grants no
currency, reward or platform achievement.

## Rivals and local Casual

`GWENT_AI_RIVALS=1` enables named recurring opponents, each with a
personality and deck preferences. A local ledger keeps your results,
rating, streaks and achievements. The rating is a local score against
fixed rivals, not a calibrated human rating or an online ladder.
Rivals appear only with the roster deal at Hard or Impossible difficulty
(or without an explicit tier). Easy, Normal, Mirror and Surprise games do
not count toward this ladder.

`GWENT_AI_CASUAL=1` makes the multiplayer menu's Casual option start a
local game against the AI. The matching screen and opponent profile are
presentation; you are playing the local opponent.

## Arena

Use the game's Arena screens to draft your deck and leader. The AI drafts
its own deck and plays the resulting local match. Runs end at nine wins
or three losses, and progress is saved by the local server.

The default drafter is **Random**, as in the previous release. The settings
page's Arena draft option also offers:

- **Scored:** hand-rated card values plus synergy with cards already picked.
- **Learned:** learned card scores with the same synergy-aware selection.

You can also set `GWENT_AI_ARENA_DRAFT=scored` or `learned` before launch.
A better-looking draft is not proof of stronger match play; performance
across unfamiliar decks remains a limit. The player still drafts normally.

Arena has no complete rewards screen. At the end of a run it may wait or
time out; restart the client for the next ticket. `GWENT_AI_ARENA=0`
disables Arena on the next client start.

## Examples

On Linux or macOS, from the extracted folder:

```sh
GWENT_AI_TIER=normal scripts/run-local.sh
GWENT_AI_PROFILES=1 GWENT_AI_PERSONALITY=mixed GWENT_AI_GG=1 scripts/run-local.sh
GWENT_AI_RIVALS=1 GWENT_AI_CASUAL=1 scripts/run-local.sh
```

In PowerShell, set variables before starting the session:

```powershell
$env:GWENT_AI_PROFILES = "1"
$env:GWENT_AI_PERSONALITY = "mixed"
$env:GWENT_AI_GG = "1"
scripts\run-local.cmd
```

All optional features above are local. The new features have not all been
checked on macOS or Windows. For exact defaults and technical options,
see [options.md](options.md).
