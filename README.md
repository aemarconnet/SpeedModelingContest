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

Milestones **M0** (toolchain and spikes), **M1** (grading engine),
**M2** (the single-PC station with two-part events, time limit and
integrity checks) and **M3** (sealed events, the Prepare Event tool and the
staff password) are done. Next is M4: delivering results between PCs
(shared folder, USB, HTTP host). See [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) and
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
Windows. Publishing over an existing folder replaces the app files and
keeps `events\`, `data\` (results), `logs\` and `station.json`.

## Try the station

```powershell
.\dist\SpeedModelingContest\SpeedModelingContest.exe make-sample-event
.\dist\SpeedModelingContest\SpeedModelingContest.exe
```

The first command builds a two-part sample event (keys made in SOLIDWORKS)
and a `station.json`; the second runs the station. Staff keys:
Ctrl+Shift+Q quit, Ctrl+Shift+X abort the current attempt,
Ctrl+Shift+D diagnostics.

The sample is a *plain* event: its drawings and keys are ordinary files,
fine for a rehearsal. For a real event, seal it:

```powershell
.\dist\SpeedModelingContest\SpeedModelingContest.exe prepare
```

The Prepare Event window takes the event name, each part's drawing (PDF)
and answer key (SLDPRT), the rules and an admin password. It self-grades
every key in SOLIDWORKS and writes `events\<event id>\` with the drawings,
keys and rules encrypted. Copy that folder to every station. Each station
asks for the password once when it starts, and again to quit, abort or open
diagnostics.

**Sealed sample events on the dev PC.** The end-to-end tests seal copies of
the sample into `dist\m3\events`:
- `sample-sealed`, which `dist\m3\station.json` runs;
- `sample-timed`, with a 40 s limit;
- `sample-gui`, first made through the Prepare Event window (25 min limit);
- `sample-regress`, a spare copy for regression runs;
- `sample-tampered`, which must refuse to unlock.

Their admin password is `SOLIDWORKS_ROCKS`. To try the Unlock screen,
run `.\dist\m3\SpeedModelingContest.exe`. The `dist` folder isn't in git,
so these events exist only on the dev PC. The password is for these
synthetic samples only: never reuse it for a real event, and don't write a
real event's password here.

Options: `-Configuration Debug`, `-SkipTests`,
`-SolidWorksApiDir <folder with SolidWorks.Interop.sldworks.dll>`.

## Run

| Command | What it does |
|---|---|
| `SpeedModelingContest.exe` | The contest station for the event named in `station.json` |
| `SpeedModelingContest.exe --diagnostics` | Diagnostics window: SolidWorks connect / smoke test, and the PDF drawing viewer |
| `SpeedModelingContest.exe prepare [plainEventFolder]` | The Prepare Event window: seals drawings, keys and rules with an admin password into `events\<id>` |
| `SpeedModelingContest.exe prepare-event <plainEventFolder> --password-file <file> [--out <eventsFolder>] [--id <id>] [--name <name>] [--replace] [--use]` | The same from the command line, from a plain event folder. The password is read from a file so it never shows in the process list |
| `SpeedModelingContest.exe make-sample-event [eventsFolder] [--keep-open]` | Builds the two-part sample event (plain; keys made in SOLIDWORKS) and, if missing, a `station.json` that runs it |
| `SpeedModelingContest.exe robot part1\|part1-ui\|part2\|wrong\|close\|peek --doc <work.SLDPRT> [--open <file>]` | Test hook: models a sample answer into that open part as a participant would, closes it, or opens another file (peek). `part1-ui` leaves its sketch open a moment and runs Boss-Extrude through its real PropertyManager, for the before-exit and settings shots |
| `SpeedModelingContest.exe make-video <attemptFolder> [--event <eventFolder>] [--password-file <file>] [--out v.mp4]` | Rebuilds an attempt's process video (MP4) from the shots the station took as the participant modeled; a sealed event's drawings need the password |
| `SpeedModelingContest.exe recent-files` / `probe-recent [folder]` | Support: SOLIDWORKS' Recent Documents list, and which ways of saving and opening parts add to it |
| `SpeedModelingContest.exe open-docs` | Support: the documents open in SOLIDWORKS (visible or hidden, with paths), as the "other documents opened" check sees them |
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
