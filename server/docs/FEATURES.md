# Gwent Beta Restoration — Features

What this private server lets you do in the Gwent 0.9.24.3.432 open beta, and what
isn't built yet. This is a functional overview - for how any of it works, the
code is right here in the repo.

## The goal

Restore Gwent's open beta to a playable state — both offline and online —
now that the official GOG servers are gone. You run a private server that stands
in for the old backend, so the game works the way it did at the time, including
real matches against other people.

## What you can do

- **Make an account** and sign in.
- **Build decks** from your collection.
- **Practice and local Casual** award player XP for completed matches. Round
  crowns count toward the first six of the day, including crowns earned in a
  match you lose. Later matches can advance the next daily tier.
- **Multiplayer → Ranked** unlocks at player level 10 in a local play session.
  Your profile starts at rank 1. As you climb, the AI draws stronger decks and
  searches more deeply. [Local Ranked rules](../../docs/client/tiers.md#local-ranked)
- **Single-player → Challenges** uses each challenge’s original opponent and
  deck. A first challenge win earns profile progress even when the optional
  item reward catalog is empty.
- **Play online against other people** on the server through casual
  matchmaking — the main event.
- **Buy and open kegs** to expand your collection.
- **Craft cards** with scraps.
- **Transmute cards** (upgrade to premium/animated).
- **Mill cards** you don't want for scraps.
- **Level up** and collect your level-up rewards.
- **Friends**, friend requests and friend-match invites.
- **Arena draft**: a free ticket, a 26-card and leader draft, the encounter
  screen, and wins and losses recorded by the local AI mod
  ([arena.md](arena.md)).

## Not yet implemented

- **Online Ranked** against other people, global standings, and rotating seasons.
- **Arena rewards** and arena matchmaking against other people.
- **Buying meteorite powder.**
- **Trinket unlocking** — all trinkets are available from the start rather than
  being unlocked.
