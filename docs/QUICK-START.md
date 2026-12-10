# Quick start: set up a Model Mania style contest in 10 steps

A checklist for the person setting up a two-phase contest (model a part from a drawing, then change
it from a second drawing). Work down the list in order. Each step ends with a **Done when** line:
if that is true, tick the step and go on.

This guide was written by walking through the set-up on fresh copies of the app (prepare, host, join,
one full attempt, admin panel, quit) on 2026-12-10, and updated the same day for the reworked Prepare window. For pictures of every screen see
[GETTING-STARTED.md](GETTING-STARTED.md); for contest-day problems see `STAFF-GUIDE.TXT` beside the app.

| # | Step | Where | Time |
|---|------|-------|------|
| 1 | Gather the files and decide the rules | your desk | before anything else |
| 2 | Put the app on the host PC and start it | host PC | 2 min |
| 3 | Fill in the exam | host PC | 5 min |
| 4 | Choose the SOLIDWORKS options and prepare | host PC (needs SOLIDWORKS for this step) | 2 min |
| 5 | Start the host | host PC | 1 min |
| 6 | Join every contest PC | each contest PC | 2 min each |
| 7 | Rehearse one full attempt on every PC | each contest PC | 10 min each |
| 8 | Clear the rehearsal | host PC | 2 min |
| 9 | Run the contest | everywhere | the event |
| 10 | Awards, export, close down | host PC, then each contest PC | 15 min |

Two passwords-and-codes to keep straight the whole way:

- **The event password** (the Prepare window calls it the *admin password*; they are the same
  thing). You choose it in step 3. Staff type it to join a PC, open the admin panel, abort, and quit.
  It cannot be recovered.
- **The join code** (like `H8RU-GVU5`). The host makes it and shows it under its leaderboard. It is
  new each time the host starts.

---

## [ ] 1. Gather the files and decide the rules

You need:

- [ ] **Phase 1 drawing** as a PDF.
- [ ] **Phase 1 answer part** as a SLDPRT, with the material from the drawing applied (mass is graded).
- [ ] **Phase 2 drawing** as a PDF (the design change).
- [ ] **Phase 2 answer part** as a SLDPRT: the Phase 1 answer with the change made, same material.
      It must be a different file from the Phase 1 answer.
- [ ] The **material name** as it is written on the drawing, e.g. `6061 Alloy`.
- [ ] An **event password** of at least 8 characters, written down where staff can find it.
- [ ] One **host PC** (drives the audience screen; needs SOLIDWORKS only for step 4) and one or
      more **contest PCs** with SOLIDWORKS 2022 or newer, all on the same network.

Decide, or take the defaults:

| Rule | Default | Note |
|------|---------|------|
| Time limit | 30 minutes | Total modeling time across both phases. At zero the model is submitted as it is. |
| Brainstorm | 120 seconds | Before Phase 1 only: study the drawing, clock not running. Model Mania uses 120. |
| Tier 1 limit | 0.01 % | Mass and volume error for "Accurate". |
| Tier 2 limit | 1 % | "Minor deviation". Above it is Tier 3. |
| Process pictures and video | on | A picture per sketch and feature, and a short video of each build. |

**Done when:** four files are in one folder, and the password is written down.

## [ ] 2. Put the app on the host PC and start it

- [ ] Unzip the download to a folder you can write to (e.g. `C:\Contest\SpeedModelingContest`), not
      inside Program Files.
- [ ] Start `SpeedModelingContest.exe`.

The first screen is **Set up this PC** with four choices. *Host a contest* and *Run on this PC only*
are greyed out: that is normal until an exam exists on this PC.

**Done when:** you see "Set up this PC" and the line "No exam is on this PC yet".

## [ ] 3. Fill in the exam

- [ ] Close SOLIDWORKS if it is open (the app starts its own copy to check the answer parts).
- [ ] Press **Prepare an exam on this PC**. A window titled *Prepare an event* opens.
- [ ] **Event name**: e.g. `Model Mania 2027`. The Event ID fills itself in (`model-mania-2027`).
- [ ] **Part 1**: Title `Phase 1`, Browse to the drawing PDF, Browse to the answer SLDPRT, type the material.
- [ ] Tick **Two parts: Part 2 changes Part 1's model and unlocks once Part 1 passes**.
- [ ] **Part 2**: Title `Phase 2`, its drawing, its answer part, the material.
- [ ] **Rules**: change only what you decided in step 1.
- [ ] **Admin password**: type the event password twice.

**Done when:** both parts show a drawing and an answer part, and the line under Event ID reads
`Writes …\events\model-mania-2027`.

## [ ] 4. Choose the SOLIDWORKS options and prepare

Still in the Prepare window, under **SolidWorks on the contest PCs**. All three are ticked to begin with.

