# Speed Modeling Contest - Software Design

Version 0.1 - 2026-11-04. Implements [REQUIREMENTS.md](REQUIREMENTS.md).

Decisions are marked **[Agreed]** (from the requirements interview),
**[Design]** (chosen here, open to review) or **[Open]** (needs a
decision before the milestone that depends on it; see section 17).

---

## 1. Scope

### In scope

- Station app: instructions, registration, timed modeling with in-app
  PDF drawings, one-shot submit, grading, result screen.
- Grading engine ported from `reference/GradingMacro_V7.bas`: mass and
  volume deviation plus the 3D shape overlay.
- Leaderboard: tiered, live, embedded in stations and runnable as a host.
- Result delivery in four modes: local (single PC), HTTP server, shared
  folder, USB.
- Admin panel, event preparation tool, CSV export.

### Out of scope for v1

- Sketch-quality checks (under-defined/Fix). The macro's code is kept
  for a later "coach" report but does not affect contest scores.
- A browser-based leaderboard (the host's JSON API makes this easy
  later).
- Assemblies and drawings as submissions (parts only).
- XLSX export (CSV opens directly in Excel).

---

## 2. Architecture

One portable executable, `SpeedModelingContest.exe`, runs in one of two
**roles**, set per PC in `station.json`:

| Role | Runs SolidWorks | Purpose |
|---|---|---|
| **Station** | yes | Participant flow and grading. Shows the leaderboard when idle and after each attempt. |
| **Host** | no | Collects every station's results (HTTP server, shared-folder scan, or USB import) and shows the leaderboard full-screen. |

A single-PC venue runs one Station with delivery mode `local`. No host is
needed.

```mermaid
flowchart LR
  subgraph Station["Station PC (role: station)"]
    UI[WPF UI<br/>state machine] --> SW[SolidWorks worker<br/>STA thread]
    SW <--> SLD[(SOLIDWORKS<br/>process)]
    UI --> Store[(Local store<br/>data/event)]
    Store --> Outbox[Outbox]
  end
  Outbox -- HTTP PUT --> Host
  Outbox -- copy --> Share[(Shared folder)]
  Outbox -- export --> USB[(USB stick)]
  Share --> Host
  USB --> Host
  subgraph Host["Host PC (role: host)"]
    Ingest[Ingest<br/>idempotent] --> HStore[(Host store)]
    HStore --> Board[Leaderboard view]
    HStore --> API[HTTP API]
  end
  API -- leaderboard / registry --> UI
```

### 2.1 Assemblies [Design]

| Project | Output | Contents | References SolidWorks? |
|---|---|---|---|
| `src/Smc.Core` | `Smc.Core.dll` | Domain model, event config, ranking, sealed-package crypto, local store, delivery transports, mini HTTP server/client, contact normalization | no - fully unit-testable |
| `src/Smc.SolidWorks` | `Smc.SolidWorks.dll` | Connection and launch, part session, grading engine (mass props + overlay), integrity scanner | yes |
| `src/Smc.App` | `SpeedModelingContest.exe` | WPF screens, station state machine, admin panel, event prep tool, `grade` CLI verb | yes (via Smc.SolidWorks) |
| `tests/Smc.Core.Tests` | - | Unit tests | no |
| `tests/Smc.Grading.Tests` | - | Integration tests against real SolidWorks and fixture parts | yes |

All target **.NET Framework 4.8**, x64. Third-party runtime DLLs:
`Newtonsoft.Json.dll` (MIT), `pdfium.dll` (BSD-3 / Apache-2.0; see
section 14), and the SolidWorks interop DLLs.

### 2.2 Threading model [Design]

SolidWorks is an out-of-process COM server. Every call blocks until
SolidWorks' UI thread is free, and grading takes 10-60 s. So:

- **UI thread**: the WPF dispatcher only. It never touches a SolidWorks object.
- **SolidWorks worker**: one dedicated STA thread running its own
  `Dispatcher` (message pump). It owns `ISldWorks` and every object
  derived from it, and receives SolidWorks COM events (part closed,
  save-as). The UI calls it through `ISwSession` methods that return
  `Task<T>`; each call is queued onto the worker's dispatcher.
- **Background tasks** (thread pool): delivery/sync, HTTP server, file
  watching. No SolidWorks access.
- **Clock**: a `Stopwatch` measures modeling time. Wall-clock UTC
  timestamps are recorded at every state change for crash recovery and
  audit. The display refreshes at 10 Hz.

---

## 3. Portable folder layout

```
SpeedModelingContest\
  SpeedModelingContest.exe            app (both roles)
  SpeedModelingContest.exe.config
  Smc.Core.dll  Smc.SolidWorks.dll  Newtonsoft.Json.dll
  SolidWorks.Interop.sldworks.dll     redistributable per SOLIDWORKS redist.txt
  SolidWorks.Interop.swconst.dll
  pdfium.dll                          PDF renderer (section 14)
  THIRD-PARTY-NOTICES.txt
  README.TXT                          default instructions (an event may override)
  station.json                        this PC's role and delivery settings
  events\
    <eventId>\                        produced by the Prepare Event tool
      event.json                      public settings
      event.sealed                    encrypted: key metrics, network key
      README.TXT                      optional event-specific instructions
      template.prtdot                 optional part template (units etc.)
      stage1.pdf.sealed               encrypted drawing
      stage1.key.sealed               encrypted key part
      stage2.pdf.sealed  stage2.key.sealed
  data\<eventId>\                     created at runtime (never in git)
    attempts\<attemptId>\             attempt.json, parts, overlay, images,
                                      process\*.jpg shots, process.mp4 (5.4)
    submissions\                      "<Name> - <Event> Part 1.SLDPRT" copies,
                                      "<Name> - <Event> process video.mp4"
    outbox\                           <attemptId>.smcpkg waiting for delivery;
                                      sent\ and rejected\ beside them (M4)
    usb\                              USB mode: the host's registry.json and
                                      leaderboard.json from the last sync
    registry.json                     host: contact hashes reserved (M4)
    incoming\                         host: packages being unpacked
  logs\
```

Nothing is written outside this folder except SolidWorks' own temp and
auto-recover files, and the delivery target (share/USB).

The submission file name `"<Name> - <Event> Part N.SLDPRT"` matches the
`First Last - file` pattern the v7 macro already parses, so a whole
event's submissions can also be batch-graded with the macro afterwards.

---

## 4. Event package and configuration

### 4.1 `event.json` (public) [Design]

```json
{
  "schema": 1,
  "eventId": "2026-11-expo",
  "name": "Expo Speed Modeling Challenge",
  "stages": [
    { "title": "Part 1", "drawing": "stage1.pdf.sealed", "key": "stage1.key.sealed",
      "materialHint": "6061 Alloy" },
    { "title": "Part 2 - change", "drawing": "stage2.pdf.sealed", "key": "stage2.key.sealed",
      "brainstormSec": null }
  ],
  "timeLimitSec": 1800,
  "timeWarningsSec": [300, 60],
  "brainstormSec": 120,
  "recordProcess": true,
  "tiers": { "t1ErrPct": 0.01, "t1OverlapPct": 99.5, "t2ErrPct": 1.0, "t2OverlapPct": 97.0 },
  "template": "template.prtdot",
  "revealMassOnResult": false,
  "consentText": null,
  "integrity": {
    "forbiddenFeatureTypes": ["BaseBody", "Stock", "Imported"],
    "minPlausibleSeconds": 120
  },
  "adminPasswordCheck": "<PBKDF2 verifier>",
  "kdfSalt": "<base64>",
  "kdfIterations": 200000
}
```

- One stage gives a single-part event; two stages give the Part 1 + Part 2
  format. **[Agreed]** configurable per event.
- Tier thresholds are per event, defaulting to 0.01 % / 1 %. **[Agreed]**
- `brainstormSec` **[Agreed 2026-11-04]**: seconds to study the drawing
  before SolidWorks opens (Model Mania: 120; 0 = none). It applies to the
  first part. A stage's own `brainstormSec` overrides it: null means
  none for later parts, and 0 switches it off. It is not counted in the
  time (section 5.1).
- `recordProcess` **[Agreed 2026-11-04]**: default true. Silently
  screenshot SolidWorks after each finished sketch and feature, then make
  a process video (section 5.4).
- `revealMassOnResult: false` **[Design]**: the result screen shows error %
  but never absolute masses. Showing the participant's mass alongside
  their error % would let anyone work out the answer mass and pass it to
  people waiting in line.

### 4.2 `event.sealed` and sealed assets [Done in M3]

Drawings, key parts and key metrics are encrypted, so a participant
can't preview the drawing or open the key from the folder.

- Algorithm: AES-256-CBC + HMAC-SHA256 (encrypt-then-MAC). The key comes
  from the admin password via PBKDF2-SHA256 (`Rfc2898DeriveBytes`).
  Everything is built into .NET 4.8.
  - PBKDF2 (200,000 iterations, about 0.4 s) gives a master key. HMAC of
    the master key with fixed labels gives the encryption key, the MAC
    key and `adminPasswordCheck`, so the check reveals neither key.
  - A sealed file is `"SMCSEAL1"`, the IV, the ciphertext and the tag.
  - The tag also covers a label naming the blob (`<eventId>/key/2`).
    Swapping Part 1's and Part 2's files, or a file from another event,
    is detected.
- `event.sealed` holds:
  - the key metrics per stage (`massG`, `volMM3`, `material`, radii of
    gyration);
  - the `networkKey` used to sign HTTP requests;
  - a sealed copy of the rules from `event.json`;
  - the SHA-256 of the part template;
  - when the event was prepared, and with which app and SolidWorks
    versions.
- At event start the admin unlocks each station once with the password.
  The derived key stays in process memory only.
- **No password at start** [Built 2026-11-11, Alex's choice]: Prepare Event
  writes `event.unlock` into the event folder by default. It holds the
  encryption and MAC keys (not the password, the master key or anything
  that passes `adminPasswordCheck`), so the station and host open the event
  by themselves, and every copy of the folder does too. Staff actions
  (admin panel, quit, abort, diagnostics, recovery) still ask for the
  password: `CheckPassword` derives from the password only.
  - Trade-off, agreed: File > Open still can't show the drawings or keys,
    but anyone with the folder and programming skill could decrypt them
    (and sealed-at-rest attempt files) with the unlock file.
  - The unlock file names its event; one from another preparation of the
    same event ID doesn't open it (checked against `event.sealed` first),
    and the password screen appears. Tampering is still caught.
  - Prepare Event's "Ask for the password when a station starts" (CLI
    `--ask-password`) writes no file. The admin panel's Network and
    settings tab turns it on or off for a folder (and the copies made
    from it afterwards), which also opens events sealed before this.
  - Unlocking opens every sealed file, so a damaged or swapped file is
    found before anyone competes.
  - It also compares `event.json` with the sealed copy of the rules: an
    edited time limit or tier limit is refused, and the message names
    the setting. Settings that a newer app version added after the event
    was sealed are ignored, so an app update doesn't break a sealed event.
  - A changed template is refused too: a template holding a model would
    be a head start.
  - Once loaded, each key is measured again and compared with the
    prepared metrics. A difference over 0.001% is logged (it would mean
    SolidWorks versions compute differently).
- **Drawings** are decrypted to memory and rendered from an in-memory
  stream, so no plaintext ever touches disk. The process video gets the
  same bytes.
- **Key parts** are decrypted to a temp file just long enough to load
  their bodies into SolidWorks memory (`Body2.Copy`, as the macro's
  `LoadGeom` does). The file is deleted immediately and the temporary
  bodies are held for the whole session. If SolidWorks restarts, they are
  reloaded the same way.
  - The files go in `%TEMP%\smc-keys-<random>\<random>.SLDPRT`, with
    random names because SolidWorks shows a file name as the document
    title.
  - Their folder is swept at the next start if a crash left it.
  - SolidWorks makes the folder of each document it opens its working
    directory, which locks the folder. The app puts the working
    directory back afterwards (section 8).
- A plain event (drawings and keys as ordinary files, as M2 used and
  `make-sample-event` makes) still runs, without a password, for
  development and rehearsals. The station logs that it isn't sealed.

### 4.3 `station.json` [Design]

