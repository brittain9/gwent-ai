# Architecture

Gwent AI runs inside the real 2018 client via MelonLoader while delegating
decision search to a headless `.NET 10` process running the game's own rules
engine and ONNX neural networks.

```text
  Gwent.exe (Unity + MelonLoader)
    └── GwentAI.dll (Practice, Casual, Arena, Coach, Settings UI)
           │  loopback TCP (JSON lines: setup / search / stop / done)
           ▼
  GwentHost.Core.dll (.NET 10 headless host)
    ├── Game's own rules engine (loaded from your client at runtime)
    ├── Local client metadata (V2StaticTags + UserData/GwentAI/cards)
    └── ONNX Runtime (data/model/v2-onnx: ensemble + mid-turn models)
```

## Layout

| Path | What it holds |
|---|---|
| `GwentAI/` | MelonLoader mod (`GwentAI.dll`): hooks Practice, Casual, Ranked, Arena, Coach, emotes, profiles, settings UI, and talks to the search worker over loopback TCP |
| `GwentHost.Core/` | `.NET 10` headless host (`GwentHost.Core.dll`): loads the client's rules assemblies via `EngineLoader`, replays verified match history, builds local card tags, runs ONNX inference, and executes fair tree search (`V2/`) plus deck validation (`DeckCheck`) |
| `GwentAI.Tests/` | Engine-free xUnit test suite (`dotnet test`) |
| `data/model/v2-onnx/` | Neural ensemble (`v2_ensemble.onnx`), mid-turn (`v2_midturn.onnx`), and search configuration (`v2_meta.json`); static card tags are computed from your client at startup rather than stored in the models |
| `data/decks/`, `data/arena/` | Credited 2018 ladder deck roster, pool layers, and Arena draft ratings |
| `scripts/` | Setup, build, card-data generation, NuGet dependency verification, sandboxed launch, and game-report packing |
| `server/` | Vendored local stand-in server and restoration mod (originated from Somnia41205's community server, MIT) |
| `platform/` | Network isolation probes (`netprobe.c`), macOS `sandbox-exec` profile and routing dylib (`platform/macos/`), and Windows in-process routing (`platform/windows/`) |

## How a move is searched

1. **Position replay & verification:** When the AI's turn opens, `GwentAI.dll`
   sends the match moves and a public position fingerprint to
   `GwentHost.Core.dll`. The worker incrementally advances its cached replay
   of the match and verifies that its public fingerprint matches the live
   client before searching.
2. **Fair encoding & neural belief:** `V2Tracker` and `V2Encoder` encode only
   public information and the AI's own hand/deck into tensors. The ensemble
   network outputs action priors, position values, and probability
   distributions over the opponent's hidden hand, hidden deck, and hidden
   hand/deck buffs.
3. **World sampling:** `V2WorldSampler` samples plausible opponent hands and
   deck compositions consistent with all seen cards, deck-building rules
   (including Constructed, Arena, Ciri: Nova, and Shupe constraints), and the
   neural belief predictions.
4. **Coupled tree search:** `V2TreeSearch` runs macro-turn PUCT search across
   the sampled worlds using the real rules engine (`GwentHost.Core` +
   `Playout`), resolving multi-step sub-actions (`Play → Placement → Target /
   Choice`) with the mid-turn network and backing up control-variate centered
   values to the root.
5. **Local client metadata:** No CDPR card stats are shipped. Setup runs
   `scripts/install-card-data.py` to generate `roles.json`,
   `answer-params.json`, and a client `manifest.json` inside your client's
   `UserData/GwentAI/cards/`. At startup, `V2StaticTags` computes the card-tag
   table directly from your client's engine metadata and verifies its digest
   against `v2_meta.json` before loading the ONNX sessions.

## Key modules

- **`GwentAI/Practice/`:** `PracticeAI` (match lifecycle, seat management,
  game records), `WorkerSearch` + `SearchProtocol*` (loopback TCP client),
  `V2SearchTiers` & `Tiers` (search budgets & difficulty caps), `DealModes` &
  `Roster` (deck filters), `ArenaMatch`/`ArenaDraft`/`ArenaPicker`,
  `CasualMatch`/`LocalProgression`/`RankedOpponent`, `PracticeCoach`/`Coach`,
  `PracticeEmotes`/`Personality`/`PracticeProfiles`/`PracticeGoodGame`,
  `ModSettings`/`SettingsPage` (Settings → Mod UI), `DevOverlay`, `PowerSaver`.
- **`GwentAI/Search/` & `GwentAI/Sim/`:** `Actions`, `CardRoles`, `Belief`,
  `FaceDownGuess`, `PassRules`, `RowSlots`, `FairAgent`, `Playout`, `Replay`,
  `MoveLog`, `AnswerLog`, `SearchPatches`, `StockAiPatches`.
- **`GwentHost.Core/V2/`:** `V2SearchWorker`, `V2OnnxModel`, `V2StaticTags`,
  `V2Tracker`, `V2Encoder`, `V2WorldSampler`, `V2TreeSearch`.
- **`scripts/`:** `setup.sh` / `windows_play.py` (prerequisites, pinned
  downloads, `host_core_deps.py` SHA-256 NuGet verification, client card-data
  generation), `build-local.sh`, `run-local.sh` / `local_session.py` /
  `windows_session.py`, `game-report.py`.
