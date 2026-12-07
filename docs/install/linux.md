# Linux

`1.0.0` has been built and exercised on Linux (x86-64, Arch Linux; earlier
releases on Fedora 44). Debian and Ubuntu package names are listed below for
convenience but remain untested.

[Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest)
(`gwent-ai-v1.0.1.zip`) and extract it beside your [client](client.md) as
`gwent-ai/` and `client/`.

## Prerequisites

Install the **.NET 10 runtime** (for the neural search worker) and the standard
Play tools below. Setup checks everything automatically and prints an install
command for anything missing—it never installs system packages or asks for
`sudo`.

| Needs | Arch Linux | Fedora | Debian / Ubuntu |
| --- | --- | --- | --- |
| .NET 10 runtime | `dotnet-runtime` | `dotnet-runtime-10.0` | `dotnet-runtime-10.0` |
| Python 3.10+ | `python` | `python3` | `python3` |
| uv | `uv` | `uv` | `pipx install uv` |
| curl, unzip, tar | `curl unzip tar` | `curl unzip tar` | `curl unzip tar` |
| Wine (64-bit, WoW64) | `wine` | `wine` | `wine wine64` |
| nginx | `nginx` | `nginx` | `nginx` |
| bubblewrap, unshare, ip, openssl | `bubblewrap util-linux iproute2 openssl` | `bubblewrap util-linux iproute openssl` | `bubblewrap util-linux iproute2 openssl` |
| Vulkan GPU driver (for DXVK) | your GPU's driver | your GPU's driver | your GPU's driver |
| Unprivileged user namespaces | on by default | on by default | see Ubuntu note below |

## Install and play

From the extracted `gwent-ai` folder:

```sh
scripts/setup.sh --play --prebuilt
scripts/run-local.sh
```

Setup downloads pinned MelonLoader 0.5.7, DXVK 2.7.1, and the `.NET 10` search
worker's NuGet packages (including ONNX Runtime), checks every hash, derives
card data from your client, and installs the mod and deck roster. Choose
**Single-player → Practice** (or **Arena**), and close the game to stop the
session.

- Setup prints `card table: sha256 db0dbb0424c3e29b`; a matching value confirms
  your client matches the build this release was verified with.
- The download starts on the **Fast (512 simulations)** search budget. Press
  **F9 between games** (or open **Settings → Mod**) to raise the budget, pick
  opponent deck filters, or configure emotes, opponent profiles, Coach, or
  Arena drafting. See [Playing and features](playing.md).
- Common flags: `--windowed` (1280×720 window), `--username NAME` (switch
  local profile), `--stock-ai` (built-in AI), `--smoke` (verify local server,
  namespace isolation, Wine, and neural worker without starting the game). See
  [Options](options.md).

**Ubuntu 24.04+ AppArmor note:** Ubuntu restricts unprivileged user namespaces
by default. Setup detects this; options (untested here) are allowing them for
the session (`sudo sysctl kernel.apparmor_restrict_unprivileged_userns=0`) or
adding an AppArmor profile granting `userns` to `/usr/bin/bwrap` and
`/usr/bin/unshare`.

## Build from source

Install the **.NET 10 SDK** and **MinGW-w64 GCC** (`dotnet-sdk mingw-w64-gcc`
on Arch; `dotnet-sdk-10.0 mingw64-gcc` on Fedora;
`dotnet-sdk-10.0 gcc-mingw-w64-x86-64` on Debian/Ubuntu). Run
`scripts/setup.sh --play` (without `--prebuilt`), then `scripts/run-local.sh`.
After changing code, run `scripts/build-local.sh` and
`scripts/prepare-local.py`.

## Isolation

`run-local.sh` runs the server, neural worker and game inside unprivileged
user, network, mount and PID namespaces (`unshare` + `bwrap`):

- GOG hostnames resolve to `127.0.0.1` inside a private loopback-only network
  with no external route (including on `systemd-resolved` distros via a
  namespace-local `nsswitch.conf`).
- `/home`, `/opt` and `/tmp` are hidden behind `tmpfs`; only `.runtime`,
  `data/human-games` and `client` are writable.
- No system hosts file, DNS, firewall, service, or certificate store changes.
  The game keeps GPU, X11 display and audio access. This is practical
  isolation, not a security boundary against a malicious client.

## Logs

All runtime state stays under `.runtime/` (ignored by Git):

| Path | Contents |
| --- | --- |
| `.runtime/logs/` | Server, nginx, DNS, Wine setup, `search-worker.log` and game logs |
| `.runtime/wine/drive_c/users/<you>/AppData/LocalLow/CDProjektRED/Gwent/output_log.txt` | Unity log |
| `../client/MelonLoader/Latest.log` | Loader and mod status; shows whether `GwentAI` loaded |