| Tick box | Ticked means | Untick when |
|----------|--------------|-------------|
| Start SolidWorks from its factory settings | Each contest PC's SOLIDWORKS runs on factory settings (with the Simplified Interface off). The PC's own settings are copied first, and at quit the app asks whether to put them back. | The PCs are already set up the way you want everyone to compete. |
| Let each person load their own SolidWorks settings | A participant may load their own settings file before their attempt; the station puts things back afterwards. | Everyone must use the same settings. |
| Switch SolidWorks add-ins off | Add-ins are off during the contest (3Dconnexion's stays on) and restored at quit. | You need an add-in running. |

- [ ] Decide each of the three.
- [ ] Under **Output**, leave **Make this PC a contest station for this exam when this window closes**
      unticked on the host PC. (It is unticked already on a fresh PC.)
- [ ] Press **Prepare event** and wait (10 to 20 seconds in the walkthrough).
- [ ] Read the progress box. You want, for each part, a line like
      `Part 1 key: 1947.942 g, 721460.2 mm3, 6061 Alloy; self-test passed`, and a last line starting `Done.`
- [ ] Check the mass on those lines against the mass you expect. A wrong or missing material shows here.
- [ ] Press OK on "Event prepared", then **Close**.

If you press Prepare event with something missing, the window lists what, e.g. "Part 1: choose the
drawing (PDF)." Nothing is written until everything passes. The three options can still be changed
afterwards, as `true`/`false` lines in the exam's `event.json`.

**Done when:** the progress box ends with `Done. Next: close this window and choose Host a contest…`,
and you are back on **Set up this PC**, which now says "Exam on this PC: Model Mania 2027."

## [ ] 5. Start the host

- [ ] Press **Host a contest** (no longer greyed out). The app restarts as the host.
- [ ] If Windows asks whether to allow the app on the network, that is your call to make as the PC's
      owner: stations on other PCs can reach the host only if it is allowed on that network.
- [ ] Put the host's window on the audience screen.
- [ ] Note the **join code** in the line under the leaderboard.

The host screen has no buttons. Everything staff do is behind **Ctrl+Shift+A** (admin panel, asks
for the event password).

**Done when:** the host shows "*Your event* · Leaderboard", "No results yet. Be the first!", and a
line with `Join code: XXXX-XXXX` and "no station heard from yet".

## [ ] 6. Join every contest PC

On each contest PC:

- [ ] Close SOLIDWORKS and save any work in it first.
- [ ] Copy the app folder to the PC (the app only; it does not need the events folder) and start it.
- [ ] Press **Join a contest**. Under "Hosts on this network" your host appears with "Found the host."
      If it does not, type the address shown under the host's leaderboard (like `http://192.168.1.50:8765`).
- [ ] Type the **join code** and the **event password**, press **Join**.
- [ ] Wait while the exam arrives and SOLIDWORKS starts (7 seconds in the walkthrough; the first start
      of SOLIDWORKS on a PC can take a minute or more).

A wrong code or password is refused with "The join code or the event password isn't right."

**Done when:** the PC shows the event name with a **Start a new entry** button and, at the bottom,
`Host: <host PC name>`; and the host's line lists this PC as "ready".

## [ ] 7. Rehearse one full attempt on every PC

On each contest PC, as if you were a participant:

- [ ] **Start a new entry** → read the instructions → **I've read the instructions**.
- [ ] Type a name, an email or cell, a company → **Continue**. (Use an obviously fake name such as "Test One".)
- [ ] If offered, choose about your own SOLIDWORKS settings (only when `PersonalSettings` is on).
- [ ] On "Ready?", read the summary: it should say 2 parts, your brainstorm time, your time limit and your material. → **Start**.
- [ ] Brainstorm: the drawing shows, the clock is not running. → **Start modeling now**.
- [ ] Model Phase 1 in SOLIDWORKS, apply the material → **Submit Phase 1** → **Yes, submit**.
- [ ] "Phase 1 accepted" → **Show Phase 2** → change the model → **Submit Phase 2** → **Yes, submit**.
- [ ] Read the result (tier, time, rank, error, shape match) → **See the leaderboard** → **Done**.

Then check:

- [ ] The result is on the host's leaderboard within a few seconds.
- [ ] On the host, Ctrl+Shift+A → **Results** lists the entry with its station name.
- [ ] Trying the same name and contact again on another PC is refused (one entry per person).

The staff guide's section 2 has harder tests worth doing once (pull the network cable mid-attempt,
close SOLIDWORKS mid-attempt, freeze and reveal the board).

**Done when:** every contest PC has put one test result on the host's leaderboard.

## [ ] 8. Clear the rehearsal

- [ ] On the host: Ctrl+Shift+A → **Results** → select each test entry → type a note ("rehearsal") → **Void**.
- [ ] Close the panel.

**Done when:** the host's leaderboard says "No results yet. Be the first!" and every contest PC shows **Start a new entry**.

## [ ] 9. Run the contest

- [ ] Leave every PC on its **Start a new entry** screen. Participants do the rest themselves.
- [ ] Keep these staff keys at hand (each asks for the event password):

