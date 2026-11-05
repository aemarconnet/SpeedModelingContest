# Speed Modeling Contest - Requirements

Captured from the research and requirements interview on 2026-11-04.
Status: **requirements agreed; design v0.1 in [DESIGN.md](DESIGN.md).**

Items marked *(proposed)* were defaults chosen during the interview
write-up; all were accepted on 2026-11-04.

---

## 1. Goal

A portable Windows app for running timed SOLIDWORKS speed-modeling
contests: participants read the drawings in the app, model the part in
SOLIDWORKS, and submit. The app times the attempt, saves the part under
the participant's name, grades it against a key part through the
SOLIDWORKS API (logic ported from `reference/GradingMacro_V7.bas`), and
posts the result to a live, tiered leaderboard.

## 2. Packaging

- Standalone, portable: one folder (exe + dependencies in the same folder
  or subfolders), no installer, no pre-install requirements beyond
  SOLIDWORKS itself.
- Must work across varying SOLIDWORKS versions (contest PCs are unknown /
  mixed). The app checks the SOLIDWORKS version at startup.

## 3. Deployment modes (all required, one app)

| Mode | How results reach the leaderboard |
|---|---|
| **Networked - server** | Leaderboard runs as a standalone server app; stations send result data **and the model files** to it over the LAN. |
| **Networked - shared folder** | Stations write results + models to a network share; the leaderboard reads the share. |
| **Offline - USB** | Stations have no network; results + models are exported to USB and synced into the leaderboard locally. |
| **Single PC** (small venue) | Leaderboard is built into the station app: shown while the PC is idle, and shown after each participant's attempt. |

## 4. Participant flow

1. **Idle** - the leaderboard is shown (single-PC mode) or a welcome screen.
2. **Instructions** - text loaded from `README.TXT` in the app folder.
3. **Registration** - Name, Email *or* Cell, Company.
   - **Once per person**: a duplicate email/cell is blocked at
     registration; an admin can override.
4. **Start** - the app creates a new part in SOLIDWORKS, shows the PDF
   drawing(s) inside the app, and starts the timer.
   - **Brainstorm** (added 2026-11-04, Model Mania style, configurable
     per event; Model Mania uses 2 minutes): the participant studies the
     drawing before SOLIDWORKS opens, and that time is not counted. The
     timer starts when the brainstorm ends, when the participant chooses
     to start early, or **the moment they start using SOLIDWORKS** (e.g.
     creating their first sketch), whichever comes first.
5. **Submit** - **one shot only** (a confirmation dialog warns first).
   The app saves the part named after the participant, stops the timer,
   and grades it.
6. **Result screen** - the participant sees their **tier, time,
   mass/volume error, and rank**, then the leaderboard with their row
   highlighted.

### Process record (added 2026-11-04)

- While the participant models, the app **silently** screenshots
  SOLIDWORKS each time they finish a sketch or add a feature, and once
  at Submit. Nothing interrupts or alerts them.
- After the attempt, the shots become a **short video of the process**
  (MP4). It is kept with the attempt and copied to the submissions folder
  beside the parts.
- Configurable per event (on by default).

### Secrecy (M3, 2026-11-04)

- Drawings, answer keys and the rules are **sealed** with an admin
  password by the Prepare Event tool. Nobody can preview a drawing, open a
  key, or loosen the rules by editing files in the event folder.
- Each station is **unlocked once** with the password. Quitting, aborting
  an attempt and diagnostics need it again.
- Nothing the contest opens or saves may show up in SOLIDWORKS' Recent
  Documents list for the next participant.
- Opening another entrant's part, an overlay or a key during an attempt
  holds the result for staff review. Opening anything else is noted for
  staff.

### Time limit

- Configurable per event, with on-screen warnings.
- At zero the part is **auto-saved and auto-submitted** and graded as-is.

### Event format (configurable per event)

- **Single stage**: one drawing, one submit.
- **Two stage** (Model Mania style Part 1 + Part 2 change):
  - Part 1 must reach **Tier 1 or Tier 2** to unlock the Part 2 drawing.
  - If Part 1 lands in **Tier 3, the attempt ends** and the participant
    is ranked in Tier 3 on their Part 1 error.
  - Final tier comes from Part 2; time = total modeling time, Start to
    final Submit, not counting brainstorms or grading.

