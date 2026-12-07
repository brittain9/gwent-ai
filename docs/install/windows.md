# Windows

The 2018 Gwent client is a native Windows program, so Windows needs no Wine
and no container. Earlier releases were tested on Windows 11 (x86-64); the
complete `1.0.0` release has not yet been verified end-to-end on Windows.

## Prerequisites

- Your own [Gwent 0.9.24.3.432 client](client.md), extracted to a folder named `client`.
- **64-bit Python 3.10 to 3.14** and the **.NET 10 runtime**:

```powershell
winget install Python.Python.3.12
winget install Microsoft.DotNet.Runtime.10
```

Open a new PowerShell window afterwards so `python` and `dotnet` are on `PATH`.

## Install

1. [Download the latest release](https://github.com/brittain9/gwent-ai/releases/latest)
   (`gwent-ai-v1.0.0.zip`) and extract it beside `client`:

```text
Games\Gwent\
├── client\     Gwent.exe, Gwent_Data\, ...
└── gwent-ai\   this project
```

2. Open PowerShell or `cmd.exe` in `gwent-ai` and run setup once:

```powershell
scripts\setup.cmd
```

If your client is elsewhere, pass `--client D:\path\to\client`. Setup needs no
administrator rights: it fetches pinned dependencies (MelonLoader 0.5.7,
nginx, and the `.NET 10` search worker's NuGet packages including ONNX
Runtime), verifies every SHA-256 hash, generates card data from your client,
and installs the mod and deck roster.

Setup prints `card table: sha256 db0dbb0424c3e29b`; a matching hash confirms
your client matches the one this release was tested with.

## Play

```powershell
scripts\run-local.cmd
```

The game starts and signs in to a local server on `127.0.0.1`. Choose
**Single-player → Practice** (or **Arena**). Close the game to end the
session; the local server and search worker stop automatically.

- The download starts on the **Fast (512 simulations)** search budget so CPU
  turns stay responsive. Press **F9 between games** (or open **Settings →
  Mod**) to raise the budget, change opponent deck filters, or enable Coach,
  opponent profiles, or Arena drafters. See [Playing and features](playing.md).
- Common flags: `--windowed` (1280×720 window), `--username NAME` (switch
  local profile), `--stock-ai` (built-in AI), `--smoke` (verify local server
  and neural search worker without starting the game). See
  [Options](options.md).

## What setup touches on your PC

Nothing outside two folders, with no administrator rights:

- **`gwent-ai\`:** pinned downloads in `.local\`, a Python `.venv\` for the
  local server, and runtime data, logs, and this install's private TLS
  certificate in `.runtime\`.
- **`client\`:** MelonLoader, the restoration mod and `GwentAI.dll` in
  `Mods\`, the `GwentSessionNet` plugin in `Plugins\`, locally generated card
  data in `UserData\`, and two server-endpoint settings files in
  `Gwent_Data\StreamingAssets\Settings\` (originals are backed up).

While the game runs, `GwentSessionNet` routes GOG hostnames to `127.0.0.1`
inside the game process and trusts only this install's certificate. Setup does
not edit `hosts`, DNS, firewall rules, Windows services, or Windows' trusted
certificate store.

If Windows Firewall asks whether `Gwent.exe` may use public or private
networks, choose **Cancel**—the game only talks to `127.0.0.1`.

If the game cannot sign in, `scripts\setup.cmd --trust-cert` is an optional
fallback that adds this install's end-entity certificate to your user Root
store (`--untrust-cert` removes it).

## Uninstall

```powershell
scripts\setup.cmd --uninstall
```

Removes everything setup added to `client\`, restores backed-up client
settings, and removes any trusted certificate. Then delete `gwent-ai\`.

## Troubleshooting

- **.NET 10 missing:** run `winget install Microsoft.DotNet.Runtime.10`, open
  a new terminal, and run `scripts\setup.cmd` again.
- **Failed building wheel for `lz4`:** use 64-bit Python 3.10–3.14
  (`winget install Python.Python.3.12`), open a new terminal, and rerun setup.
- **Ports in use:** GOG Galaxy uses `9977` (quit it); a local web server or
  VPN client may hold `443`.
- **Logs:** `gwent-ai\.runtime\logs\` (including `search-worker.log`) and
  `client\MelonLoader\Latest.log`.
