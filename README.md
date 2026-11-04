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

Requirements agreed; design v0.1 written, implementation not started.
See [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) and
[docs/DESIGN.md](docs/DESIGN.md).

## Repository layout

| Path | Contents |
|---|---|
| `docs/REQUIREMENTS.md` | Requirements from the research and interview |
| `docs/DESIGN.md` | Software design: architecture, flows, grading, delivery, milestones |
| `reference/GradingMacro_V7.bas` | SOLIDWORKS VBA batch-grading macro the checker is ported from |