| Key | Does | Where |
|-----|------|-------|
| Ctrl+Shift+A | Admin panel | host and stations, between attempts |
| Ctrl+Shift+X | Abort the current attempt | station |
| Ctrl+Shift+D | Diagnostics | station |
| Ctrl+Shift+U | Sync with a USB stick | host and stations, between attempts |
| Ctrl+Shift+Q | Quit | host and stations |

- [ ] The audience can follow on a phone: the address is in the line under the host's leaderboard.
- [ ] Before the last results, if you want a reveal: host admin panel → **Leaderboard and data** → **Freeze the leaderboard**.

**Done when:** the last participant's result is on the host.

## [ ] 10. Awards, export, close down

On the host (Ctrl+Shift+A):

- [ ] **Results**: look at anything marked for review; Approve, Disqualify, Void or Credit time, with a note.
- [ ] **Leaderboard and data**: reveal the board if you froze it; announce the winners.
- [ ] **Export results (CSV)** and **Export submissions** to a folder or USB stick.
- [ ] When you no longer need to contact anyone: type `PURGE` → **Purge contact details**. It cannot be undone.

Then on every contest PC, and last on the host:

- [ ] **Ctrl+Shift+Q**, type the event password.
- [ ] If the exam used factory settings, a box asks whether to put this PC's own SOLIDWORKS
      settings back. **Yes** restores them. **No** keeps the copy and asks again at the next quit.

**Done when:** the export folder holds the CSV and the parts, every PC has been quit with
Ctrl+Shift+Q, and each "put the settings back?" question has been answered Yes.

---

## FAQ

**What is the difference between an event, an exam, the admin password and the event password?**
"Event" and "exam" mean the same thing: one sealed folder under `events\`. "Admin password" (Prepare
window) and "event password" (everywhere else) are the same password.

**Why are "Host a contest" and "Run on this PC only" greyed out?**
No exam is on this PC. Prepare one (steps 3 and 4) or copy a prepared exam folder into `events\` beside the
app, then press **Look again**.

**Do I have to copy the exam folder to every PC?**
No. With a host a contest PC needs only the app: **Join a contest**
fetches the exam. Copying the folder is for PCs that run alone without a host.

**Does the host PC need SOLIDWORKS?**
Not to host. It does to prepare the exam (step 4). You can prepare on any PC with SOLIDWORKS and copy
the `events\<event>` folder to the host's app folder.

**Is there a sample exam to try first?**
The download has sample drawings (`samples\part1.pdf`, `part2.pdf`) but no sample answer parts, so
there is nothing ready to pick in the Prepare window. From a command prompt in the app folder,
`SpeedModelingContest.exe make-sample-event` builds a plain (not password-sealed) two-part sample,
answer parts included, and sets a fresh PC up to run it. It needs SOLIDWORKS, and is for trying the
app, not for a real contest.

**When does Phase 2 unlock?**
When Phase 1 grades Tier 1 or Tier 2 and time is left. A Tier 3 Phase 1 ends the attempt there.

**Is there a brainstorm before Phase 2?**
Not with an exam made in the Prepare window: the Phase 2 clock resumes when its drawing appears.

**How is someone ranked?**
Tier 1 first, then Tier 2, each by total time; then Tier 3 by accuracy. Both phases must pass for
Tier 1 or 2.

**The prepare step says a key failed its self-test, or the mass looks wrong.**
Open the answer part in SOLIDWORKS, check the material is applied and the part rebuilds without
errors, save, and prepare again (tick "Replace an existing event with this ID").

**The station does not find the host.**
Check both PCs are on the same network, the host is running, and Windows allows the app on that
network. Then type the host's address by hand on the Join screen; **Search again** retries.

**The join code stopped working.**
It changes each time the host starts. Read the new one under the host's leaderboard. PCs that already
joined stay joined.

**I lost the event password.**
It cannot be recovered. Prepare the exam again with a new one.

**A participant typed the wrong name, or a PC froze before they started.**
Host admin panel: **Results** → Void the entry with a reason, or **Reservations** → Release, if they
registered but have no result. They can then register again.

**How do I get out of the app? There is no close button I can use.**
Ctrl+Shift+Q and the event password. This is deliberate, so participants cannot quit a station.

**Will this change SOLIDWORKS on the contest PCs?**
With the default options, yes, for the length of the contest: settings go to factory defaults and
add-ins are switched off. The PC's own settings are copied first and put back when you answer Yes at
quit. Untick the options in step 4 if you do not want that.

**Can I run a second exam the same day?**
Prepare it too; the host's admin panel → **Stations and exams** → **Make this the active exam**. Each
exam keeps its own results and leaderboard.

**Where is the data?**
Under `data\` beside the app on each PC, and collected on the host. Logs are under `logs\`.

**This PC should be the host, but it shows "Start a new entry".**
It was set up as a contest station. Ctrl+Shift+A → **Network and settings** → choose **The host** →
**Save settings** → close the panel. The app restarts as the host.
