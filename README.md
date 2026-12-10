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
integrity checks), **M3** (sealed events, the Prepare Event tool and the
staff password), **M4** (results between PCs by network host, shared
folder or USB stick, and the host's audience leaderboard) and **M5** (the
admin panel, crash recovery, and parts kept encrypted on the station) are
done. **M6** (field readiness) needs people and PCs to finish: so far the app
has run only on SOLIDWORKS 2026, and only in scripted rehearsals on one PC.
See [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) and
[docs/DESIGN.md](docs/DESIGN.md); section 16.3 lists the milestones and what
M6 still needs.

**New here?** Start with [Getting started](docs/GETTING-STARTED.md), a walk-through with screenshots. For a numbered set-up checklist and FAQ, see the [Quick start](docs/QUICK-START.md).

**Running an event?** Read [STAFF-GUIDE.TXT](src/Smc.App/STAFF-GUIDE.TXT),
which ships beside the app: preparing the event, a rehearsal checklist, what
to do when something goes wrong, and the awards.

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
Ctrl+Shift+A admin panel, Ctrl+Shift+Q quit, Ctrl+Shift+X abort the current
attempt, Ctrl+Shift+D diagnostics, Ctrl+Shift+U sync with a USB stick.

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
the sample into `dist\test\m3\events`:
- `sample-sealed`, which `dist\test\m3\station.json` runs;
- `sample-timed`, with a 40 s limit;
- `sample-gui`, first made through the Prepare Event window (25 min limit);
- `sample-regress`, a spare copy for regression runs;
- `sample-tampered`, which must refuse to unlock.

Their admin password is `SOLIDWORKS_ROCKS`. To try the Unlock screen,
run `.\dist\test\m3\SpeedModelingContest.exe`. The `dist` folder isn't in git,
so these events exist only on the dev PC. The password is for these
synthetic samples only: never reuse it for a real event, and don't write a
real event's password here.

Options: `-Configuration Debug`, `-SkipTests`,
`-SolidWorksApiDir <folder with SolidWorks.Interop.sldworks.dll>`.

## Several PCs

Every station keeps its results first, then delivers them the way its
`station.json` says (`"Delivery"`):

| Mode | Results travel | "Once per person" across stations | The station's leaderboard |
|---|---|---|---|
| `local` (default) | stay on this PC | this PC's results | this PC's |
| `server` | over the network to the host PC | asked of the host as each person registers | the host's, every 5 s |
| `sharedFolder` | into a shared folder | a file per person in the share | read from the share; no host needed |
| `usb` | on a stick staff carry (Ctrl+Shift+U) | the host's list from the last sync | the host's from the last sync, plus this PC's |

**Joining a host (0.5.0).** A PC with only the app, and no event folder,
shows a Join screen: it lists the hosts on the network, staff type the
host's join code (shown under the host's leaderboard) and, once, the event
password, and the host sends
it the active exam. The PC then runs as a station and finds the host by
itself. A host can hold several exams under `events\` and switch the
active one in the same tab. Stations send the host a heartbeat every 10 s,
so the host shows each as ready, competing or away. DESIGN.md 11.3 to 11.5.

A station. Copy the same folder to every station: each one is named after its PC, and with no `ServerUrl` it finds the host on the network by itself (give `ServerUrl` only if the network blocks the search):

```json
{
  "Role": "station",
  "Event": "events\\expo-2026",
  "Delivery": { "Mode": "server" }
}
```

The host PC (no SOLIDWORKS needed):

```json
{
  "Role": "host",
  "Event": "events\\expo-2026",
  "Delivery": { "SharedFolder": "" },
  "Host": { "HttpPort": 8765 }
}
```

- **Network set-up without editing files:** admin panel (Ctrl+Shift+A),
  **Network and settings**. Choose whether this PC is the host or a station.
  The host shows its addresses; a station's **Search the network** finds the
  running host for this event and fills in its address. The search uses a UDP
  broadcast on port 8766, so it needs both PCs on one network that passes
  broadcasts; otherwise type the address.
- **In a browser:** anyone on the venue network can follow the live
  leaderboard at `http://<host address>:8765/`, which the host's status line
  shows. Staff get a read-only status page at `/status`: stations, results
  held for review, registrations without a result. It needs the code shown in
  the host's admin panel, which is new each time the host starts. Changes to
  results are made only in the admin panel on the host. A one-PC contest
  (a station whose results stay on that PC, delivery `local`) serves the same
  pages itself, at `http://<that PC>:8765/`.
- **No password at start:** events prepared now hold an unlock file
  (`event.unlock`), so stations and the host open by themselves. The event
  password is asked only for staff actions (admin panel, quit, abort,
  diagnostics, recovery). Prepare Event can keep the start-up password, and
  the admin panel turns it on or off for an event folder.
- **The host** starts with `SpeedModelingContest.exe` (or `... host`), opens
  the event (with the password if it has no unlock file), and shows the combined leaderboard for the
  audience: each new finisher is announced for 10 s, and a long board
  scrolls slowly. Its status line gives the address for the stations'
  `ServerUrl`, and the stations it has heard from.
- **Firewall:** the first time the host runs, Windows asks whether to let
  it on the network. Allow it on the venue's network. The app never
  changes firewall settings itself.
- **Shared folder:** set the same folder as the stations' `SharedFolder`
  and the host's `Delivery.SharedFolder`; the host then takes results in
  from it.