### Look and branding

- Marconnet Technologies, LLC standard colour scheme and design
  aesthetics, with consistent branding. **PANTONE 200 U is the primary
  spot colour.** The full style guide is to follow; until then the app
  uses an interim theme built on that colour (DESIGN.md 5.2).

## 5. Grading

The participant **applies the material** named on the drawing; mass is
graded, so a missing or wrong material shows up as a mass error.

Measured per submission:

- Mass and volume deviation from the key part (%).
- **Error = the worse of |mass dev %| and |volume dev %|.**
- **3D shape overlap %** - the v7 macro's mode-3 boolean overlay
  (square-turn alignment, then COMMON / MISSING / EXTRA split). Runs after
  Submit.

### Tiers

All thresholds are configurable in the event config file.

| Tier | Rule (defaults) | Sorted by |
|---|---|---|
| **1 - Accurate** | error <= **0.01 %** AND overlap >= 99.5 % *(overlap default proposed, from v7 `OVL_OK_PCT`)* | time |
| **2 - Minor deviation** | error <= **1 %** AND overlap >= 97 % *(overlap default proposed, from v7 `OVL_CHECK_PCT`)* | time |
| **3 - DQ** | everything else | accuracy (lowest error first), time breaks ties |

*(proposed)* When a part fails only the shape gate (e.g. right mass,
wrong shape), its Tier 3 accuracy score is
`max(mass dev %, volume dev %, 100 - overlap %)` so it does not
outrank genuinely closer parts.

### Integrity checks

- **No imported geometry**: imported bodies, derived/inserted parts, or
  features copied from another file are flagged.
- **Must be the app's part**: only the part the app created at Start is
  graded (an attempt ID is written into it).
- **Feature-tree record**: feature count and modeling history are stored
  so an admin can review suspicious near-instant builds.

## 6. Technical decisions (from research)

- **C# WPF on .NET Framework 4.8.** It ships with Windows 10/11 and
  SOLIDWORKS requires it, so contest PCs need nothing installed.
  (.NET 5+ dropped `Marshal.GetActiveObject`, another reason for 4.8.)
- **SOLIDWORKS interop DLLs** from `api\redist` are redistributable
  unmodified (per SOLIDWORKS `redist.txt`) and ship next to the exe.
  Calls that may be missing on older versions are late-bound.
- **The app launches SOLIDWORKS itself** to avoid the admin vs non-admin
  mismatch that makes `GetActiveObject` fail.
- **PDF drawings** are displayed in-app with PDFium, one CPU-only DLL in
  the app folder ([DESIGN.md](DESIGN.md) section 14). Windows'
  `Windows.Data.Pdf` was tried first and dropped in M0.
- **Build toolchain**: per-user .NET SDK installed into `tools/` by
  Microsoft's `dotnet-install` script (no admin, gitignored).

## 7. Defaults - accepted 2026-11-04

- Leaderboard shows **Name + Company only**; email/cell is stored for
  contacting winners but never displayed.
- Server mode uses a small HTTP service on a configurable LAN port; the
  server PC needs a one-time Windows Firewall allow.
- Password-protected **admin panel**: void an entry, override a
  duplicate, abort an attempt, freeze/reveal the leaderboard, export
  results to CSV/Excel.
- Offline USB mode can only detect duplicate entrants at sync time.
- Windows 10 contest PCs may lack the WebView2 runtime. Resolved: PDFium
  needs no runtime on any Windows version.

## 8. Reference

- `reference/GradingMacro_V7.bas` - the batch grading macro this app's
  checker is ported from (two example student names in comments replaced
  with placeholders).
- Model Mania format: accuracy first, time second; a predetermined part
  followed by a change. See
  <https://blogs.solidworks.com/products/solidworks/model-mania-whats-new-this-year-at-3dxw26>.
- SOLIDWORKS API `IBody2.Operations2` (boolean ops used by the overlay):
  <https://help.solidworks.com/2024/english/api/sldworksapi/SOLIDWORKS.Interop.sldworks~SOLIDWORKS.Interop.sldworks.IBody2~Operations2.html>
