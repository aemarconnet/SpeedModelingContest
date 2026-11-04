# Speed Modeling Contest

A portable Windows app for running timed SOLIDWORKS speed-modeling
contests: participants register, read the drawings in the app, model the
part in SOLIDWORKS, and submit. Each submission is timed, saved under the
participant's name, graded against a key part through the SOLIDWORKS API,
and posted to a live tiered leaderboard.

- **Tier 1**: accurate models, ranked by time
- **Tier 2**: minor deviations (within 1 % mass/volume), ranked by time
- **Tier 3**: over 1 % off, ranked by accuracy, with time as the tie-breaker

## Status

Milestone **M0** (skeleton, toolchain and spikes) is done. See
[docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) and
[docs/DESIGN.md](docs/DESIGN.md); section 16.3 lists the milestones.

## Build

Needs Windows 10/11 and a local SOLIDWORKS install (for the API interop
DLLs). Nothing else needs installing:

```powershell
.\build.ps1
```

On first run, `build.ps1` installs the .NET SDK into `tools\dotnet` (per
user, no admin, not on PATH). It then builds, runs the unit tests, and
publishes the portable app to `dist\SpeedModelingContest\`. Copy that
folder to any PC with SOLIDWORKS; .NET Framework 4.8 already ships with
Windows.

Options: `-Configuration Debug`, `-SkipTests`,
`-SolidWorksApiDir <folder with SolidWorks.Interop.sldworks.dll>`.

## Run

| Command | What it does |
|---|---|
| `SpeedModelingContest.exe` | Diagnostics window (M0): SolidWorks connect / smoke test, and the PDF drawing viewer |
| `SpeedModelingContest.exe spike-sw [--keep-open] [--out r.json]` | Connects to SOLIDWORKS (starting it if needed), runs the smoke test, and closes it again if this run started it |
| `SpeedModelingContest.exe spike-pdf <drawing.pdf> <outDir> [--width 1600] [--out r.json]` | Renders every sheet to PNG with the viewer's renderer |
| `SpeedModelingContest.exe grade --key k.SLDPRT --part p.SLDPRT [--overlay-dir d] [--out r.json]` | Grades one part against a key: tier, mass/volume error, 3D shape overlap, integrity notes; optionally writes the colour-coded difference part and a PNG |
| `SpeedModelingContest.exe test-grading <folder> [--rebuild] [--out r.json]` | Builds the regression parts through the SOLIDWORKS API (key plus 13 variants with known answers) and grades them all; exit code 0 only if every one lands where expected |
| `SpeedModelingContest.exe version` | Prints the version |

## Repository layout

| Path | Contents |
|---|---|
| `src/Smc.Core` | Domain logic with no SOLIDWORKS dependency (unit-tested) |
| `src/Smc.SolidWorks` | SOLIDWORKS connection, worker thread, grading (from M1) |
| `src/Smc.App` | WPF app, CLI verbs, drawing viewer |
| `tests/Smc.Core.Tests` | xUnit tests for `Smc.Core` |
| `samples/sample-drawing.pdf` | Two-sheet synthetic drawing for viewer tests |
| `docs/REQUIREMENTS.md` | Requirements from the research and interview |
| `docs/DESIGN.md` | Software design: architecture, flows, grading, delivery, milestones |
| `reference/GradingMacro_V7.bas` | SOLIDWORKS VBA batch-grading macro the checker is ported from |
