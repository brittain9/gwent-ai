# Releases

Each release has its own notes. The strength column names its exact comparison,
sample size, and date. Elo is the rating gap implied by the match score.

| Release | Date | What changed | Strength | Notes |
|---|---|---|---|---|
| 1.0.2 | 7 Dec 2026 | macOS WebGPU (Apple Metal) neural inference replacing CoreML and worker priority fix | Same AI as 1.0.0 | [CHANGELOG.md](CHANGELOG.md) |
| 1.0.1 | 7 Dec 2026 | macOS CoreML acceleration, default local Casual, macOS Wine URL and client deck import fixes | Same AI as 1.0.0 | [CHANGELOG.md](CHANGELOG.md) |
| 1.0.0 | 6 Dec 2026 | Neural ONNX AI on `.NET 10` replacing the previous AI and Mono; adjustable search budgets and six deck filters | 71.9% over 96 paired games (69–0–27, 95% CI 63.5–79.2%) vs the standard previous AI benchmark on unfamiliar constructed decks at 2,048 sims, 5 Dec 2026 | [results/v1.0.0.md](results/v1.0.0.md), [CHANGELOG.md](CHANGELOG.md) |
| 0.5.0 | 4 Nov 2026 | Updated policy and value networks; in-game settings, coach, difficulties, rivals and rated Arena drafters | Final policy update: +24 Elo (95% +7 to +41), 1,160 games / 580 pairs at 6,000 sims vs its immediately preceding build, 4 Nov 2026 | [results/v0.5.0.md](results/v0.5.0.md), [CHANGELOG.md](CHANGELOG.md) |
| 0.4.0 | 18 Oct 2026 | Emotes and early Arena mode; Windows setup fix | Same AI as 0.3.0 | [CHANGELOG.md](CHANGELOG.md) |
| 0.3.0 | 13 Oct 2026 | Value network from round 2 onward | 56% of points (+40 Elo, +12 to +68) vs 0.2.0 over 490 games / 245 pairs at 6,000 sims, 13 Oct 2026 | [results/v0.3.0.md](results/v0.3.0.md) |
| 0.2.0 | 12 Oct 2026 | Native Windows support | Same AI as 0.1.0 | [CHANGELOG.md](CHANGELOG.md) |
| 0.1.0 | 11 Oct 2026 | First release: downloadable mod, workers and source | Earlier version won 30 of 30 games (95% 88.6% to 100%) vs built-in AI, 7 Oct 2026 | [results/v0.1.0.md](results/v0.1.0.md) |
