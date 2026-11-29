# PawnForgeCS

PawnForgeCS is a UCI chess engine written in C# (.NET 11). It combines a modern
alpha-beta search with a fully embedded, self-designed and self-trained neural
network evaluation, Syzygy tablebase probing, and multi-threaded Lazy SMP search.

Windows 11 x64 is the primary platform. macOS arm64 and Linux x64 are supported
from the same source and use the same PGO release path.

A detailed capability overview is in
[`PawnforgeCS-feature-list.md`](PawnforgeCS-feature-list.md).

## Download

Self-contained release binaries are attached to the
[v1.0 release](https://github.com/JoergKau/PawnForgeCS--UCI-Chess-Engine/releases/tag/v1.0)
and committed under `publish/`:

| Platform        | Archive                         | Executable          |
| --------------- | ------------------------------- | ------------------- |
| Windows 11 x64  | `publish/PawnForgeCS-1.0-win-x64.zip`   | `PawnForge.UCI.exe` |
| macOS arm64     | `publish/PawnForgeCS-1.0-osx-arm64.zip` | `PawnForge.UCI`     |
| Linux x64       | `publish/PawnForgeCS-1.0-linux-x64.zip` | `PawnForge.UCI`     |

Each archive holds one `PawnForgeCS-1.0-<rid>/` folder with the engine
executable, `README.md`, `PawnforgeCS-feature-list.md`, `LICENSE` and
`THIRD-PARTY-NOTICES.md`. Unzip it and run the executable; no .NET runtime
installation is required.

## Neural network

The evaluation is a fully self-designed, self-trained NNUE in the v5 net format:
768 input slots (2 colours × 6 piece types × 64 squares) bucketed into 8 king
regions with a mirrored per-perspective mapping, L1 = 512, and a single output
head over the concatenated 2 × 512 SCReLU activations — 3,147,265 parameters in
a 6.3 MB embedded file (`jokausch.nnue`, description `v5_poolv9_512_auxwdl-150`).
Updates are fully incremental with a lazy own-king refresh; cold-start and
incremental evaluations are bit-identical. A strict structure report on the
shipped net passes: checksum OK, no genuinely dead input rows, and the two
output halves are distinct.

## Training

Positions are harvested from selected public Lichess game archives and
**re-scored with Stockfish** to produce teacher centipawn labels; the pool of
record contains 406,449,912 positions (~12.1 GiB), including curated endgame
shards. The complete training workflow is implemented on top of the **bullet**
Rust/CUDA trainer with a custom network example covering architecture, buckets,
quantization and export. A full run takes roughly 3–5 hours on a single laptop
GPU (150 epochs, batch 16,384, linear loss against pure Stockfish labels),
followed by material-ordering, region-audit, teacher-correlation, side-to-move
flip, bit-exactness and 600-game match gates before promotion.

## Strength

- test 100 rounds against iris v2.0 (https://github.com/citrus610/iris) ranked on CCRL with ELO 3400 (29.11.2026)
- played with fastchess (https://github.com/Disservin/fastchess) on Intel Maxwell with the avx2 engine version. 

```
--------------------------------------------------
Results of PF vs iris (40/900, 1t, 256MB, UHO_Lichess_4852_v1.epd):
Elo: -20.87 +/- 41.93, nElo: -34.14 +/- 68.10
LOS: 16.29 %, DrawRatio: 42.00 %, PairsRatio: 0.71
Games: 100, Wins: 23, Losses: 29, Draws: 48, Points: 47.0 (47.00 %)
Ptnml(0-2): [2, 15, 21, 11, 1], WL/DD Ratio: 0.91
--------------------------------------------------
```

**PawnForgeCS: ~3400 ELO**

## Requirements

- Windows 11 x64 is the primary build and test platform (the CCRL candidate).
- [.NET 11 SDK](https://dotnet.microsoft.com/download) (the exact version is
  pinned in `global.json`).
- On x64, the .NET 11 runtime raises the CPU floor to **x86-64-v2** (SSE4.2 +
  POPCNT), i.e. any x86-64 CPU from roughly 2009 onward. ARM builds need ARMv8
  (Apple Silicon, Raspberry Pi 4 class).
- Optional: a Syzygy tablebase directory for endgame probing.
- Optional: a Stockfish binary for the external-oracle test gates (the suite
  runs without it; those checks are skipped).

## Build

Windows 11 x64:

```bat
dotnet build PawnForgeCS.slnx -c Release
```

The engine binary is
`src\PawnForge.UCI\bin\Release\net11.0\PawnForge.UCI.exe` on Windows. On
macOS and Linux the same path uses forward slashes and has no `.exe`.

```bash
dotnet publish src/PawnForge.UCI/PawnForge.UCI.csproj -c Release \
  -r osx-arm64 --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:ServerGarbageCollection=true -p:TieredPGO=true -o publish/osx-arm64

dotnet publish src/PawnForge.UCI/PawnForge.UCI.csproj -c Release \
  -r linux-x64 --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:ServerGarbageCollection=true -p:TieredPGO=true -o publish/linux-x64
```

Server GC and dynamic PGO are also set in `PawnForge.UCI.csproj`, so the
`-p:ServerGarbageCollection` and `-p:TieredPGO` arguments above repeat the
project settings and are a no-op; they are shown explicitly so the build
command is self-describing.

The release wrapper builds the same artifacts and zips them. It runs in a bash
shell (Git Bash or WSL on Windows); `MODE=pgo` is the default:

```bash
MODE=pgo scripts/package-release.sh win-x64
MODE=pgo scripts/package-release.sh osx-arm64
MODE=pgo scripts/package-release.sh linux-x64
```

### Release build: dynamic PGO on all three platforms

The release artifact is the runtime's **dynamic PGO** build on every platform:
`TieredPGO=true`, Server GC, and the call-counting delay set to zero in the
runtimeconfig. The profile is collected and consumed on the machine that runs
the engine, so it is measured there and never copied between hosts.

The same mechanism was built and measured on all three supported platforms —
Windows 11 x64, macOS arm64 and Linux x64 — and the PGO build was faster than
the same binary with `DOTNET_TieredPGO=0` on each of them, with the node pins
unchanged. No platform is a stand-in for another: NPS and the PGO effect are
host properties. `scripts/pgo_verify.py` prints the number for the host it runs
on.

The comparison builds (NativeAOT and composite ReadyToRun) measured slower than
PGO at steady state, so neither is the release default. `MODE=r2r` and
`MODE=aot` in the release script build them only for comparison. The `dotnet
publish` command above produces the Windows PGO build.

Run the PGO check on each platform against the binary built there:

**Windows 11 x64**

```bat
python scripts\pgo_verify.py --engine publish\win-x64\PawnForge.UCI.exe --depth 18
```

**macOS arm64**

```bash
python3 scripts/pgo_verify.py --engine publish/osx-arm64/PawnForge.UCI --depth 18
```

**Linux x64**

```bash
python3 scripts/pgo_verify.py --engine publish/linux-x64/PawnForge.UCI --depth 18
```

`scripts/pgo_verify.py` runs the same binary once with `DOTNET_TieredPGO=1` and
once with `=0`, checks the fixed-depth node pin on every run, and reports the
median NPS ratio. Add `--runs 5` for a longer measurement and `--require-gain`
to fail when PGO is not faster on the host.

## Run

On Windows 11 x64:

```bat
src\PawnForge.UCI\bin\Release\net11.0\PawnForge.UCI.exe
```

or the self-contained release binary from `publish/PawnForgeCS-1.0-win-x64.zip`.

On macOS or Linux, run
`./src/PawnForge.UCI/bin/Release/net11.0/PawnForge.UCI`.

The engine speaks UCI on stdin/stdout and can be used with any UCI-compatible
GUI or match runner (Cute Chess, Arena, BanksiaGUI, fastchess, …).

A quick handshake check on Windows:

```bat
(echo uci & echo isready & echo quit) | src\PawnForge.UCI\bin\Release\net11.0\PawnForge.UCI.exe
```

On macOS or Linux use
`printf 'uci\nisready\nquit\n' | ./src/PawnForge.UCI/bin/Release/net11.0/PawnForge.UCI`.

## UCI options

The engine advertises thirteen user-facing options:

| Option             | Type   | Default | Description                                                                                                                      |
| ------------------ | ------ | ------- | -------------------------------------------------------------------------------------------------------------------------------- |
| `Hash`             | spin   | 256     | Transposition table size in MB                                                                                                   |
| `Large Pages`      | check  | false   | Windows: allocate the table from 2 MB pages (needs the "Lock pages in memory" privilege; falls back to normal memory without it) |
| `Threads`          | spin   | 1       | Search threads                                                                                                                   |
| `Move Overhead`    | spin   | 50      | Safety margin in ms for GUI/match lag                                                                                            |
| `Clear Hash`       | button | —       | Clears the transposition table                                                                                                   |
| `Own Book`         | check  | false   | Enables the opening book                                                                                                         |
| `Book File`        | string | —       | Path to a `.ctg` book                                                                                                            |
| `Book Depth`       | spin   | 16      | Maximum book ply                                                                                                                 |
| `SyzygyPath`       | string | —       | Tablebase directory (or `;`/`:`-separated list)                                                                                  |
| `SyzygyRootProbe`  | check  | false   | Direct DTZ-optimal root probing                                                                                                  |
| `Syzygy50MoveRule` | check  | true    | Honour the 50-move rule in tablebase scores                                                                                      |
| `EvalFile`         | string | —       | Load an alternative `.nnue` network                                                                                              |
| `Contempt`         | spin   | 0       | Draw-score bias in centipawns                                                                                                    |

### Hidden research levers

The search exposes many additional tuning parameters as _hidden_ options. They
are fully functional via `setoption name <Name> value <Value>` and via the
`param:Name=Value` command-line override, but they are deliberately absent from
the `uci` handshake so GUI option dialogs stay focused on the thirteen options
above. Match runners such as fastchess only forward `option.*` arguments for
names they see in the handshake — use `param:` (passed verbatim to the engine)
or scripted stdin to deliver a hidden lever in automated matches.

## Tournament use

The shipped defaults are tournament-friendly:

- The **Windows x64** release zip is the build intended for CCRL and Windows
  match runners.
- `Own Book` defaults to **OFF**; no position learning is performed. A tester's
  own opening book and ponder settings can be used unchanged.
- Suggested settings: `Hash` 128–256 MB, `Threads` 1. Optional `SyzygyPath`
  enables 3-4-5 piece tablebases; `SyzygyRootProbe` stays off by default.
- `scripts/package-release.sh` builds the release zips
  (`publish/PawnForgeCS-<version>-<rid>.zip`), each containing the engine
  executable, README, feature list, license and third-party notices. The
  default `MODE=pgo` is the measured-fastest build on every host tested; see
  the release-build section above.

## Testing

```bat
dotnet test PawnForgeCS.slnx -c Release
```

The suite contains 870 tests covering perft/move generation, search behaviour,
the NNUE loader/accumulator/evaluator, tablebases, the opening-book reader, and
the UCI plumbing. Fixtures that are validated against an external Stockfish
oracle run when a `stockfish` binary is on `PATH` or `PAWNFORGE_STOCKFISH`
points at one; otherwise those checks no-op.

The deterministic benchmark identity check on Windows:

```bat
(echo uci & echo bench 16 1 1 & echo quit) | src\PawnForge.UCI\bin\Release\net11.0\PawnForge.UCI.exe
```

On macOS or Linux use
`printf 'uci\nbench 16 1 1\nquit\n' | ./src/PawnForge.UCI/bin/Release/net11.0/PawnForge.UCI`.

A two-binary gate and a balanced speed comparison are included (Windows paths
shown; use `python3` and `/` on macOS/Linux):

```bat
:: Any search-neutral change: both binaries must print identical totals.
python scripts\bench_identity_check.py --a old\PawnForge.UCI.exe --b new\PawnForge.UCI.exe

:: Speed: A B B A rounds, node pin checked on every run (use A A as a control).
python scripts\ab_bench.py old\PawnForge.UCI.exe new\PawnForge.UCI.exe --depth 16 --rounds 4

:: The dynamic-PGO effect on this host.
python scripts\pgo_verify.py --engine new\PawnForge.UCI.exe --depth 18
```

The depth-16 bench node count for the shipped binary is **1,285,264**
(`bench 6` **7,553**, `bench 12` **203,939**, `bench 18` **3,668,723** — the
fixed-depth identity gate used by `scripts/pgo_verify.py` and the release
scripts). Every node is counted once (Bug 152), so these totals are lower than
the ones of the development builds before the fix. A search
change that moves any of them is a different engine and must be reviewed as such.

## Credits

In no particular order, these engines have been notable sources of ideas or inspiration:

- [Calvin 6.6.1](https://github.com/kelseyde/calvin-chess-engine)
- [Pedantic 2.1.0](https://github.com/JoAnnP38/PedanticRF)

tools used during development:

- [Fathom ](https://github.com/jdart1/Fathom)
- [Fastchess](https://github.com/Disservin/fastchess)
- [Cutechess](https://github.com/cutechess/cutechess)

Opening positions from:

- [UHO_Lichess_4852_v1.epd](https://github.com/official-stockfish/books)

## License

MIT — see [`LICENSE`](LICENSE). Third-party attributions and license texts are
in [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).