```json
{
  "Role": "station",
  "StationId": "",
  "StationIdPc": "",
  "Event": "events\\2026-11-expo",
  "DrawingWidthPct": 40,
  "Delivery": { "Mode": "server", "ServerUrl": "",
                "SharedFolder": "", "UsbFolderName": "SMC", "UsbPath": "" },
  "Host": { "HttpPort": 8765, "ListenAddress": "" }
}
```

`StationId` blank means this PC's name, and `ServerUrl` blank in server
mode means "find the host on the network", so one folder runs on every PC
(section 11.1, "One folder for every PC").

`Delivery.Mode` is one of `local | server | sharedFolder | usb` (default
`local`; a station.json from before M4 loads as `local`). `Role: host`
makes the PC the host (section 10). `UsbPath` replaces looking for a
removable drive (tests). The admin panel (M5) will edit these settings.

### 4.4 Instructions

`README.TXT` is loaded from the event folder if present, otherwise from
the app folder, and shown as plain text in a scrollable panel. **[Agreed]**

---

## 5. Station: participant flow

```mermaid
stateDiagram-v2
  [*] --> Idle
  Idle --> Instructions: Start a new entry
  Instructions --> Registration: Continue
  Registration --> Ready: valid and not a duplicate
  Registration --> Idle: Cancel or timeout
  Ready --> Brainstorm: Start, with brainstormSec > 0 (new part created, SolidWorks minimized, drawing shown)
  Brainstorm --> Modeling: countdown ends, "Start modeling now", or any use of SolidWorks
  Ready --> Modeling: Start, no brainstorm (new part created, drawing shown, clock starts)
  Modeling --> Grading: Submit (confirmed) or time limit reached
  Grading --> Modeling: Part 1 passed (T1/T2) and a stage remains, clock resumes
  Grading --> Result: final stage graded, or Part 1 in Tier 3, or time over
  Result --> Leaderboard: Done (or 60 s)
  Leaderboard --> Idle: after 20 s, own row highlighted
  Modeling --> Recovery: SolidWorks or app crashed
  Recovery --> Modeling: admin resumes
  Recovery --> Result: admin ends attempt
```

