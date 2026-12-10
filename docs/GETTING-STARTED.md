# Getting started with Speed Modeling Contest

This guide sets up a contest from a fresh download: one **host** PC that collects results and shows the leaderboard, and one or more **stations** where people compete in SOLIDWORKS. It uses the two-part sample exam (a plate with a hole). Your own parts go into the same fields.

Version 0.5.0. For the details behind each step, see [STAFF-GUIDE.TXT](../src/Smc.App/STAFF-GUIDE.TXT). For a tick-off checklist of the whole set-up and an FAQ, see [QUICK-START.md](QUICK-START.md).

**You need**
- The app: unzip `SpeedModelingContest-0.5.0.zip` on every PC. There is nothing to install.
- SOLIDWORKS 2022 or newer on every station, and on the PC where you prepare the exam. The host does not need it.
- For each part: the drawing as a PDF, and the answer key as a SLDPRT with its material applied.
- All PCs on the same network.

**The steps**
1. [Prepare the exam](#1-prepare-the-exam) (once, on any PC with SOLIDWORKS)
2. [Start the host](#2-start-the-host)
3. [Join each station](#3-join-each-station)
4. [Run a contest](#4-run-a-contest)
5. [Follow results and handle problems](#5-follow-results-and-handle-problems)

---

## 1. Prepare the exam

Start `SpeedModelingContest.exe`. A PC with no set-up yet shows **Set up this PC**. Press **Prepare an exam on this PC**.

![Set up this PC](guide/images/01-set-up-this-pc.png)

Fill in the event name, then each part: the title participants see, the drawing PDF, the answer key SLDPRT, and the material named on the drawing. For a second part, tick **Two parts**. Part 2 changes Part 1's model and unlocks only once Part 1 passes.

![Prepare an event: the event and its parts](guide/images/02-prepare-event.png)

Below that, set the rules: the time limit, the brainstorm (time to study the drawing before SOLIDWORKS opens; Model Mania uses 120 seconds) and the tier limits. The defaults suit most events. Under **SolidWorks on the contest PCs**, three tick boxes decide whether each contest PC starts SOLIDWORKS from factory settings, lets people load their own settings, and switches add-ins off; whatever the station changes is copied first and put back at quit.

![Prepare an event: rules and options](guide/images/03-prepare-rules.png)

Type an **admin password** twice. It protects the exam and every staff action, and it can't be recovered: write it down somewhere safe. Leave **Make this PC a contest station for this exam when this window closes** unticked on a PC that will be the host. Press **Prepare event**.

The app starts SOLIDWORKS and grades each answer key against itself (each must reach Tier 1), then seals the drawings and keys so nobody can open them from the folder. The prepared exam is in `events\<event ID>` beside the app.

![The exam is prepared](guide/images/04-prepare-done.png)

> Tip: rehearse with the sample exam first. Then use your own part in the same fields: its PDF under **Drawing**, and its SLDPRT, with the material applied, under **Answer key**.

## 2. Start the host

On the host PC, put the exam folder under `events\` beside the app (it is already there if you prepared it on this PC). On **Set up this PC**, press **Look again**, then **Host a contest**. The app restarts as the host.

The host shows the leaderboard. The line along the bottom has what staff need to set up stations:
- **Live board on your phone:** the address of the leaderboard web page.
- **Join code:** for adding stations, like `2FL2-P9RH`.
- **Stations:** each one shows as ready, competing or AWAY.

![The host's leaderboard, with the join code at the bottom](guide/images/05-host-leaderboard.png)

The first time, Windows may ask whether to let the app on the network. Allow it on the venue's network.

## 3. Join each station

On each contest PC, unzip the app (no events folder needed) and start it. Press **Join a contest**.

The host appears in the list after a few seconds. Type the **join code** from the host's screen and the **event password**, then press **Join**.

![Join a contest](guide/images/06-join-a-contest.png)

The host sends the exam, and the PC restarts as a station. It asks for the code and password only this once. From now on it starts straight to the idle screen and finds the host by itself, also if the host moves to another address.

![A station ready for the next person](guide/images/07-station-idle.png)

- If the host isn't listed, type its address (shown under the host's leaderboard) in **Host address**. Some venue Wi-Fi blocks the search.
- Ten wrong tries block that PC for five minutes.

**Before people compete, on each station:**
- Close SOLIDWORKS and let the station start it, so it can switch add-ins off and offer people their own settings.
- Close your own documents.
- Collapse the SOLIDWORKS Task Pane, so the model has room.

## 4. Run a contest

This is what each participant sees. Staff only need to step in if something goes wrong.

**Start a new entry.** First come the instructions, which participants must confirm they have read. You can replace them with a `README.TXT` in the event folder.

![The instructions](guide/images/08-instructions.png)

**Register.** Name, email or cell number, and company. Each email or cell number can compete once, on any station.

![Registration](guide/images/09-register.png)

**Their own SOLIDWORKS settings.** This step is optional and not on their clock. A participant can load a `.sldreg` file from SOLIDWORKS' Copy Settings Wizard, set SOLIDWORKS up by hand for three minutes, or continue with the station's settings. The station runs SOLIDWORKS on its factory settings, the same on every PC, and goes back to them before the next person. It copies the PC's own SOLIDWORKS settings first; when the station is quit it asks whether to put them back.

![Your SolidWorks settings](guide/images/10-solidworks-settings.png)

**Ready.** The person presses **Start** when they are ready.

![Ready to start](guide/images/11-ready.png)

**Brainstorm.** The drawing appears, and the countdown shows when SOLIDWORKS opens. The clock isn't running yet. It starts when the countdown ends, when they press **Start modeling now**, or as soon as they use SOLIDWORKS.

![Brainstorm with the drawing](guide/images/12-brainstorm.png)

**Model.** SOLIDWORKS opens beside the drawing with a new part, and the clock runs. They model the part as drawn, apply the material, and press **Ctrl+S** now and then.

![Modeling: the drawing and clock on the left, SOLIDWORKS on the right](guide/images/13-modeling.png)

**Submit.** There is one submit per part, so they should finish their last feature first.

![Submit, once](guide/images/14-submit-confirm.png)

If Part 1 passes, Part 2 unlocks, and they carry on in the same model.

![Part 1 passed](guide/images/15-part1-passed.png)

**The result.** The result shows the tier, time, rank and an overlay of their model against the answer.
- **Tier 1:** within 0.01 %, ranked by time.
- **Tier 2:** within 1 %, ranked by time.
- **Tier 3:** more than 1 % off, ranked by accuracy.

![The result](guide/images/16-result.png)

![The leaderboard on the station](guide/images/17-station-leaderboard.png)

The station then returns to its idle screen for the next person.

## 5. Follow results and handle problems

The result appears on the host's leaderboard within seconds, and on every other station.

![The host's leaderboard after the first result](guide/images/18-host-leaderboard-result.png)

Anyone on the venue network can follow the board from a phone or laptop at the **Live board** address.

![The live leaderboard in a browser](guide/images/19-phone-leaderboard.png)

**The admin panel.** Press **Ctrl+Shift+A** on the host or a station, between attempts, and type the event password.
- **Results:** approve or disqualify a result held for review, void an entry so the person can compete again, or credit time. Every decision is kept with its reason.
- **Leaderboard and data:** freeze the board before the awards, export the results to CSV, export the submitted parts, and purge contact details afterwards.

![Admin panel: results](guide/images/20-admin-results.png)

- **Stations and exams** (host only): the join code, with **Make a new code** if it may have leaked. It also shows what each station is doing now, and lets you switch the active exam.

![Admin panel: stations and exams](guide/images/21-admin-stations.png)

**Other staff keys** (each asks for the event password):

| Keys | What it does |
|---|---|
| Ctrl+Shift+A | Admin panel |
| Ctrl+Shift+U | Sync with a USB stick |
| Ctrl+Shift+X | Abort the current attempt (station) |
| Ctrl+Shift+D | Diagnostics (station) |
| Ctrl+Shift+Q | Quit |

**If something goes wrong**
- **SOLIDWORKS or a station crashes mid-attempt:** the Recovery screen appears and the clock pauses. Type the password, then resume, end the attempt and grade the last save, or abort.
- **"Results not yet delivered":** the station can't reach the host. The contest carries on, and the results are sent when the host is back.
- **A station shows AWAY on the host:** check that PC and its network cable.

The staff guide ([STAFF-GUIDE.TXT](../src/Smc.App/STAFF-GUIDE.TXT), also in the app folder) covers the rest: a rehearsal checklist, USB and shared-folder delivery, and what to do after the awards.
