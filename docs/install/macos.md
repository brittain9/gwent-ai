# macOS

Tested on Apple silicon (macOS 26). Intel Macs are untested.

[Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest)
(`gwent-ai-v1.0.2.zip`) and extract it beside your [client](client.md) as
`gwent-ai/` and `client/`.

## Prerequisites

Install two things once:

1. **Native arm64 `.NET 10` runtime** (for the neural search worker): download
   from [dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0)
   (or `brew install --cask dotnet-sdk` if you plan to build from source).
2. **Rosetta 2** (for Wine and the 64-bit Windows game client):

```sh
softwareupdate --install-rosetta --agree-to-license
```

Setup downloads everything else into `.local/` and verifies every SHA-256
digest—no Homebrew packages and no `sudo` required for the prebuilt download:

- `nginx` 1.30.5 (arm64, built by `platform/macos/build-nginx.sh` and attached
  to the release).
- `uv` and a managed Python 3.12 for the local server.
- Wine 11.0 ([Gcenx's macOS builds](https://github.com/Gcenx/macOS_Wine_builds))
  and [DXVK for macOS](https://github.com/Gcenx/DXVK-macOS) (Direct3D 11 over
  MoltenVK).
- MelonLoader 0.5.7 and the `.NET 10` worker's pinned NuGet packages (including
  ONNX Runtime).

## Install and play

From the extracted `gwent-ai` folder:

```sh
scripts/setup.sh --play --prebuilt
scripts/run-local.sh
```

Setup derives card data from your client and installs the mod, roster and card
data into it, printing `card table: sha256 db0dbb0424c3e29b`. Choose
**Single-player → Practice**, **Multiplayer → Casual**, or **Arena**, and close
the game to stop the session.

### Turn premium cards off

On macOS, animated premium cards show their frame, power and effects, but no
card art (Metal lacks transform feedback required by the client's premium
shader). Open the game's **Settings** and turn **Premium cards** off so every
card shows its standard art cleanly.

### Power, display and settings

- By default, macOS sessions cap foreground frame rate at 60 FPS (30 in menus,
  10 unfocused) and turn MSAA off on Retina. Pass `--eco` for quieter fans and
  longer battery life (40 FPS, 2:1 non-Retina scaling, low-power DXVK/Unity),
  or tune with `--fps N` and `--no-retina` / `--retina`.
- On Apple silicon, the neural search worker runs directly on the Apple Metal
  GPU via ONNX Runtime's WebGPU execution provider with full dynamic-shape
  support and no startup model compilation or disk cache.
- The download starts on the **Fast (512 simulations)** search budget. Press
  **F9 between games** (or open **Settings → Mod**) to adjust the search
  budget, opponent deck filters, emotes, opponent profiles, Coach, or Arena
  drafting. See [Playing and features](playing.md) and [Options](options.md).
- To update safely, extract the new release into a separate folder beside the
  same client and run setup; see [Updating safely](options.md#updating-safely).

## Build from source

Install Xcode Command Line Tools (`xcode-select --install`), Python 3.10+,
`uv`, `brew install --cask dotnet-sdk`, and `brew install mingw-w64`. Then run
`scripts/setup.sh --play` (without `--prebuilt`) and `scripts/run-local.sh`.
After code changes, run `scripts/build-local.sh` and
`scripts/prepare-local.py`.

## Isolation

`run-local.sh` confines the local server, nginx, Wine and helper processes with
macOS's kernel sandbox (`sandbox-exec`, `platform/macos/session.sb`): loopback
networking only, writes restricted to `.runtime`, `data/human-games` and
`client`, no root and no system configuration changes. `session_net.dylib`
routes GOG hostnames inside Wine to `127.0.0.1:10443`.

Unlike Linux's private network namespace, macOS shares loopback with the host,
so the session refuses to start if any required port (`10443`, `7777`,
`8443–8447`, `9977`) is in use. The sandbox limits writes rather than reads.

## Logs

Logs live in `.runtime/logs/` (including `search-worker.log`),
`../client/MelonLoader/Latest.log`, and Unity's log at
`.runtime/wine/drive_c/users/<you>/AppData/LocalLow/CDProjektRED/Gwent/output_log.txt`.