| Screen | Content |
|---|---|
| **Idle** | Live leaderboard with a large "Start a new entry" button. **[Agreed]** |
| **Instructions** | `README.TXT`. |
| **Registration** | Name, Email *or* Cell, Company (all required), plus the consent checkbox if `consentText` is set. Duplicate contact is blocked with "already competed - ask staff". **[Agreed]** |
| **Ready** | Rules summary: number of stages, time limit, "apply the material named on the drawing", "one submit only". Big **Start**. SolidWorks is checked and the event unlocked before this screen can show. |
| **Brainstorm** | The same panel full screen with SolidWorks minimized: the drawing, an amber "Brainstorm" chip, the countdown in place of the clock, and **Start modeling now** in place of Submit. The viewer is kept, so zoom and pan carry over into modeling. |
| **Modeling** | PDF viewer (pages, zoom, pan), large clock, countdown if limited, stage indicator, **Submit** button with a confirmation dialog. |
| **Grading** | Progress steps: Saving, Measuring, Comparing shape. The clock is stopped. |
| **Result** | Tier badge, time, error %, shape overlap %, the overlay image (key green / yours orange, the macro's colours), rank: "#4 overall - #2 in Tier 1". **[Agreed]** |

### 5.1 Clock rules [Design]

- The clock starts when the new part is open **and** the drawing is
  rendered. That moment is when the participant first sees the drawing.
- **Brainstorm** (when configured): the part is created first, then
  SolidWorks is minimized and the drawing fills the screen; the clock
  is not running. The clock starts, and SolidWorks is docked beside the
  panel, at the first of the following:
  - the countdown ends;
  - the participant presses "Start modeling now";
  - the participant uses SolidWorks. **[Agreed]** The clock must be
    running from their first action in SolidWorks, such as creating
    their first sketch.

  Use of SolidWorks is detected two ways:
  - the station checks its window every 100 ms, and the window brought
    back from minimized counts as use;
  - every 0.5 s the worker checks the part: an open sketch, a change in
    feature count, the part becoming dirty, another document made
    active, or the part closed.

  An early start is noticed within about half a second, and the
  participant sees "You started in SolidWorks, so your clock is
  running." Each stage records `brainstormMs` and `brainstormEndedBy`
  (`time`, `participant` or `solidworks`).
- Submit stops the clock at the click. Saving and grading are not
  counted.
- Two-stage events: the clock pauses while Part 1 is graded and resumes
  when the Part 2 drawing appears. Total time is the sum of the stage
  modeling times.
- Time limit: warnings at `timeWarningsSec`. At zero the current stage is
  auto-submitted as-is, with no confirmation. **[Agreed]** The limit
  covers the total across stages. **[Agreed]**

### 5.2 Window layout [Design]

The modeling screen follows the pattern participants know from the
SOLIDWORKS certification exam client (Tangix TesterPRO). A narrow
panel runs beside SolidWorks with the task and drawing on the left and
SolidWorks on the right. A header strip always shows who is competing,
the stage and the clock, and finishing takes one deliberate,
confirmed click. The app borrows those working patterns, not that
product's branding or look.

- `split` (single monitor): the app fills the left 40 %, and SolidWorks'
  main frame is moved into the remaining 60 % with Win32 `SetWindowPos`
  on `ISldWorks.Frame().GetHWnd()`. The clock and Submit button are
  never covered. A maximized frame won't move, and restoring a frame
  that was minimized for the brainstorm brings back the state it had
  before (maximized, if staff left it so). The app therefore restores
  until the frame is neither minimized nor maximized, then moves it
  (found end to end on 2026-11-05, see 16.3).
- `dual`: the app goes full-screen on monitor 2 and SolidWorks is
  maximized on monitor 1.

**Look [Agreed 2026-11-04]:** the Marconnet Technologies, LLC standard
colour scheme and design aesthetics, with consistent branding and
**PANTONE 200 U as the primary spot colour**. Until the style guide is
supplied, `Station/Theme.xaml` holds an interim theme:
- `BrandColor` is Pantone 200's published screen value, #BA0C2F. It is
  the one value to replace with the guide's screen value for 200 U.
- The brand colour is used for primary actions, the stage chip, the
  leaderboard highlight tint and a 6 px rule across the top of every
  screen.
- Neutral charcoal header, light grey page.
- Red is reserved for the brand, so the tiers are green (1), amber (2)
  and slate (3).
- Fonts and logo wait for the guide.

### 5.3 Submit sequence

```mermaid
sequenceDiagram
  participant P as Participant
  participant UI as App UI
  participant W as SW worker
  participant S as SOLIDWORKS
  P->>UI: Submit + confirm
  UI->>UI: stop clock (t = elapsed)
  UI->>W: SubmitStage(attempt, stage)
  W->>S: exit open sketch / cancel PropertyManager
  W->>S: ForceRebuild3, Save3 (attempt file)
  W->>S: read mass props, material, feature tree
  W->>S: overlay vs key bodies (temp bodies)
  W-->>UI: StageResult
  UI->>UI: evaluate tier, persist attempt.json
  alt Part 1 passed and Part 2 exists
    UI->>W: SaveAs copy for Part 1, keep modeling same doc
    UI->>UI: show Part 2 drawing, resume clock
  else final
    UI->>UI: finalize attempt, enqueue in outbox, show Result
  end
```

Open sketches and PropertyManager pages are closed before saving, so a
half-finished command can't block the save. The participant is told
this on the Ready screen. The exact API calls are a Milestone 2 spike
(section 16).

### 5.4 Process shots and video [Agreed 2026-11-04; shot timing agreed 2026-11-05]

The station silently screenshots SolidWorks as the participant builds the
part, and once more at Submit:
- each **sketch as it was just before it was exited**, with its
  dimensions showing;
- each **feature's PropertyManager just before OK**, showing its settings
  and preview (kind `settings`, labelled "Boss-Extrude1 (settings)");
- each **feature immediately after it was applied**.

After the attempt the station turns the shots into a short video of how
the part was built. Nothing is shown or played to the participant while
they model. The event's `recordProcess` (default true) turns this off.

**Held frames.** The station can't know the instant before the
participant exits a sketch or clicks OK. So while a sketch or a
PropertyManager is open, it keeps the newest frame of the screen in
memory and replaces it at every poll. It saves that frame once the
sketch is no longer open, or once the new feature appears.
- **What is open:** each poll also reads the open sketch
  (`GetActiveSketch2`) and the open PropertyManager's title
  (`ISldWorks.GetRunningCommandInfo`). Both are read-only, so the dialog
  is never touched.
- **Poll rate:** while either is open, polling runs every 250 ms instead
  of 500 ms. The frame kept is therefore at most about a quarter second
  older than the exit or the OK. A dimension added in that last moment
  can be missing.
- **Sketch closed between polls:** with no frame of it held, the sketch
  is shot just after it was exited, as before.
- **Dialog cancelled:** a PropertyManager that closes without making a
  feature (Cancel, or a dialog that isn't a feature) has its frame
  dropped after two polls.
- **Submit:** a sketch still open at Submit keeps its last frame.
- **Locked screen:** held frames come from the screen only; SolidWorks
  isn't asked to render while a command is open. When the screen can't
  be read, the shots after the fact (`view`) remain.
- **Rules:** the decisions per poll are a pure function
  (`ProcessShotRules.Plan` in `Smc.Core`) with unit tests for each case:
  sketch exit, a sketch closed between polls, a sketch straight into a
  feature, a cancelled dialog, a feature seen one poll late, a pinned
  dialog, and switching sketches.

**Detecting a finished step.** While the clock runs, the station asks
SolidWorks every 500 ms (`SwSession.PollModelChangeAsync`) for:
- the open sketch (`GetActiveSketch2`), and
- the feature count including sub-features
  (`FeatureManager.GetFeatureCount(false)`).

When nothing changed, that is a handful of quick calls. The feature list
is only read when the count changes, and new features are found by
`Feature.GetID()` against those already seen. The baseline is taken
when each part starts, so Part 1's features don't count again in Part 2.
- A sketch counts when it is **closed**: the open sketch at the last poll
  is no longer open, or a new sketch appeared and was closed between
  polls. Its shot is the held frame from while it was open (above).
- Any other new feature counts at once: its settings frame, then a shot
  of the result. Sketches absorbed into it between polls get no shot of
  their own, so the shot is labelled with the feature ("Boss-Extrude1").
- Tree folders, lights, the origin and the like are ignored.
- Edits to existing features and deletions take no shot; Submit's shot
  shows the final state.

**Taking the shot.** The station copies the SolidWorks window's pixels
from the screen (`Graphics.CopyFromScreen` over the window's DWM frame
bounds). Nothing is sent to SolidWorks, so neither it nor the
participant can tell. The shot shows the feature tree and the model as
the participant saw them.
- If the screen can't be read (a locked PC, or a black image), SolidWorks
  renders the graphics area instead (`ModelDoc2.SaveBMP` at the view's
  own size). The record notes the source: `screen` or `view`.
- Shots are JPEG (quality 85), `process\0001-feature.jpg` in the attempt
  folder, at most 300 per part.
- Each shot is listed in its stage's record: contest clock, kind, label,
  file and source.
- A failed shot is logged once and never stops the contest.

**The video.** When the attempt finishes, `ProcessVideo` builds
`process.mp4` in the background on a below-normal-priority thread, after
the result is shown.
- **Sequence:**
  - A title card (event, name, date).
  - Each part's drawing (2.5 s).
  - That part's shots. Each is captioned with the feature and the contest
    clock and shown for 0.3-0.9 s, so the shots share about 40 s.
  - The finished model held a little longer.
  - An end card with the result headline, tier colour and time.
- **Format:** 15 fps with short cross-fades.
- **Size:** 720 px of picture over a 64 px caption bar with the brand
  rule. The width follows the shots (the docked SolidWorks window is about
  square), from 720 to 1280 px.
- **Colours:** read from `Station/Theme.xaml`, so the video follows the
  branding.
- **Encoder:** Windows' own Media Foundation H.264 encoder (`Mp4Writer`),
  so nothing is shipped or licensed.
- **Copy:** the file is also copied to `submissions` as
  "<Name> - <Event> process video.mp4".
- **Rebuild:** `SpeedModelingContest.exe make-video <attemptFolder>`
  rebuilds a video, for example after changing the theme.

### 5.5 A participant's own SolidWorks settings, and add-ins [Built 2026-11-12, version 0.5.0]

Agreed with Alex on 2026-11-12. This is the one place the app changes
SolidWorks' settings; everything is saved first and put back exactly.

**The offer.** After a participant registers (and accepts the consent
text) and before the Ready screen, so before any drawing or clock:
"Your SolidWorks settings", optional. They may

- **load a settings file**: a `.sldreg` saved with SolidWorks' Copy
  Settings Wizard. SolidWorks restarts with it (a minute or two);
- **set up by hand** for `settingsSetupSec` (default 180 s; 0 turns it
  off): SolidWorks opens beside a countdown with an empty part, because
  Tools > Customize needs a document. The part is closed unsaved when
  they press "I'm done" or time runs out. If any other file is open
  then, the attempt doesn't start until they close it;
- or both (file first), or neither.

None of it is on the clock. `PersonalSettings: false` in `event.json`
removes the offer. `PersonalSettings`, `SettingsSetupSec` and
`ContestAddIns` change no score, so the tamper check on a sealed exam's
`event.json` leaves them out and staff may edit them
(`EventConfig.StationOptions`; review 2026-12-10). It is only offered when the station started
SolidWorks itself: it must restart it, and it never closes a SolidWorks
someone else opened. What they used is noted on the attempt's record.

**A participant's file is a stranger's file** (`SldRegFile`, unit
tested). It is parsed by the app and never handed to Windows' registry
tools. Only values under
`HKCU\Software\SolidWorks\SOLIDWORKS <year>\<sub-key>` are kept, and
they are written to this PC's version (a file from an older version
loads; from a newer one is refused). Left out: file locations
(`Document Templates`, `ExtReferences`), recent and pinned files,
macros, security, licences, add-in start-up, search and the add-in
products' own keys, "delete" lines, and anything outside SolidWorks' key.

**Putting the station's settings back** (`SwSettings`, `data\sw-settings`).
When the station has started SolidWorks, and before anyone sits down,
`reg export` saves the station's `SOLIDWORKS <year>` key. SolidWorks
reads its settings when it starts and writes them when it closes, so
the save is taken while the station's SolidWorks runs untouched. A
marker file is written when a participant gets SolidWorks: at the start
of every attempt (they can change options while modeling), and, marked
"own", when they load a file or start the hands-on time (review
2026-12-10: the save used to be taken only then, so an earlier person's
changes could be saved as the station's). The restore is: close
SolidWorks, delete the key, import the saved file, start SolidWorks,
reload the keys. After someone's own settings it runs when the station
next returns to the idle screen (after the result, an abort or a
cancel), with "Getting the station ready" on screen; nothing else can
take that screen over until it has worked. After a crash the marker
makes the next start do it; if an attempt was interrupted, that person
keeps their settings until it ends. At quit it is done once SolidWorks
has closed, whenever a participant had SolidWorks, so the PC is left as
it was. Not done: restarting SolidWorks after every attempt, so what
someone changes while modeling without their own settings is still
there for the next person until one of those restores (Alex,
2026-12-10: keep it so).

**Factory settings** (`FactorySettings`, default true; asked by Alex
2026-12-10, replacing "put back exactly what the PC had" as the
station's own settings). Everyone starts from the same SolidWorks on
every PC. Before the station first starts SolidWorks it finds the
version that will start (the program registered for
`SldWorks.Application`), copies this PC's `SOLIDWORKS <year>` key to
`station-settings.reg` with a `pc-settings-saved.txt` marker, and
empties the key, so SolidWorks builds its defaults. Since then all of
`SwSettings`' files are in `data\sw-settings\<PC>.<Windows user>`: the
app folder is portable, and a waiting copy carried to another PC (a
copied folder, a stick) would otherwise pass for that PC's own, whose
settings would then be emptied without a copy. Older files found in
`data\sw-settings` itself are moved there once. Kept in
the key: `Security`, which holds the licence agreement the PC's user
accepted (without it SolidWorks asks again and can't start unattended).
The restore before the next person empties the key again instead of
importing the saved file. When the station closes, and SolidWorks has
closed, the key is emptied once more and a question asks whether to put
this PC's own settings back: Yes imports the copy; No leaves factory
settings and keeps the copy, and the question comes again at the next
close. While a copy waits it is never overwritten, a start for another
SolidWorks version puts it back first, and a restart the app does itself
(settings, another exam) doesn't ask. A Windows user who never ran
SolidWorks has nothing to copy and isn't asked. With `FactorySettings`
false the paragraph above applies unchanged.

Rule: the key is never emptied without a copy of what it held. If the
first copy fails, the station doesn't start. While a copy waits (staff
answered No, or the station didn't close cleanly), each later start
also exports what the key holds then to `settings-at-last-start.reg`
before emptying it, so settings made on top of factory settings in
between aren't lost either; only the first copy is offered back. A
failed restore after Yes is shown to staff, not only logged, and the
copy stays. If SolidWorks is still running when the station closes,
nothing is changed and staff are told to close it and close the station
once more. Leftovers from a run without factory settings (an earlier
version, or the option off) are handled first: a participant's settings
give way to the saved ones before the copy is made, and an interrupted
attempt that is resumed keeps the saved ones as the copy to offer.

Checked on the real registry, 2026-12-10, SOLIDWORKS 2026 SP3.2
Education, one PC (test host and station on 127.0.0.1, run from a
normal PowerShell). SolidWorks started unattended from the emptied key
in about 7 s, three times, with no licence question and no dialog in
the way; attempts started (the installed Part.prtdot, as the PC's own
Default Part template was). The copy was line for line the real key;
after No the key held only `Security` and the add-in choices were back;
a second start kept the waiting copy; the app's own restart asked
nothing; after Yes the key and the add-in choices were byte for byte
what they were before. Seen on factory settings: this edition starts in
its Simplified Interface, which the PC's own settings had switched off
(`General\Use Simplified Interface` = 0). Alex decided the same day:
the station switches it off. `ResetToFactory(forContest: true)` writes
that one value after emptying the key, before the station starts
SolidWorks and before the next person; the reset at close writes
nothing, so a PC left on factory settings (No) has SolidWorks' own
defaults only. It is the single value set on top of factory settings;
another needs Alex's decision.
Not checked: other SolidWorks versions and editions, a PC whose Windows
user never ran SolidWorks, messages dismissed for good coming back.
Checks started from the Claude desktop app's own tools can't show any of
this: registry writes from their processes land in a private copy, while
the SolidWorks they start reads the real registry.

**Add-ins.** With `contestAddIns` (default true), before the station
starts SolidWorks it saves `HKCU\Software\SolidWorks\AddInsStartup` and
sets every add-in known to SolidWorks (machine list and user list) not
to load, except any whose title contains "3Dconnexion" (space mouse),
which is left as it is. The saved state is put back when the station
quits with SolidWorks closed, also when it was saved by an earlier run
that didn't close cleanly. If SolidWorks is already running when the
station starts, neither add-ins nor the offer apply, and the log says so.

Verified 2026-11-12 on the dev PC (SOLIDWORKS 2026): see 16.3.

---

## 6. SolidWorks integration

### 6.1 Connecting [Design]

1. `Marshal.GetActiveObject("SldWorks.Application")` attaches to a
   running instance.
2. If none is running, the app starts SolidWorks itself
   (`Activator.CreateInstance` of that ProgID, then `Visible = true`), so
   both run at the same privilege level. This avoids the known failure
   when one runs as admin and the other doesn't.
3. If attaching fails while `SLDWORKS.exe` is running, the station shows:
   "Close SolidWorks and let the contest app start it."
4. Version: `RevisionNumber()` returns e.g. `"34.3.2"`, so the year is
   major + 1992. The minimum is **SOLIDWORKS 2022** (major 30)
   **[Agreed]**. Stations below it refuse to start an attempt, and the
   grader refuses to run.

### 6.2 Version tolerance [Agreed: versions vary]

- Build against the 2026 interop with *Embed Interop Types = false*, and
  ship the interop DLLs.
- The first plan was to call early-bound only members documented as
  available in SW 2018 or earlier, and to late-bind anything newer through
  `dynamic`. **The code doesn't do that.** Calls such as `OpenDoc7`,
  `GetRunningCommandInfo`, `GetVisibleBox`, `GetRecentFiles` and
  `SetCurrentWorkingDirectory` are early-bound against the 2026 interop, with
  try/catch or a fallback where a station can carry on without them.
- Nothing has been run on a version older than 2026 yet, so 2022-2025 are
  **unverified**. `check-solidworks` (M6) is the test: it tries the calls a
  station relies on, then builds and grades the regression parts. Run it on
  every SolidWorks version in use before an event. A failure there means
  fixing the code for that version, or raising the minimum.

### 6.3 Part session lifecycle

| Step | Action |
|---|---|
| Ready | Close the previous attempt's part, and only that: other open documents are never closed, so no one's unsaved work is discarded (changed in M2). Confirm the key bodies are loaded. |
| Start | `NewDocument(template)`. Write custom property `SMC_AttemptId`, then `SaveAs3` straight to `attempts\<id>\work.SLDPRT`, so the part has a real path and SolidWorks auto-recover covers it. Record the template's feature names. |
| Modeling | Subscribe to the part's `DestroyNotify2`. If the participant closes it, reopen it from disk at once and show a banner. |
| Submit | As section 5.3. The app grades **the document object it created**, whichever window is active. |
| After | Close the document without prompting. Copy it to `submissions\` with the participant's name. |

### 6.4 Key bodies

Loaded once per session per stage: decrypt, open read-only and
invisible, copy bodies, close, delete the temp file, then `UnionAll`
and `GeomOf` (macro lines 1739-1868). The station self-tests when the
event is unlocked by grading each key against itself, which must come
out Tier 1 with 100 % overlap.

---

## 7. Grading engine

Ported from v7 into `Smc.SolidWorks/Grading`. Each macro routine maps to
one C# class.

| Macro | C# | Notes |
|---|---|---|
| `ReadPart` (mass block) | `MassReader` | `CreateMassProperty`, `UseSystemUnits = true`, so the document's units don't matter |
| `LoadGeom`, `UnionAll`, `GeomOf` | `GeometryLoader` | body copies, fuse, combined volume / COM / second moments at density 1 |
| `BuildCandidates`, `RankCandidates`, `TensorDist`, `ExtentDist` | `OrientationSearch` | 24 square turns plus 45° variants, ranked by inertia and bounding-box agreement |
| `Anchor`, `Reach`, fine search in `OverlayOne` | `PlacementSearch` | origin / COM / box-end anchors per axis, then a shrinking-step slide |
| `BoolOp`, `IntersectAll`, `SubtractAll`, `NudgeXform`, `DropSlivers` | `BodyBooleans` | keeps the 1 µm nudge retry for coincident-face error 547 |
| `MakeOverlayPart` | `OverlayPartWriter` | saves `stageN_overlay.SLDPRT` and a PNG for the result screen |
| `ScaleFactor` | `UnitsSlipDetector` | adds a "~25.4x - units?" note to the result |

The macro's VBA-specific workarounds (`SafeSqr`, non-short-circuit
guards) aren't needed in C#. Its retry-once-on-failure behaviour is
kept.

### 7.1 Metrics per stage

```
dm = |m - m_key| / m_key * 100        mass deviation %
dv = |v - v_key| / v_key * 100        volume deviation %
E  = max(dm, dv)                      error            [Agreed]
O  = 100 * V_common / (V_common + V_missing + V_extra)   shape overlap %
A  = max(dm, dv, 100 - O)             Tier 3 accuracy score  [Agreed default]
```

Fast path: if the "as modeled" placement already gives O ≥ 99.99 %, the
search is skipped, so a correct part modeled in the key's orientation
grades in a few seconds.

### 7.2 Stage tier

```
if   E <= t1ErrPct and O >= t1OverlapPct  -> Tier 1
elif E <= t2ErrPct and O >= t2OverlapPct  -> Tier 2
else                                      -> Tier 3
```

If the overlay fails twice (rare), O is unknown. The stage is
provisionally tiered on E alone and marked **Needs review** for the
admin. **[Design]**

### 7.3 Attempt result

| Event | Final tier | Time | Tier 3 score |
|---|---|---|---|
| Single stage | stage 1 tier | t1 | A1 |
| Two stages, Part 1 in Tier 3 | Tier 3, attempt ends **[Agreed]** | t1 | A1 |
| Two stages, Part 1 passed | Part 2 tier **[Agreed]** | t1 + t2 | A2 |
| Two stages, time ran out after Part 1 passed | Tier 3 | t1 + t2 | 100 (Part 2 not submitted) |

### 7.4 Ranking (pure function in `Smc.Core`)

Sort ascending by:

1. tier (1, 2, 3)
2. Tiers 1-2: total time
3. Tier 3: **stages passed, descending** **[Agreed]**, then A, then time
4. final tie-break: earlier final-submit timestamp

Attempts that are voided, DQ'd for integrity, aborted or still pending
are not ranked. The ranking is recomputed from all attempt records on
every change; hundreds of rows take microseconds.

---

## 8. Integrity checks [Agreed: three checks]

| Check | How | Severity [Design] |
|---|---|---|
| **Must be the app's part** | The app grades only the `ModelDoc2` it created, and `SMC_AttemptId` must equal the attempt ID. | Hard |
| **No imported geometry** | Walk the feature tree (recursively, as the macro does). Any type in `forbiddenFeatureTypes` (`Imported`, `BaseBody`, `Stock` = Insert Part / derived part), or any entry from `Extension.ListExternalFileReferences`. | Hard |
| **Feature-tree record** | Stored per stage: name, `GetTypeName2`, `DateCreated` for every non-template feature, plus totals. Soft flags: a feature created before the attempt started; total time below `minPlausibleSeconds`. | Soft |
| **Other documents opened** (added in M3) | While the clock runs, the station polls SolidWorks' open documents every 0.5 s. Any saved document that wasn't open when the part started is recorded once. Anything from the contest's own folders is hard: another entrant's part or overlay, a key, a decrypted key. | Hard for contest files, soft for anything else |

- **Hard**: the attempt status becomes `DQ-Integrity`, which hides it
  from the leaderboard until an admin reinstates or confirms it. The
  participant sees "Submitted - under review". **[Agreed]**
- **Soft**: the attempt is ranked normally, with a flag shown in the
  admin list.
- `DateCreated` is a string. It is parsed with the station's culture and
  compared to the attempt's start time on the same PC, so time zones
  don't matter.
- The feature type list is configurable because type names vary between
  versions. **M1 probe on 2026 SP3.2:**
  - An imported Parasolid body, and a body added through the API, both
    show as `BaseBody` (feature name `Imported1`), not `Imported`.
  - Insert > Part shows as `Stock` and also lists the source file as an
    external reference, so it trips two checks.
  - The default list is now `BaseBody`, `Stock`, `Imported`.
  - `DateCreated` comes back in the PC's locale format (e.g.
    `11/4/2026 4:22:31 PM`), so M3 parses it with the current culture.
  - Pasted sketches are not yet probed.
- Copy-pasted features can't be detected reliably. The feature record
  and timestamps are the admin's evidence.

**M3 additions.**
- **`DateCreated` soft check.** A feature dated more than 60 s before the
  attempt started is flagged, e.g. a part built beforehand and given the
  attempt's ID.
  - Template features are excluded: their names are recorded when the
    part is created, and each is marked `template` in the record. So are
    tree items such as the material, folders and lights; the material
    item keeps the template's date after it is renamed.
  - Dates that can't be parsed are logged, not flagged.
- **Template guard.** Start refuses a template that already holds a
  body.
- **Recent Documents hygiene.** SolidWorks puts every document opened with
  `OpenDoc6`, or saved with a plain `SaveAs`, on its Recent Documents
  list. The M2 runs filled the dev PC's list with keys, overlay parts
  (which hold the key's bodies) and other entrants' parts, two clicks
  away for the next participant. The `probe-recent` verb measured it:

  | Call | On the Recent list? |
  |---|---|
  | `NewDocument` + `SaveAs` | yes |
  | `SaveAs` with `swSaveAsOptions_Copy` | no |
  | `OpenDoc7` with `AddToRecentDocumentList = DontAdd` | no |
  | `Save3` of an open document | no |
  | `OpenDoc6` (even read-only) | yes |

  So the app opens every part with `OpenDoc7` and "don't add", and saves
  new parts as copies:
  - The attempt part is created, saved as a copy and reopened.
  - The overlay part is saved as a copy.
  - The end-to-end test checks the list before and after a run.
- **Working directory.** Opening a document makes its folder SolidWorks'
  working directory. That locks the folder, and the File > Open dialog can
  start there. The app restores the working directory it found after
  every open: keys, the attempt part, a reopen, and grading. If that
  directory was itself a contest folder, the user's Documents is used.
- **The gap, closed in M5 for sealed events** (agreed 2026-11-05).
  SolidWorks still adds each opened document's folder to its Recent
  Folders list (`OpenDoc7` has no flag for that), but those folders no
  longer lead anywhere useful:
  - The live part sits in `%TEMP%\smc-live-<random>\` and is removed when
    the attempt ends.
  - Each part's copy and overlay part are sealed right after that part is
    graded, and the overlay picture, shots and video after the video is
    made: `<file>.sealed`, bound to the attempt and file name (`AtRest`).
    So during Part 2 only Part 1's overlay picture, a picture of a part
    already solved, is unsealed.
  - No plain `submissions\` copies are made during a sealed event; staff
    use Export submissions afterwards.

  A plain (rehearsal) event keeps ordinary files and `submissions\`.

---

## 9. Data model

```jsonc
// data/<event>/attempts/<attemptId>/attempt.json
{
  "schema": 1,
  "attemptId": "6f1c...",             // GUID, the idempotency key everywhere
  "eventId": "2026-11-expo",
  "stationId": "S1",
  "entrant": { "name": "Jane Doe", "contact": "jane@example.com",
               "contactKey": "email:jane@example.com", "company": "Acme",
               "consent": true },
  "status": "Graded",                 // Registered|InProgress|Graded|NeedsReview|DQ-Integrity|Voided|Aborted
  "startedUtc": "2026-11-20T15:02:11.204Z",
  "stages": [
    { "index": 1, "elapsedMs": 612400, "autoSubmitted": false,
      "submittedUtc": "...", "massG": 141.2231, "volMM3": 52304.9,
      "material": "6061 Alloy", "massDevPct": 0.004, "volDevPct": 0.004,
      "errorPct": 0.004, "overlapPct": 99.98, "missingMM3": 2.1, "extraMM3": 0.4,
      "alignment": "as modeled", "tier": 1,
      "integrity": { "hard": [], "soft": [] },
      "features": [ { "name": "Boss-Extrude1", "type": "Extrusion", "created": "..." } ],
      "files": { "part": "stage1.SLDPRT", "overlay": "stage1_overlay.SLDPRT",
                 "image": "stage1_overlay.png" },
      "grader": { "app": "1.0.0", "swRevision": "34.3.2" } }
  ],
  "final": { "tier": 1, "totalMs": 1201800, "tier3Score": null, "stagesPassed": 2 },
  "admin": { "notes": "", "history": [] }
}
```

- **Contact key** [Design]: an email is trimmed and lower-cased. A phone
  number is reduced to digits, and an 11-digit number starting with 1
  drops the 1. The key is prefixed `email:` or `phone:`.
- Stations and the host both keep the full record. The public
  leaderboard row carries only rank, name, company, tier, time and
  error %. **[Agreed]**
- `attempt.json` is rewritten atomically (temp file + `File.Replace`) at
  every state change. This is the crash-recovery source.

---

## 10. Result delivery (store and forward) [Design]

Every station records locally first and delivers afterwards. Delivery is
**idempotent by `attemptId`**: sending the same package twice changes
nothing. The four modes are just different transports.

1. On finalize, `data/<event>/attempts/<id>/` is zipped
   (`System.IO.Compression`) into `outbox/<id>.zip`: `attempt.json`,
   the stage parts, overlay parts and images.
2. A background `DeliveryService` tries the configured transport, with
   exponential backoff up to 60 s. A failure never blocks the next
   participant.
3. The host ingests a zip into `data/<event>/attempts/<id>/`, unless
   that ID already exists with the same content hash, and recomputes the
   ranking.

| Mode | Deliver | Duplicate check at registration | Station's idle leaderboard |
|---|---|---|---|
| `local` | ingest into the station's own store | local `registry.json` | own store |
| `server` | `PUT /api/v1/attempts/{id}` | `POST /api/v1/registrations` (server is authoritative) | `GET /api/v1/leaderboard` every 5 s |
| `sharedFolder` | write `inbox/<id>.zip.tmp`, then rename | create `registrations/<hash>.json` with `FileMode.CreateNew` (atomic) | computed directly from `inbox/` (no host needed) |
| `usb` | admin "Sync to USB" copies the outbox | local `registry.json` plus registries carried back on the USB | own store plus the last leaderboard snapshot from the USB |

**USB round trip.**
1. Station "Sync to USB" writes `<USB>\SMC\<event>\attempts\*.zip` and
   reads back `registry.json` and `leaderboard.json` if the host left
   them.
2. Host "Sync from USB" ingests every zip, then writes fresh
   `registry.json` and `leaderboard.json` to the stick.

Carrying one stick round the stations keeps everyone close to current.
Duplicate entrants who register at two offline stations are only caught
at ingest; the later attempt is marked `NeedsReview`. **[Agreed]**

The shared registry holds **contact hashes** (SHA-256 of the contact key
salted with the event), never raw contact details. Only the host and
each participant's own station hold the raw contact.

**Reservations.** Registering reserves the contact. If an entrant
cancels before Start, or the Ready screen times out, the reservation is
released. Once Start is pressed, the reservation is permanent unless an
admin releases it.

**Built in M4 (2026-11-05).** Code in `Smc.Core\Delivery` and
`StationController.Delivery.cs`; the host is `Smc.App\Host`.
- **Packages** (`AttemptPackage`): a zip of `attempt.json`, the stage
  parts, overlays, process shots and video (not `work.SLDPRT`), named
  `<attemptId>.smcpkg`.
  - File paths in the packed record are relative, and are re-rooted where
    the package is unpacked.
  - A sealed event's packages are encrypted with the event keys and bound
    to `<eventId>/attempt/<attemptId>`: they can't be opened (Windows'
    File > Open browses into plain zips), changed, or passed off as
    another attempt. A plain event's packages are plain zips.
- **Revisions:** `Attempt.Revision` goes up at every save on the
  station. The host ingests by attempt ID and revision: new, the same
  again (no change), newer (replaced), older (ignored), or rejected.
- **Packing time:** a package is made once the attempt is final and its
  process video is done; an aborted attempt is delivered too, so the host
  knows the contact was used.
- **Outbox** (`DeliveryService`): background thread, retries at 2 s
  doubling to 60 s; delivered packages move to `outbox\sent\`, refused
  ones to `outbox\rejected\`.
- **Contact hashes:** `ContactKey.Hash` salted with the event's network
  key, so a shared registry can't be reversed with a phone-number list.
- **Registration across PCs** (agreed 2026-11-05): if the host or share
  can't be reached, the station checks its own results only and lets the
  person compete. At ingest the host holds every attempt but the earliest
  started from one contact as `NeedsReview` (re-applied at every ingest,
  so a newer revision can't clear it).
- **Station leaderboards:** server mode merges the host's board with this
  station's results not yet delivered; shared-folder mode ranks the
  inbox's packages directly; USB mode merges the host's last
  `leaderboard.json` with this station's results.
- **USB:** a station's Ctrl+Shift+U copies every package it has made
  (waiting or sent before, unless the stick already has that file), so a
  lost stick costs nothing.

---

## 11. Host HTTP API [Design]

A minimal HTTP/1.1 server on `TcpListener`. It needs no admin rights,
whereas `HttpListener` needs a URL ACL for LAN prefixes. It supports
`Content-Length` bodies only, one request per connection. The default
port is 8765; the host needs a one-time Windows Firewall allow.
**[Agreed]**

| Method & path | Body | Response |
|---|---|---|
| `GET /api/v1/health` | - | `{eventId, appVersion, attempts}` |
| `POST /api/v1/registrations` | `{contactHash, attemptId, stationId, name, company}` | `201` reserved / `409` duplicate |
| `DELETE /api/v1/registrations/{attemptId}` | - | `204` (cancel before Start) |
| `PUT /api/v1/attempts/{attemptId}` | `application/zip` package | `201` new / `200` already have / `409` conflicting content |
| `GET /api/v1/leaderboard` | - | public rows + `ETag` |

**Authentication.** Each request carries
`X-SMC-Signature: HMAC-SHA256(networkKey, METHOD \n PATH \n SHA256(body))`.
`networkKey` lives in `event.sealed`, so only unlocked stations can post.
There is no timestamp, so station clock drift doesn't matter, and a
replayed request is harmless because every write is idempotent.

**Built in M4 (2026-11-05)** (`HostServer`, `HostApi`, `ServerClient`).
- `/health` needs no signature; it names the event, so a station can warn
  staff if it is pointed at another event's host.
- `PUT` answers 201 (new), 200 (the same, newer or older revision: the
  station can stop sending), or 422 (refused: changed or another event's
  package). A bad signature gets 401, and the station keeps retrying, so
  delivery resumes once the setting is fixed.
- A plain event's network key is derived from its event ID: rehearsals
  only, no secrecy.
- `station.json` `Host.ListenAddress` can limit the host to `127.0.0.1`
  (tests: no firewall prompt). Empty means every network.
- Registration calls time out after 4 s, so a missing host never keeps a
  participant waiting long; uploads allow 120 s. Bodies are capped at
  200 MB, and `Expect: 100-continue` is answered.
- A host that can't store a good result for a moment (a locked folder)
  answers 503, and the station sends it again (M6).

### 11.1 Network set-up and finding the host [Built 2026-11-09]

Asked for after M6: staff shouldn't have to read an IP address off one PC
and type it into every other.

**The "Network and settings" tab** of the admin panel, on the host and on
the stations:
- **This PC is** a contest station, or the host. Switching saves
  `station.json` and restarts the app in its new role; it is unlocked again
  with the event password. A host's port, ID or shared folder change
  restarts it too.
- **As the host:** this PC's IPv4 addresses with their adapters (the one
  with a default gateway first; no loopback, tunnels or 169.254 addresses),
  and "Stations connect to: http://<address>:<port>". The station options
  are greyed out.
- **As a station:** results travel by server, sharedFolder, usb or local,
  and the host address. **Search the network** lists the hosts that answer:
  a single one for this event is filled in at once. **Test the address**
  asks a typed address's `/health`. The host options are greyed out.

**Discovery protocol** (`HostDiscovery`, `HostBeacon` in Smc.Core):
- UDP port 8766 (`Host.DiscoveryPort`; 0 turns it off). A running,
  unlocked host listens there, on the same address as its HTTP server.
- The station sends `{smc:"find-host", nonce}` to 255.255.255.255 and to
  each adapter's directed broadcast address (one limited broadcast leaves by
  one adapter only), then collects answers for 2.5 s.
- The host answers `{smc:"host", nonce, eventId, eventName, port, pc, app,
  proof}`, where `proof = HMAC-SHA256(networkKey, "smc host discovery v1\n"
  nonce \n eventId \n port)`. A station only offers hosts whose proof
  checks out with its own key: the same event, sealed once, and unlocked.
  Another event's host, or the same event ID sealed separately, is listed
  greyed out and can't be chosen. The URL comes from the answer's source
  address, not from what the host claims.
- Questions are padded to at least 384 bytes and answers are smaller, so a
  forged question can't be used to amplify traffic. Junk and short packets
  are ignored.
- Only a network that passes broadcasts works: venue Wi-Fi with client
  isolation, or two subnets, won't. Typing the address still works then.
- **Firewall:** the host's first-run prompt is for the app, so allowing it
  should cover the UDP port as well as TCP; not yet confirmed on a real
  network. A station's search sends from an ephemeral port and relies on
  Windows letting unicast replies to its broadcast back in, which it does by
  default. Windows may still ask on a station the first time.
- `Delivery.SearchAddress` asks one address instead of broadcasting
  (tests use 127.0.0.1, so nothing leaves the PC).

**One folder for every PC** [Built 2026-11-11]. Alex asked to copy the app
folder to each PC and run, with nothing to set per PC:
- **The ID is the PC's name** by default: `StationId` blank in station.json
  means `Environment.MachineName` (tests: `SMC_PC_NAME`). An ID staff type
  in the admin panel is saved with the PC it was typed on (`StationIdPc`),
  and on any other PC the copied folder goes back to that PC's name. IDs
  from before (`"S1"`, `"HOST"`, saved with no PC) count as not typed, so
  existing folders follow the PC too; results this PC made under its old ID
  still count as its own (crash recovery). The host's beacon advertises the
  same name.
- **A station finds the host by itself:** delivery `server` with no
  `ServerUrl` searches at start-up and every 15 s until one answers, and
  again whenever the host stops answering, so a host that restarts on a new
  address is found again. The address found is kept for this run only, never
  written to station.json. Until a host answers, results wait in the outbox
  and registrations go by the station's own records (as when a host is
  away); the staff line says "Looking for the host on the network...", then
  "Host: <PC> (<address>)". With more than one host for this event (not
  expected: one per network), it keeps the one it has, else the first, and
  logs the others. Only the first empty search is logged.
- A typed address still works, and wins: it never searches then.
- So the set-up is: on one PC choose station, server, blank address, save,
  and copy that folder to every station. On the host PC choose host.
- Verified 2026-11-11 on loopback: a station started first with no ID and no
  address, showed "Looking for the host", found the host 6-16 s after it
  started and reported as its PC name; when the host restarted on another
  port, the station found it there 13 s later. Not yet on a real network.

### 11.2 Browser pages: live leaderboard and staff status [Built 2026-11-10]

Remote monitoring from a phone or laptop on the venue network, served by the
host's existing server on its port, so there's no new firewall rule.
**Read-only by design:** approving, voiding, crediting time, freezing,
exporting and purging stay in the admin panel on the host. Remote admin
would first need a safe sign-in (a pairing code, ideally HTTPS): plain HTTP
would expose the event password on the venue network.

| Path | Who | What |
|---|---|---|
| `/` | anyone on the network | the live leaderboard: the audience screen's rows, refreshed every 5 s with an ETag; "Results revealed at the awards" while frozen |
| `/status` | staff with the view code | counts, stations and when each was last heard (over 2 min shows red), results held for review or disqualified with their reasons, registrations without a result, the latest 10 results |
| `GET /api/v1/public/board` | the board page | `{eventName, parts, frozen, rows:[{rank, tier, tierRank, name, company, time, errorPct, partsPassed}]}`: no attempt IDs, contacts or hashes |
| `GET /api/v1/status` | the status page | needs header `X-SMC-View-Code` |

- **View code:** 8 characters from 32 unambiguous ones (no 0/O, 1/I), new
  each time the host starts, shown as `ABCD-EFGH` only in the host's admin
  panel (Network and settings), never on the audience screen. Case and the
  dash don't matter. It is not the event password, so overhearing it on
  plain HTTP exposes a read-only page, not the sealed event.
- **Guessing:** 10 wrong codes from one address in 5 minutes block that
  address (429) for the rest of the window; other devices carry on.
- **No markup from data:** names are typed by participants, so the pages
  only ever set `textContent`. Scripts and styles are files from the host
  (`Content-Security-Policy: default-src 'none'; script-src 'self'...`),
  with `nosniff`, no framing and no referrer. The code lives in the tab's
  `sessionStorage` and travels in a header, never in a URL.
- The pages are embedded in `Smc.Core.dll` (`Delivery/Web`); nothing is
  fetched from the internet, so they work on an offline venue network.
- The station API is unchanged: only `GET` of these paths skips the
  signature.
- The host's status line shows "Live board on your phone: http://...:8765/".
- Verified 2026-11-10 in a browser against a host on 127.0.0.1 with four
  results (one held for review), at desktop and phone width. Not yet tried
  from another device on a real network.

**Who serves them** (agreed with Alex 2026-11-10, after a one-PC event found
no pages: only a host served them):

| This PC | Serves the pages | Results |
|---|---|---|
| Host | yes | takes in every station's |
| Station, delivery `local` | yes, its own results | kept on this PC |
| Station, `server` / `sharedFolder` / `usb` | no: the host does | sent on |

- A local station listens on `Host.HttpPort` (8765) and `Host.ListenAddress`
  from station.json; `Host.StationWebPages: false` turns it off. It serves
  only the pages: no signed station API, no `/health`, no discovery answers,
  so it never looks like a host to other stations.
- The station's staff line under its board shows the board's address, and
  its admin panel (Network and settings) shows both addresses and the code.
  If the port is taken, the staff line says so and the contest carries on.
- Its first listen on the network brings Windows' firewall question, as on
  a host: allow it on the venue's network.
- Verified 2026-11-10 on a local test station on 127.0.0.1: staff line,
  admin panel code, board and status page in a browser.

### 11.3 Joining a host with a join code [Built 2026-11-12, version 0.5.0]

A PC that has only the app (no event folder) joins a running host and is
sent the exam. Agreed with Alex on 2026-11-12: the secret is a join code
the host shows, not the admin password.

- **The Join screen** shows when `station.json` is missing or names no
  event. It lists the hosts that answer the search (11.1: any host
  answers; with no event yet there is no key to check its proof, so the
  join code proves the host instead). Staff pick the host, or type its
  address, and type the join code.
- **The join code** is 8 letters and digits (the status code's alphabet),
  shown as `ABCD-2345` in the line under the host's leaderboard (asked by
  Alex on 2026-11-12, so staff can read it while setting up a PC) and in
  the host's admin panel, Stations and exams. It is never in the log.
  Anyone who can see the host's screen can therefore read it, so for a
  sealed exam it is not enough by itself (next point). "Make a new code"
  replaces it at once; PCs that already joined are not affected.
- **The event password** is typed on the Join screen as well, once (asked
  by Alex on 2026-11-12). The host's hello carries the exam's KDF salt and
  rounds (public: they are in `event.json`). The joining PC derives the
  event's keys from the password, and both sides mix a value made from
  those keys into the proof key. The host sends nothing unless the proof
  fits, cannot tell a wrong code from a wrong password, and counts both
  against the throttle. The password never travels. The exam still
  arrives with its unlock file, so later starts ask for nothing. A plain
  rehearsal exam has no password and needs only the code.
- **Protocol** (`JoinProtocol`, two unsigned POSTs under `/api/v1/join/`):
  `hello` exchanges ephemeral ECDH P-256 public keys and nonces; the host
  answers with a salt. Both sides derive a code key (PBKDF2-SHA256,
  120,000 rounds, of the join code) and prove it over the transcript:
  the PC first (`fetch`), then the host in its answer. The proofs are
  keyed by that key (with the password value) mixed with the exchange's
  ECDH secret (protocol 3, review 2026-12-10), so someone who records a
  joining can't test guesses of the code or the password against it.
  The exam folder travels as a zip sealed with keys made from the ECDH
  secret, so a recording of one joining opens nothing. Ten wrong codes
  from one address block it for five minutes. A session lives two
  minutes and is used once. Both sides send the protocol number; a PC on
  another app version is told to use the same version, not that the code
  is wrong. Left open (it takes a PAKE): a PC that poses as the host and
  is picked on the Join screen gets one proof it can test password
  guesses against offline. The joining PC refuses a host that asks for
  fewer than 200,000 password rounds; use a long event password.
- **What the PC gets:** the active exam's folder, written to
  `events\<event id>\`, including `event.unlock`, so it opens without
  the password (staff actions still ask for it). An earlier copy is
  renamed `<id>.replaced-<time>`, never deleted. `station.json` becomes
  a station in `server` mode with a blank host address (it finds the
  host), or the typed address if staff typed one. Later starts go
  straight to the contest.
- **The code survives a crash:** it is kept in `data\host-join.json`.
  A host that starts and finds it takes results at once with the old
  code, and asks staff: keep the code, or make a new one. A restart the
  app does itself (settings, another exam) keeps it without asking.
- **Limit:** a PC that poses as a host and is picked on the Join screen
  could work a plain exam's 8-character code out offline with months of
  GPU time (for a sealed exam: guess at the password, as above). Make a
  new code if it may have leaked.

### 11.4 Heartbeat [Built 2026-11-12, version 0.5.0]

Every 10 s a station in server mode sends `POST /api/v1/heartbeat`
(signed like every station request): its state (idle, registering,
brainstorm, modeling, grading, paused), the participant's name, the part
and clock, how many results it still holds, and its app version. No
contact details. The host keeps the newest per station in memory.

- The host's status line shows each station as ready, competing or AWAY
  (no heartbeat for 35 s). The admin panel's Stations and exams tab and
  the browser status page show what each is doing.
- The host answers with its app version: a station on another version
  says so in its staff line.
- A host older than 0.5.0 answers 404; the station ignores it. A station
  older than 0.5.0 sends none and shows by "last heard" as before.

### 11.5 Several exams on a host [Built 2026-11-12, version 0.5.0]

Every folder under the host's `events\` that holds a valid event is an
exam (`ExamCatalog`). One is active: `station.json` `Event`. Everyone in
a competition takes the same exam; the others are ready for later (for
example past years' exams, preloaded).

- Admin panel, Stations and exams, "Make this the active exam": saves
  `station.json` and restarts the host. Refused while any station's
  heartbeat says it is mid-attempt.
- Each exam keeps its own results under `data\<event id>\`, so boards
  never mix. The join code is the host's and stays the same.
- An exam without an unlock file asks for its own password when the host
  restarts with it.
- Stations still hold the previous exam and can't sign for the new one.
  Their staff line says the host now runs another exam; staff open the
  admin panel, Network and settings, "Join another event...", and type
  the join code. The station restarts on the new exam. Nothing changes
  on a station until staff do this.

Verified 2026-11-12 on one PC, everything on 127.0.0.1 (a host and a PC
with only the app): wrong code refused, join, heartbeat, exam switch,
join again, host killed and restarted with the code kept. Not yet run
between two real PCs.

---

## 12. Leaderboard view

- Three stacked bands with tier headers:
  - **Tier 1 - Accurate**: rank, name, company, time
  - **Tier 2 - Minor deviation**: rank, name, company, time, error %
  - **Tier 3**: rank, name, company, error %, time
- Event name, number of entrants, and a "latest finisher" banner that
  flashes for 10 s.
- Long lists auto-scroll by band. Each band's top 3 stay pinned.
- Leaderboard **freeze** (admin) shows "Results revealed at the awards".
  The result screen still shows the participant's own tier and time, but
  not their rank.
- The same WPF control is used in all three places: the station's idle
  screen, the post-attempt view, and the host.
- **Host screen (M4, agreed 2026-11-05):** a "Latest finisher" banner for
  10 s when a new ranked result arrives (the row is highlighted too), and a
  slow crawl (about 37 px/s) when the board is taller than the screen,
  resting 6 s at the top and bottom. Freeze came in M5 (section 13). The
  pinned top 3 isn't built.

---

## 13. Admin panel and event preparation

Opened with **Ctrl+Shift+A** and the event admin password.

| Area | Functions |
|---|---|
| Event | Unlock the event (loads keys and self-tests), choose event, station settings (`station.json`), test SolidWorks connection |
| Attempts | List and filter, view details including the feature record and overlay, void / reinstate / confirm DQ, add notes, release a duplicate reservation, abort the current attempt, credit downtime |
| Leaderboard | Freeze / reveal |
| Data | Export CSV (all fields including contact, UTF-8 with BOM for Excel), Sync to/from USB, open data folder, **purge contact details** after the event (results are kept, contacts removed) |
| Prepare Event | Pick name, stages (PDF + key SLDPRT each), template, time limit, tiers, README and admin password. The tool computes key metrics through SolidWorks, self-grades each key, seals the assets, and writes `events/<id>/`. That folder is copied to every PC. **Done in M3**, ahead of the admin panel: see below. |

**Prepare Event in M3.**
- It is its own window, `SpeedModelingContest.exe prepare [plainEventFolder]`.
  The station also offers it when it can't load an event.
- It has a command-line twin, `prepare-event <plainEventFolder>
  --password-file <file>`, for scripts and tests. The password comes from
  a file so it never appears in the process list.
- What it does:
  1. Checks each PDF renders.
  2. Loads and self-grades each key: it must come out Tier 1 against
     itself with full overlap.
  3. Warns about keys with integrity flags or no material.
  4. Seals everything into `events\<id>.preparing`.
  5. Proves that folder unlocks with the password and decrypts to the
     same bytes, then moves it into place.
- An existing event folder is replaced only when asked, and then it is
  renamed `<id>.replaced-<time>`, never deleted.
- The window can load the settings from an existing `event.json`. For a
  sealed one, staff choose the drawings and keys again. "Use this event on
  this station" rewrites `station.json`.
- The password needs at least 8 characters and can't be recovered. If it
  is lost, the event is prepared again.

**Staff password on the station (M3).**
- A sealed event opens on an Unlock screen. The derived keys stay in
  memory until the app exits.
- After that, quitting (Ctrl+Shift+Q, Alt+F4 or the close button),
  aborting an attempt (Ctrl+Shift+X) and diagnostics (Ctrl+Shift+D) each
  ask for the event password in an overlay. A participant can't reach
  the desktop or end an attempt.
- A plain event asks for nothing.

Every admin action is appended to `attempt.admin.history` with time and
station, and travels with the attempt package.

**Built in M5 (2026-11-05)** (`Smc.App\Admin\AdminWindow.cs`, `Smc.Core\Admin`).
Opened between attempts, on the host (everyone's results) and on stations
(their own). Not built from the table above: a "choose event" control
(`station.json` names the event).
- **Decisions** (`AdminActions`): Approve (held → Graded), Disqualify, Void,
  Reinstate (back to the status before the void), Note, Credit time. Each
  goes in `Attempt.AdminHistory`. A decision that doesn't apply is refused
  with a reason and not recorded.
- **Host and station agree:** a station's decision goes out as a new
  revision. At ingest the host replays its own decisions onto a newer
  revision (`MergeInto`), so a re-send can't undo them. An attempt with a
  decision is no longer flagged as a duplicate.
- **Override a duplicate:** void the earlier entry. A voided attempt frees
  its contact at the station and the host.
- **Purge** (`ContactPurge`, agreed 2026-11-05): `Contact` is emptied and
  `ContactKey` becomes `hash:<salted hash>`, so the person is still refused.
  The host remembers it purged (`admin.json`), and purges results that
  arrive later too.
- **CSV** (`ResultsCsv`): one row per attempt, including contacts and
  per-part figures; UTF-8 with BOM; RFC 4180 quoting. A typed-in value
  starting `= + - @` gets a leading `'`, so it can't run as a formula.
- **Freeze** (`AdminState` in `admin.json`): the host's `GET /leaderboard`
  and the stick's `leaderboard.json` become `{frozen, rows}`, with no rows
  while frozen. A shared folder holds a `frozen` flag file. Result screens
  drop the rank; the host's banner stops.
- **Reservations** (host): people registered with no result yet can be
  released, if their station stopped before Start.

---

## 14. Drawing viewer [Design]

- Renderer: **PDFium**, the PDF engine inside Chrome. It renders on the
  CPU only and ships as one native DLL (`pdfium.dll`, 7.8 MB, x64) in the
  app folder. It comes from NuGet `bblanchon.PDFium.Win32`; only the x64
  binary is copied. It is called through a small P/Invoke layer
  (`Drawings/Pdfium.cs`), serialized with one lock because PDFium is not
  thread-safe.
- PDFs load from an unmanaged copy of the decrypted bytes
  (`FPDF_LoadMemDocument`). The plaintext never touches disk, and the
  buffer is freed when the drawing closes.
- On zoom the page is re-rendered at screen resolution on a background
  thread, so lines stay sharp. Measured: about 90 ms to load, 5-100 ms per
  sheet at 1600 px. Later, very high zoom can render just the visible
  region (`FPDF_RenderPageBitmap` start offsets) instead of the whole
  sheet.
- **M0 history.** The design first chose Windows' built-in
  `Windows.Data.Pdf`. It rendered correctly, but inside a WPF process it
  left one thread stuck in the kernel at exit, so the process never fully
  ended and kept its files locked. This happened on 3 of 3 runs; the same
  code ran as a console command exited cleanly.
  - WPF software rendering didn't help, and the processes held
    `d2d1`/`d3d11`/`dxgi`, which points at the Direct2D/Direct3D
    graphics-driver path.
  - Contest PCs have unknown graphics drivers, so a GPU-free renderer is
    the safer choice. WebView2, the original fallback, was skipped
    because it also uses the GPU and needs a runtime.
  - The `SMC_AUTOTEST=pdf` hook (open sample, close after 2 s) is the
    regression check: the process must exit.
- Controls: page tabs (one per drawing sheet), mouse-wheel zoom, drag to
  pan, fit-to-window, and full-screen toggle on the drawing pane.

---

## 15. Failure handling

| Failure | Behaviour |
|---|---|
| SolidWorks crashes mid-attempt | The worker sees the process exit (`ISldWorks.GetProcessID`, then `Process.Exited`). The clock **pauses automatically**, and the Recovery screen asks for staff. Admin restarts SolidWorks, the participant recovers the part (auto-recover or the last save), and admin resumes. Downtime is recorded and excluded. **[Agreed]** |
| App crashes mid-attempt | On restart, an `InProgress` attempt opens the Recovery screen. Elapsed time is rebuilt from the UTC timestamps; admin resumes or ends the attempt. |
| Participant closes the part | Reopened from disk at once (last save), with a banner. Instructions tell participants to press Ctrl+S now and then. |
| Grading throws | Retried once (as in the macro). Then stage status `NeedsReview` with the error. Mass and volume are still recorded if those succeeded. |
| Host unreachable | The outbox keeps retrying. A red "results not yet delivered: N" indicator appears in the station's admin corner, not on the participant's screen. |
| Disk full / write error | Fails safe: the attempt is kept in memory, admin is alerted, and the station won't start a new attempt until resolved. |

**Recovery as built in M5 (2026-11-05)** (`StationController.Recovery.cs`).
- The station watches SolidWorks' process during an attempt, and saves the
  clock in `attempt.json` every 5 s (`AttemptClock`, with the part reached
  and the template's features).
- After a SolidWorks crash the clock is already paused, so the downtime is
  excluded by construction; it goes in the record as a staff note rather
  than as a time credit, which would subtract it twice.
- After an app crash (agreed 2026-11-05), only the time up to the last saved
  clock counts: up to 5 s of real modeling can be lost, in the participant's
  favour. Parts already graded stay graded.
- The Recovery screen offers, with the staff password: resume from the
  part's last save (work since then is lost, so the instructions say press
  Ctrl+S now and then), end and grade the last save, or abort. Aborting closes
  the abandoned part in SolidWorks and reloads the keys if SolidWorks had
  crashed.
- An interrupted attempt with no saved clock never reached modeling; it is
  marked aborted at the next start.
- **Not built:** the "disk full" row above still ends in an error rather
  than holding the attempt in memory.

Logs: `logs/smc-YYYYMMDD.log`, one line per state change, SolidWorks
call failure and delivery result. A failure dialog copies a diagnostic
report to the clipboard, like the macro's `ReportFailure`.

---

## 16. Build, test and milestones

### 16.1 Toolchain [Agreed]

- `build.ps1` installs the .NET SDK into `tools/dotnet` with Microsoft's
  `dotnet-install.ps1` (per user, no admin, gitignored), then restores,
  builds, tests, and publishes the portable folder to
  `dist/SpeedModelingContest/`.
- Interop DLLs are referenced from the local SolidWorks install
  (`api\redist`, overridable with `-SolidWorksApiDir`) and copied into
  the output. They are not committed to git.

### 16.2 Tests

- **Unit** (`Smc.Core.Tests`, runs anywhere):
  - tier boundaries, including exactly 0.01 % / 1 % / 99.5 % / 97 %
  - ranking across all three tiers, two-stage cases and ties
  - contact-key normalization
  - seal / unseal round trip and tamper detection
  - idempotent ingest
  - reservation races in the shared-folder registry
  - clock accounting with pauses
- **Grading integration** (`Smc.Grading.Tests`, needs SolidWorks):
  fixtures `tests/fixtures/<case>/key.SLDPRT, part.SLDPRT,
  expected.json`. Cases:
  - exact copy
  - rotated 90° and 45°
  - translated off-origin
  - 0.005 % off (T1)
  - 0.5 % off (T2)
  - 5 % off (T3)
  - same mass, wrong shape (T3 via overlap)
  - wrong material (T3 via mass)
  - multi-body
  - imported STEP body (hard)
  - Insert Part (hard)
  - units slip (25.4x)

  Overlap numbers are cross-checked against v7 macro mode 3 on the same
  pairs.
- **CLI** for regression and support:
  `SpeedModelingContest.exe grade --key k.SLDPRT --part p.SLDPRT --json`
- **Station end to end** (needs SolidWorks): a UI Automation script runs
  the published station against the sample event. The `robot` verb
  models into the attempt's part, and `SMC_SNAPSHOTS=<folder>` makes
  the station save each screen as a PNG with `RenderTargetBitmap`. That
  works while the workstation is locked, when screen captures come out
  blank.
  - Since M3 the script also covers sealed events:
    - it seals the sample with `prepare-event`;
    - it unlocks the station with a wrong, then the right, password;
    - `robot peek` opens another entrant's part mid-attempt, which must
      hold the result;
    - quitting needs the staff password;
    - `recent-files` before and after the run checks that nothing reached
      SolidWorks' Recent list;
    - a tamper run edits a sealed `event.json`, which must be refused.
  - The Prepare Event window saves its whole form as a PNG with the same
    `SMC_SNAPSHOTS` hook.
- **Event rehearsal checklist:** section 2 of `src/Smc.App/STAFF-GUIDE.TXT`,
  which ships beside the app: unlock, an entrant on each station, a refused
  second entry, the network and crash drills, and freeze/reveal.

### 16.3 Milestones

| # | Deliverable | Retires the risk of |
|---|---|---|
| M0 | Solution skeleton, `build.ps1`, portable publish; spikes: SolidWorks connect/launch from the worker thread, `Windows.Data.Pdf` rendering in WPF on .NET 4.8 | toolchain, COM threading, PDF approach |
| M1 | Grading engine port + `grade` CLI + fixtures + feature-type probe | grading accuracy (the heart of the app) |
| M2 | Single-PC station: all screens, clock, submit, result, embedded leaderboard; two stages, time limit and auto-submit, integrity checks (moved up from M3) | core participant experience, contest rules |
| M3 | Sealed event package, Prepare Event tool, admin password, `DateCreated` soft check | secrecy |
| M4 | Store and forward: shared folder, USB, HTTP host role | multi-PC venues |
| M5 | Admin panel complete, CSV export, purge, recovery screens | operations |
| M6 | Multi-version SolidWorks testing, rehearsal, README for event staff, full third-party licence texts in `licenses\` | field readiness |

**M0 status: done (2026-11-04).**
- Toolchain: `build.ps1` with the per-user .NET 10 SDK.
- Portable publish: 12 MB, no installs needed.
- 28 unit tests pass.
- SolidWorks spike on 2026 SP3.2: launches SolidWorks, uses the STA
  worker thread, creates a new part, gets exact temporary-body boolean
  volumes, and closes cleanly.
- PDF spike: switched to PDFium (section 14).

**M1 status: done (2026-11-04).**
- The grading engine is ported to `Smc.SolidWorks/Grading`, and the
  tier rules and square-turn candidates to `Smc.Core` (53 unit tests).
- `grade` and `test-grading` CLI verbs.
- `test-grading` builds a key plus 13 variants through the API, so they
  open on any supported version, then grades them. 13/13 pass on
  SOLIDWORKS 2026 SP3.2 in 120 s (3.4-6 s per part, including the
  difference part and PNG). The key volume matches the analytic value
  exactly.

| Fixture | Result |
|---|---|
| exact, rotated-top, offset-origin, two-bodies | Tier 1, 100% overlap |
| hole 50.01 | Tier 1, 0.0044% error |
| hole 50.2 | Tier 2, 0.087% error |
| thick-42 | Tier 3, 5% error |
| hole shifted 30 mm | Tier 3, 0% error but 85.6% overlap: the shape gate works |
| no material | Tier 3, mass 63% low, shape 100% |
| inches | Tier 3, SCALE note |
| imported, body-feature, derived | Tier 1 geometry, integrity flags |

M1 observations:
- A 5 µm ring (hole 50.01) is dropped as a sliver, so it reports 100%
  overlap. That's the macro's behaviour, and Tier 1's 0.01% mass/volume
  limit still applies.
- On symmetric parts, equal-scoring turns can be described oddly, e.g.
  "rotated 180 deg about (0.00, 0.71, 0.71)". The geometry is right; M2
  may prefer the smallest angle on ties.
- The PNG framing is off-centre (800x600 vs the window's aspect); to fix
  for the M2 result screen. Fixed in M2:
  - Cause: `SaveBMP` at a shape other than the view's keeps one side and
    cuts the other.
  - The image now takes the view's own shape from
    `ModelView.GetVisibleBox`, rendered with the short side 900 px. That
    keeps it sharp even when document windows are tiled, as in a
    284x951 px view.
  - It is then cropped to the model (dark edges and the green/orange
    bodies) with a margin, and fitted into 1000x750.

**M2 status: done (2026-11-04).**
- The station runs one participant at a time through every screen in
  section 5, and the idle screen shows the live leaderboard.
  - The flow: Idle, Instructions, Registration, Ready, Brainstorm (if
    configured), Modeling, Grading, Result, Leaderboard.
  - The modeling screen follows the 5.2 layout: a dark header (event,
    entrant, part, clock, time left), the drawing, and one Submit
    button with a confirmation. The panel takes the left 40% and
    SolidWorks is docked in the rest.
  - Brainstorm and the interim Marconnet Technologies theme (PANTONE
    200 U) were added late in M2 at the user's request (sections 5.1
    and 5.2), and so were the silent process shots and video
    (section 5.4).
- Two-part events, the time limit with warnings and auto-submit, and
  the three integrity checks were brought forward from M3:
  - forbidden feature types and external references are hard checks;
  - the `SMC_AttemptId` custom property is the hard check that the part
    is the app's own;
  - "built faster than `minPlausibleSeconds`" is a soft flag.

  Hard failures hide the result until reviewed (Q2).
- Results are stored in `data\<event>\attempts\<id>\attempt.json`,
  written atomically. Each stage's part copy, difference part and PNG
  sit beside it. Every stage's part is also copied to
  `data\<event>\submissions\<Name> - <Event> <Part>.SLDPRT`.
- The station attaches to a running SolidWorks or starts one. It never
  closes documents it didn't create, and on exit it closes SolidWorks
  only if it started it.
- Unit tests: 91 pass. A rebuild publishes over the app folder and keeps
  `events\`, `data\`, `logs\` and `station.json`.
- End to end on SOLIDWORKS 2026 SP3.2, with the station attached to an
  already-open SolidWorks. The main scenario takes 119 s and the timed
  scenario 87 s, including the process shots and videos:

| Step | Result |
|---|---|
| Station start: connect, load 2 keys, self-test | idle screen in 2 s |
| Jane: Part 1 then Part 2, both right | Tier 1, 2 of 2 parts, 16.1 s, ranked #1 |
| John: Part 1 at 42 mm instead of 40 | Tier 3, 5% error, 95.24% shape match, ranked #2; attempt ends after Part 1 |
| John again as "(555) 123 4567" | refused as the same contact as 555-123-4567 |
| Docking on a 1920 px work area | station 0-768 px, SolidWorks 768-1920 px |
| Timed (40 s limit, warnings 300/60/20): Part 1 right, then the part closed | only the 20 s warning shows; auto-submit at 40.1 s; the part is reopened from its last save and graded Tier 1; the attempt ends Tier 3, "Part 2 not reached" |
| Grading time per stage, including the difference part and PNG | 4-8 s |

M2 observations:
- Jane's 16 s run carries the soft "under 120 s" flag in her record. It
  is visible to staff only and doesn't change her rank.
- Time warnings at or above the limit are dropped when the event loads,
  so a short event doesn't open with a "5:00 left" toast.
- After reopening a part, SolidWorks keeps the attempt folder as its
  current directory. The folder can't be deleted until SolidWorks opens
  something else, but every file in it can.
- Not yet exercised live: a SolidWorks crash. Recovery screens come in
  M5.
- Station set-up: on the dev PC, SolidWorks' Task Pane is docked open at
  about 600 px. With SolidWorks docked into 1152 px, that leaves a
  graphics area of about 285 px, and the overlay renders and view-source
  process shots inherit that shape. Contest PCs should have the Task
  Pane collapsed.
- Process shots (5.4), end to end with the PC locked: every shot used
  the `view` fallback.
  - Jane got Boss-Extrude1 and Submitted, then Sketch2, Boss-Extrude2 and
    Submitted, giving a 16 s, 549 KB video made in 0.5 s.
  - John got Boss-Extrude1 (modeled during the brainstorm) and Submitted.
  - Both videos were copied to submissions.
  - The `screen` source (CopyFromScreen of the SolidWorks window) needs
    an unlocked desktop. It was verified live on 2026-11-05 (see the M3
    retest below): every shot used `screen`.

**M3 status: done (2026-11-04).**
- Sealed event package (4.2), Prepare Event window and CLI (13), the
  Unlock screen and staff password (13), and the `DateCreated` soft check
  (8).
- Added along the way, all in section 8:
  - the "other documents opened" check;
  - the template guard;
  - Recent Documents hygiene and working-directory restore.
- Unit tests: 111 pass. The 20 new ones cover:
  - seal round trips and tamper and swap detection;
  - wrong passwords and labels;
  - event.json edits after sealing, and settings added by a newer app;
  - replace-never-delete;
  - decrypted keys gone after Dispose;
  - `DateCreated` in two locales;
  - opened-document severity.
- `prepare-event` seals the two-part sample, with both keys self-tested
  in SolidWorks, in 2 s. The sealed folder holds only `event.json`,
  `event.sealed` and four `.sealed` files.
- End to end on SOLIDWORKS 2026 SP3.2 (sealed sample event, attached to
  an already-open SolidWorks):

  The main scenario took 180 s, the timed one 108 s and the tamper
  scenario 13 s. In the timed scenario (sealed 40 s copy), Tim's part was
  closed, the clock ran out at 40.0 s, the part was reopened and graded,
  and he finished Tier 3, "Part 2 not reached". Quitting needed the
  password, and nothing reached the Recent list.

| Step | Result |
|---|---|
| Unlock with a wrong password, then the right one | refused, then idle in 4 s including the key self-test; no decrypted key file left in TEMP |
| Jane, both parts | Tier 1, 14.3 s; drawings came from memory and appear in her process video |
| John, Part 1 wrong, models during the brainstorm | Tier 3, 5% error |
| John again as "(555) 123 4567" | refused |
| Pat opens Jane's submitted part during his attempt (`robot peek`) | caught within a second; hard flag "opened ...\submissions\Jane Doe - ... Part 1.SLDPRT (a contest file)"; status DQ-Integrity; the result says "under review"; not on the leaderboard |
| `DateCreated` check on every stage | 0 false flags; 23 template and tree features excluded per part |
| Quit: a wrong staff password, then the right one | refused, then the station exits |
| SolidWorks' Recent Documents list after the run | 0 new entries |
| Tamper: `timeLimitSec` edited in a sealed event.json | unlock refused: "event.json was changed after the event was prepared (TimeLimitSec)" |
| Prepare Event window, pre-filled from the plain sample | every field filled; mismatched passwords refused before anything starts |

M3 observations:
- The first run left the decrypted keys' folder behind (the files were
  deleted). SolidWorks held the folder as its working directory. Fixed by
  restoring the working directory (section 8).
- SolidWorks' Recent Folders list still gains the attempt folders, the
  submissions folder (once Pat opened a file there), and the
  decrypted-key folders. The key folders are gone or empty. This is the
  known gap in section 8.
- **Proposed next step (M5 or sooner): close the gap.**
  - Keep the live part in a neutral temp folder, and move it into
    `data\` when the attempt ends.
  - Encrypt finished parts and overlays at rest with the event key.
  - Add a staff "export submissions" action that writes the plain
    `<Name> - <Event> Part N.SLDPRT` files for the macro after the
    event.

**M3 retest with the PC unlocked (2026-11-05).**
- A fresh clone of the M3 commit builds with 0 warnings and passes the 111
  unit tests. `test-grading --rebuild` grades the key and all 13 variants
  as expected (115 s).
- The end-to-end scripts now also maximize SolidWorks before the station
  starts (as staff may leave it). On every modeling screen they check that
  SolidWorks sits beside the panel, not over it. They also save real
  screen captures of what the participant sees.

| Scenario (final build) | Result |
|---|---|
| Main, sealed event | pass, 89 s; every process shot is `screen` (5.4 verified live) |
| Timed, sealed 40 s copy | pass, 78 s; time ran out at 40.1 s, part reopened, Tier 3 |
| Tamper | pass, 5 s |
| Prepare Event window, driven through its GUI | pass, 11 s (see below) |
| Unlock the GUI-prepared event, quit with the password | pass, 8 s |
| M2 plain event (rehearsal, no password) | pass, 57 s |

The Prepare Event window test:
- loads the plain sample, and keeps the loaded ID when the event is
  renamed; once the ID is cleared, the ID follows the name;
- refuses mismatched passwords, a short password, and an existing ID
  without Replace;
- seals `sample-gui` with both keys self-tested; the folder holds only
  sealed files; the typed time limit is saved; the password isn't in
  `event.json`; `station.json` is updated.

Found and fixed:
1. **SolidWorks covered the station panel** (drawing, clock and Submit)
   on the first attempt after the station started, when SolidWorks had
   been maximized. Restoring a frame that was minimized for the brainstorm
   brings it back maximized, and a maximized frame won't move. The station
   now restores until the frame is normal (5.2). The new check failed on
   the old build and passes on the fixed one.
2. **A false "opened another document" hard flag.** Tim was flagged for
   Jane's submitted part, which the test robot's `peek` had opened in the
   previous run and left open. The station's start-of-part list of open
   documents didn't include it. The root cause wasn't pinned down.
   Changes:
   - The robot now verifies that its close worked.
   - The station checks that its list includes the attempt part itself,
     looks again if not, and logs a warning if it never does.
   - The station logs the documents already open at the part's start,
     which aren't flagged.
   - A new `open-docs` CLI verb lists what SolidWorks has open.

   The false flag didn't recur in five later runs.
3. **The Prepare Event and diagnostics windows opened with their title
   bar off-screen** on a monitor that sits above the main one and uses
   different scaling. WPF's CenterScreen misplaces windows across mixed
   DPI. Both windows now fit themselves to their monitor's work area
   after the first render. Measured afterwards: fully inside.

Observations:
- A station started from a background script just after SolidWorks was
  maximized opens behind SolidWorks (Windows foreground rules). A station
  started by double-click opens in front, and every later screen brings
  itself forward. Not changed.
- SolidWorks' Recent Folders list on the dev PC now holds about 24
  contest test folders. This is the known gap in section 8.

**Process shots before exit and before OK (2026-11-05).** Sketches are
now shot just before they are exited, and features as their
PropertyManager just before OK and then just after (5.4).
- Unit tests: 119 pass, 8 of them new for the rules.
- A new robot variant, `robot part1-ui`, sketches Part 1 and leaves the
  sketch open for a moment. It then runs Boss-Extrude through its real
  PropertyManager (`RunCommand` 8, then `swCommands_PmOK`) and sets the
  depth afterwards.
- The new end-to-end scenario `shots` passed twice. Una's Part 1 shots
  were the sketch before exit, then "Boss-Extrude1 (settings)", then
  Boss-Extrude1, then Submit, all from the screen and in clock order.
  - The sketch shot shows sketch mode ("Editing Sketch1", the
    confirmation corner).
  - The settings shot shows the Boss-Extrude PropertyManager with its
    depth and the preview.
  - The station logged "PropertyManager open: Boss-Extrude (command 8)".
- The robot adds no dimensions on the dev PC. Its "Input dimension
  value" option is on, so each dimension would open the Modify box, and
  the robot never changes options. Dimensions in sketch shots still need
  a check by hand.
- The main scenario still passes on a fresh sealed copy
  (`sample-regress`).
  - One run's station took 58 s to exit after "Station closed", in WPF's
    window teardown after the app's own shutdown had finished. Other runs
    exited in 0.1 s, so this wasn't reproduced; the UI Automation test
    client is the likely cause.
  - One earlier run's Submit click went unanswered. That wasn't
    reproduced either.

**M4 status: done (2026-11-05).** Results between PCs by network host,
shared folder and USB stick (sections 10-12, decisions agreed
2026-11-05).
- Unit tests: 143 pass. The 24 new ones cover packages (sealed and plain;
  changed, swapped and foreign ones refused), ingest by revision,
  duplicate contacts held for review, host and shared-folder
  reservations (including a 12-way race), signatures, leaderboard merge,
  backoff, the outbox, the USB round trip and the shared inbox.
- An in-process HTTP test runs the real host server with the real
  station client, bound to 127.0.0.1.
- End to end on this PC, with three copies of the build (host, S1, S2), one
  station at a time:

| Scenario | Result |
|---|---|
| Network host | pass, 157 s. Jane on S1 reached the host within seconds, with the "Latest finisher" banner. S2's idle board showed her from the host, and her second registration on S2 was refused. With the host stopped, Pat and "Jane Again" (Jane's email) still competed on S2, and the staff corner showed "Results not yet delivered: 2" and "Host unreachable". When the host came back, both were delivered within 3 s, and "Jane Again" was held as NeedsReview, off the board. |
| Shared folder | pass, 67 s. Packages on the share start with `SMCSEAL1`. S2's board showed S1's result with no host running, and the person was refused on S2. A host watching the share took both results in. |
| USB (a folder standing in for the stick) | pass, 45 s. S1 Ctrl+Shift+U → host Ctrl+Shift+U → S2 Ctrl+Shift+U: S2's board then showed S1's result, and that person was refused on S2. |
| Host big screen | 30 results: the board crawled from Tier 1 into Tier 2 within 14 s. |

M4 observations:
- The first unit-test run bound the test server to every network.
  Windows asked whether to allow `testhost.net48.exe`, and the answer
  created two inbound allow rules (Domain profile). The tests now bind to
  127.0.0.1, and the e2e host uses `ListenAddress` 127.0.0.1. The app
  leaves the rules alone; staff can remove them.
- A real event's host PC needs the firewall prompt answered once (README).

**M5 status: done (2026-11-05).** Admin panel, crash recovery, and parts
sealed at rest (sections 8, 13, 15; decisions agreed 2026-11-05).
- Unit tests: 156 pass. The 13 new ones cover decisions and their replay on a
  newer revision, duplicate override, purge, CSV, freeze, sealing at rest, and
  clock restore.
- End to end on this PC, with test copies in `dist\test\m5` (host, S1, S2):

| Scenario | Result |
|---|---|
| Review, 97 s | The live part was in `%TEMP%\smc-live-*`, and no live folder was left. A station's data held only `.sealed` files and records; no plain submissions. A duplicate from an offline station was held; approved at the host, it joined the board; voided, it left. A note added at the station arrived as a new revision without undoing the host's decisions (history: Note@S2, Approve@HOST, Void@HOST). |
| Freeze | The host and a server-mode station both showed "Results revealed at the awards" within seconds, and the results came back on reveal. Not run end to end: the shared-folder flag and the stick's frozen state (the latter is covered by code paths and the host API test). |
| Exports | The CSV had a BOM and the right rows. A sealed station's export wrote macro-named parts and the video; the exported part opened in SolidWorks and graded Tier 1 against itself. |
| Purge | No email left in any host record, and the purged person was refused. |
| SolidWorks crash, part of 224 s | SolidWorks was killed mid-attempt (only the one the test's station had launched). Recovery appeared within 1 s, with the clock paused at 00:05.4. After Resume the part came back from its last save: 11.9 s total against 15 s of downtime, Tier 1. Aborting instead, the next attempt graded normally (keys reloaded). |
| App crash | Station killed mid-attempt. Restart showed Recovery with the clock at 00:10.1. Resume: Tier 1, 15.1 s, downtime not counted. End and grade: graded the last save. Abort: part closed in SolidWorks, its live folder gone. |

M5 observations:
- The first recovery run passed its checks but showed two bugs, both fixed
  and now asserted: aborting after an app crash left the abandoned part open
  in SolidWorks, where the next participant would see it; and aborting after
  a SolidWorks crash didn't reload the keys.
- After a crash, the robot models through the API, so a person modeling after
  Resume hasn't been tested. The restarted SolidWorks's window was checked:
  visible, and docked beside the panel.
- A restarted station attaches to a SolidWorks it didn't launch, so it leaves
  that SolidWorks running when it quits.
- Not built: pinned top 3 (section 12), the "choose event" control (section
  13), and holding an attempt in memory on a full disk (section 15).

**M6 status: not finished (2026-11-05).** What one PC could do is done. The
rest needs other PCs and people.

Done:
- `check-solidworks` tries the station's API calls and grades the regression
  parts. On 2026 SP3.2 every call and all 13 variants pass, in 71 s.
- `STAFF-GUIDE.TXT` ships beside the app: preparing an event, a rehearsal
  checklist, a problem table, and the awards.
- `licenses\` holds the texts for PDFium and the libraries inside `pdfium.dll`
  (from the `chromium/8138` release of pdfium-binaries, whose DLL is identical
  to the one the app ships), Apache 2.0, Newtonsoft.Json and SOLIDWORKS. The
  list of libraries is the publisher's; the DLL wasn't audited independently.
  The NuGet package says Apache-2.0 while the release's own LICENSE file is
  MIT, so both texts are bundled.
- Unit tests: 159 pass.

Scripted rehearsal on the final build, on one PC with a robot modeling
through the API and the host on 127.0.0.1:

| Scenario | Result | What it covered |
|---|---|---|
| server | pass | two stations and a host; duplicates refused; host away and back, outbox drained; second entry held for review |
| shared | pass | stations ranking from the share, duplicate refused, host taking results in |
| usb | pass | stick from station to host and back; duplicate refused from the host's list |
| review | pass | approve, void, a re-send doesn't undo them, freeze and reveal, CSV, export, purge |
| recovery | pass | SolidWorks killed (resume, abort), station killed (resume, end and grade, abort); no plain files left at rest |

M6 found:
- Sealing a second event straight after the first failed with "access denied"
  on the final folder move. It happened once and the cause isn't confirmed:
  probably antivirus or indexing holding fresh files, or SolidWorks exiting.
  Moves now retry for 10 s. The retry is tested against a held file, but the
  original failure wasn't reproduced.
- The same weakness at the host: a locked folder made it refuse a good result
  as "Rejected", and the station would then stop sending it. It now reports
  Busy (HTTP 503), keeps what it had, and the station, share or stick sends it
  again. Unit-tested only.

Still needed:
- **Other SolidWorks versions.** Only 2026 is on the dev PC, so 2022-2025 are
  unverified (6.2). Run `check-solidworks` on each.
- **A rehearsal with people:** the checklist in the staff guide, on real PCs
  and a real network. Not yet covered by anything: a host on the network
  rather than 127.0.0.1, the firewall prompt, a real share and stick, a person
  modeling after Resume, and whether dimensions show in the sketch shots.
- The Marconnet style guide, for the interim colours.

---

## 17. Open questions

| # | Question | Proposed answer |
|---|---|---|
| Q1 | Within Tier 3 in two-stage events, do people who passed Part 1 rank above those who failed it, whatever their error? | **Agreed 2026-11-04: yes**; stages passed first, then accuracy, then time |
| Q2 | A hard integrity failure (imported geometry, wrong part): hide pending admin review, or rank it with a visible flag? | **Agreed 2026-11-04: hide pending review** |
| Q3 | SolidWorks crash: pause the clock automatically and credit downtime? | **Agreed 2026-11-04: yes**, with admin resume |
| Q4 | Does the time limit cover the total across stages, or each stage separately? | **Agreed 2026-11-04: total** |
| Q5 | Oldest SolidWorks version to support? | **Answered 2026-11-04: SOLIDWORKS 2022 or newer** |
