# macOS

Earlier releases were tested on Apple silicon (macOS 26). The complete
0.5.0 release has not been checked on macOS. Intel Macs remain untested. [Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest)
and extract it beside your [client](client.md), as `gwent-ai/` and `client/`.

## Prerequisites

Only Rosetta 2, which runs Wine and the game:

```sh
softwareupdate --install-rosetta --agree-to-license
```

Setup downloads everything else into `.local/` and checks each file's
SHA-256. It installs no system packages and never asks for root:

- Mono 6.14.1 for the search workers, prebuilt as x86_64. The workers must
  do floating-point arithmetic exactly as the client does, and native arm64
  Mono cannot. Built by `platform/macos/build-mono.sh`.
- nginx 1.30.5 with OpenSSL and PCRE2 linked in. Built by
  `platform/macos/build-nginx.sh`.
- uv, and the Python 3.12 it installs.
- Wine 11.0 from [Gcenx's macOS builds](https://github.com/Gcenx/macOS_Wine_builds),
  with MoltenVK, and [DXVK for macOS](https://github.com/Gcenx/DXVK-macOS)
  for Direct3D 11.
- MelonLoader 0.5.7.

## Install and play

From the extracted `gwent-ai` folder:

```sh
scripts/setup.sh --play --prebuilt
scripts/run-local.sh
```

Setup takes about a minute plus the downloads (about 350 MB). It derives
the card data from your client and installs the AI, roster and card data
into it. Choose **Single-player, then Practice**. Close the game to stop
the session. Setup prints `card table: sha256 db0dbb0424c3e29b`; the same
value means your client matches the one the AI was measured with.

The game uses the display's full pixel size. Options such as `--windowed`,
`--stock-ai` and `--workers N` work as on [Linux](linux.md).
To update, keep the existing client and back up its saves. Extract the new
release into a separate folder, then run its setup. Keep the previous
folder until the update works; local progress and settings are not
automatically imported. See [updating safely](options.md#updating-safely).

## Turn premium cards off

On macOS, premium (animated) cards show their frame, numbers and effects,
but not their art. In the game, open **Settings** and turn premium cards
off: every card then shows its standard art. The cause is the Mac's
graphics: the game's Direct3D 11 runs on Metal through DXVK and MoltenVK,
and Metal has no transform feedback, which premium animations need. Cards
play correctly either way.

## Settings and new features

Emotes and Arena are on by default. Press **F9 between games** to change
available settings. New optional features include difficulty levels,
mirror decks, coach hints, opponent profiles, personalities, recurring
rivals, local Casual games and good-game exchanges.

Arena still drafts randomly by default. Select **Scored** or **Learned**
on the settings page for a rated drafter. The end-of-run rewards screen
remains incomplete; restart the client for the next ticket.

See [Playing and features](playing.md) for enable commands and limits,
and [Options](options.md) for defaults. The new features have not all been
checked on macOS or Windows.

## Build from source

Install the Xcode Command Line Tools (`xcode-select --install`), Python
3.10+ and uv, and `brew install --cask dotnet-sdk` and `brew install mingw-w64`.
Run `scripts/setup.sh --play` without `--prebuilt`, then `scripts/run-local.sh`. After changing source, run
`scripts/build-local.sh` and `scripts/prepare-local.py` again.

## Isolation

macOS has no unprivileged network namespaces, so `run-local.sh` uses the
system's kernel sandbox (`sandbox-exec`) on the server, nginx, Wine and
everything they start: loopback networking only, writes only to `.runtime`
and the client, no root and no system setting changes. A small library
loaded into every Wine process resolves the GOG service names to
127.0.0.1, where nginx listens on port 10443.

Differences from Linux: the session shares the Mac's loopback, so other
programs on the Mac can reach the server's ports, and the session refuses
to start if one of its ports (10443, 7777, 8443–8447, 9977) is already in
use. The sandbox limits writes, not reads: the client could read your
files. As on Linux, this is practical isolation, not a guarantee against a
malicious client, and the server must not be exposed to a network.

## Logs

As on Linux ([linux.md](linux.md#logs)). The Wine prefix's Unity log is
`.runtime/wine/drive_c/users/<you>/AppData/LocalLow/CDProjektRED/Gwent/output_log.txt`.