- **USB:** at each station press Ctrl+Shift+U (event password): its results
  go onto the stick, and the host's leaderboard comes back. At the host,
  Ctrl+Shift+U takes the stick's results in and writes the leaderboard
  back. Any removable drive works; the folder is `SMC\<event id>`.
- **Sealed packages:** results of a sealed event travel encrypted with the
  event's keys, so a package on a share or stick can't be opened or
  changed.
- **Offline:** if the host or share can't be reached, people can still
  register (the station checks its own results). Their results wait in
  `data\<event>\outbox\` and go when it is back; the staff corner of the
  idle screen shows "Results not yet delivered: N". If someone competed at
  two stations that couldn't check each other, the host holds the later
  result for staff review.

## During and after the event

**Admin panel** (Ctrl+Shift+A and the event password, between attempts; on
the host it lists everyone's results, on a station its own):
- **Results:** details, flags and overlay for each attempt. Approve a result
  held for review, disqualify, void or reinstate, add notes, credit time. To
  let someone enter again, void their earlier entry. Decisions made at the
  host stand, even if the station re-sends that result later.
- **Leaderboard:** freeze for the awards. Boards say "Results revealed at
  the awards"; participants still see their own tier and time.
- **Data:** export all results to CSV (with contacts), export submissions,
  sync a USB stick, purge contact details after the event. Purging keeps the
  results and a scrambled key, so a purged person still can't enter again.
- **Station settings** and, on the host, reservations with no result yet.

**Parts stay encrypted on the station.** For a sealed event, the part being
modeled lives in a random temp folder, and each finished part, overlay,
process shot and video in `data\` is encrypted, so a later participant can't
open them with File > Open. Use **Export submissions** to get the plain
files, named for the grading macro (`First Last - Event Part 1.SLDPRT`). A
plain (rehearsal) event keeps ordinary files in `submissions\`.

**Crashes.** If SolidWorks closes mid-attempt, the clock pauses. If the
station itself stops, restarting it finds the attempt, with its time up to
the crash (the clock is saved every 5 s). Either way a Recovery screen offers
staff (with the event password) three choices: resume from the part's last
save, end and grade the last save, or abort. The time it was down isn't
counted, and the record says what happened.

## Run

| Command | What it does |
|---|---|
| `SpeedModelingContest.exe` | The contest station for the event named in `station.json`, or the host if it says `"Role": "host"` |
| `SpeedModelingContest.exe host` | The host: takes in the stations' results (network, shared folder, USB) and shows the combined leaderboard |
| `SpeedModelingContest.exe --diagnostics` | Diagnostics window: SolidWorks connect / smoke test, and the PDF drawing viewer |
| `SpeedModelingContest.exe prepare [plainEventFolder]` | The Prepare Event window: seals drawings, keys and rules with an admin password into `events\<id>` |
| `SpeedModelingContest.exe prepare-event <plainEventFolder> --password-file <file> [--out <eventsFolder>] [--id <id>] [--name <name>] [--replace] [--use]` | The same from the command line, from a plain event folder. The password is read from a file so it never shows in the process list |
| `SpeedModelingContest.exe make-sample-event [eventsFolder] [--keep-open]` | Builds the two-part sample event (plain; keys made in SOLIDWORKS) and, if missing, a `station.json` that runs it |
| `SpeedModelingContest.exe robot part1\|part1-ui\|part2\|wrong\|close\|peek --doc <work.SLDPRT> [--open <file>]` | Test hook: models a sample answer into that open part as a participant would, closes it, or opens another file (peek). `part1-ui` leaves its sketch open a moment and runs Boss-Extrude through its real PropertyManager, for the before-exit and settings shots |
| `SpeedModelingContest.exe make-video <attemptFolder> [--event <eventFolder>] [--password-file <file>] [--out v.mp4]` | Rebuilds an attempt's process video (MP4) from the shots the station took as the participant modeled; a sealed event's drawings and sealed shots need the password, and sealed shots need `--out` |
| `SpeedModelingContest.exe recent-files` / `probe-recent [folder]` | Support: SOLIDWORKS' Recent Documents list, and which ways of saving and opening parts add to it |
| `SpeedModelingContest.exe open-docs` | Support: the documents open in SOLIDWORKS (visible or hidden, with paths), as the "other documents opened" check sees them |
| `SpeedModelingContest.exe spike-sw [--keep-open] [--out r.json]` | Connects to SOLIDWORKS (starting it if needed), runs the smoke test, and closes it again if this run started it |
| `SpeedModelingContest.exe spike-pdf <drawing.pdf> <outDir> [--width 1600] [--out r.json]` | Renders every sheet to PNG with the viewer's renderer |
| `SpeedModelingContest.exe grade --key k.SLDPRT --part p.SLDPRT [--overlay-dir d] [--out r.json]` | Grades one part against a key: tier, mass/volume error, 3D shape overlap, integrity notes; optionally writes the colour-coded difference part and a PNG |
| `SpeedModelingContest.exe test-grading <folder> [--rebuild] [--out r.json]` | Builds the regression parts through the SOLIDWORKS API (key plus 13 variants with known answers) and grades them all; exit code 0 only if every one lands where expected |
| `SpeedModelingContest.exe check-solidworks [folder]` | Run once on each SOLIDWORKS version before an event: tries the API calls a station relies on, then builds and grades the regression parts. Writes `solidworks-check\solidworks-check-report.txt`; exit code 0 only if nothing failed |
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
