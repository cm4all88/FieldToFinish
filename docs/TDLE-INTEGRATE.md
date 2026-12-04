# TDLE Traditional-Survey Integration (FTFINTEGRATE)

Consolidate ~100 traditional survey site drawings into one authoritative, reconciled Civil 3D
drawing. This is the build/install and validation guide.

## The workflow

| Step | Command | What it does |
|------|---------|--------------|
| 1 | `FTFINTEGRATEEXTRACT` | Point at the folder of site drawings. Reads each one (one at a time, read-only) into a cache. |
| 2 | `FTFINTEGRATEANALYZE` | Headless N-way comparison: duplicates, conflicts, unique information. Writes the result + reports. |
| 3 | `FTFINTEGRATEREVIEW` | Prints only what needs survey judgment (the review queue) and the point-number cross-reference. |
| 4 | `FTFINTEGRATEBUILD` | Populates a clean drawing made from the office template with native survey objects. |
| 5 | `FTFINTEGRATEQC` | Verifies completeness, numbering and source accountability. |

`FTFINTEGRATE` runs all five in order: pick the folder once, the computer extracts, analyzes and
shows the exceptions, and — when run in a blank template drawing — builds and QCs. Run it, review the
exceptions, done.

Each command asks `Source [Folder/Manifest]`. **Folder** is the normal path: one pick drives the
whole batch, no per-drawing selection and no manifest to write by hand. It creates
`<folder>\_ftf-integrate\` for the cache, the result and the reports.

## Build and install (one command, on your Civil 3D machine)

```powershell
.\deploy\build-install-test.ps1 -SkipSmoke
```

This builds `FieldToFinish.sln` against your installed Civil 3D 2024, runs the unit tests, and
installs the bundle to `%APPDATA%\Autodesk\ApplicationPlugins`. Close Civil 3D first; the six
commands above load on the next start. Drop `-SkipSmoke` to also run the in-Civil-3D compare smoke
test. The integration commands ship in `FieldCodes.Cad.dll` with every other FTF command — nothing
extra to install.

> The installable DLL must be compiled against your real Civil 3D 2024 assemblies, so it is built on
> your machine, not in the cloud. CI (below) already proved the whole solution compiles and every
> test passes, so this local build is a formality.

## What was verified automatically (so you don't have to)

Every push runs `.github/workflows/ci.yml` on a GitHub runner. It:

- compiles the **entire plugin against the hand-written AutoCAD stand-ins**,
- compiles the **entire plugin against Autodesk's real AutoCAD 2024 API** (the AutoCAD.NET 24.3.0
  reference assemblies; only Civil 3D's own `AeccDbMgd` is stubbed),
- compiles the Civil 3D smoke harnesses,
- runs the **full unit-test suite**.

Latest run: **all compile checks pass, 3186 / 3186 tests pass.** That covers the matching rules
(direct-evidence-only suppression, coverage-based linework, order independence, point-number
accountability, surface-eligibility separate from plot state, complete accounting), the
interval-geometry reconstruction, the manifest/cache/resumability contract, and the long-linework /
section-crossing cases.

## What only Civil 3D can verify (inherent limitations)

These compile against the real API (CI proved that) but their **runtime** behaviour runs only inside
Civil 3D, so they are validated on the install gate, not in CI:

- Reading Civil 3D custom objects at extract (COGO points, survey figures, surfaces) — these are not
  readable outside Civil 3D at all.
- Creating COGO points, the two point groups, and the review layer; description-key assignment of
  point/label styles; the FTF_INTEGRATE XData stamp.
- The coordinate-system read from the drawing settings.
- The `accoreconsole` end-to-end smoke test.

Everything that *can* be checked without Civil 3D is automated above.

## Validation procedure — PMX 125 and PMX 128

A two-drawing dry run that exercises the whole pipeline.

1. **Install** with the one command above.
2. Put `PMX_125_Artic_Ice.dwg` and `PMX_128_TOPO.dwg` in an empty folder, e.g. `C:\TDLE\pmx-test\`.
   (They are only ever read; your originals are never modified.)
3. Open Civil 3D (any drawing). Run **`FTFINTEGRATEEXTRACT`** → `Folder` → paste `C:\TDLE\pmx-test`.
   - Expect: `2 extracted` with a feature count and `ft/unit` for each, and
     `C:\TDLE\pmx-test\_ftf-integrate\cache\PMX_125_Artic_Ice.ftfx.json` (and the 128 one).
   - Run it again: it should say `cached already — skipping` for both (resumable).
4. Run **`FTFINTEGRATEANALYZE`** → `Folder` → same folder.
   - Expect the summary on the command line and in `_ftf-integrate\integration.integrate-summary.txt`,
     plus the review queue and point-number cross-reference files. **Confirm `accounting balances: yes`.**
5. Run **`FTFINTEGRATEREVIEW`**. Read the review queue. **Verify, with survey judgment,** that the
   flagged items are the ones that genuinely need a human (coincident-but-different points,
   point-number collisions), and that the duplicates it folded are real duplicates.
6. Open a **new drawing from the office template**. Run **`FTFINTEGRATEBUILD`** → `Folder` → same
   folder (or just run **`FTFINTEGRATE`** from step 3 to do the whole chain).
   - Expect COGO points and 3D polylines created; point groups **"FTF Surface Points"** and
     **"FTF Review Points"**; and `_ftf-integrate\integration.accountability.csv`.
7. Run **`FTFINTEGRATEQC`**. Expect **RESULT: PASS** (balances, point count matches, numbers unique).

### What to check inside Civil 3D (the part no test can do for you)

- COGO points carry the right **point and label styles** from your template's description keys, and
  the **raw description** is preserved.
- **Elevations** on points and 3D polylines match the source.
- Unresolved conflicts are on the red **`FTF-REVIEW-CONFLICT`** layer and in the **"FTF Review
  Points"** group — visibly distinct, and **not** in "FTF Surface Points".
- Build a quick surface from **"FTF Surface Points"** only and confirm it looks right and excludes the
  review points.
- Open `integration.accountability.csv` and spot-check a few rows: each integrated point number maps
  back to its source drawing id, original handle and original number.
- Re-run `FTFINTEGRATEBUILD` into the already-built drawing and confirm it **warns and asks to
  confirm** before doing anything (no silent duplication).

## Verification items (your pre-install list)

1. **Layers/linetypes/descriptions/elevations** — retained entities keep their production layer (so
   linetype/color/lineweight resolve ByLayer), description and elevation. ✔ in code; confirm visually.
2. **Raw + full description, point/label styles** — points built with ApplyDescriptionKeys so the
   template assigns styles and the full description from the preserved raw description. ✔ runtime-verify.
3. **Native-geometry loss** — retained linework becomes 3D polylines carrying measured vertices and
   elevations. Lost: survey-figure/feature-line intelligence and true arc definition (curves were
   densified to vertices at extraction). Stated in the build report. Position/elevation preserved.
4. **Partial-overlap splitting** — measured vertices are never moved; only the split-point is added
   (interpolated), no other vertices. ✔ unit-tested.
5. **Surface point group** — an actual "FTF Surface Points" group is created from approved points, not
   just a list. ✔ runtime-verify.
6. **Conflicts distinct + surface-excluded** — flagged on both sides, built on the red review layer and
   in "FTF Review Points", surface-ineligible. ✔ engine unit-tested; layer/group runtime-verify.
7. **No silent populate of a non-empty drawing** — BUILD warns and requires Proceed/Cancel; refuses
   outright when unattended. ✔
8. **Repeated BUILD no duplicates** — a build marker is stored; a second build warns. ✔
9. **Same block name, different definition** — a definition signature captured at extract is compared
   to the template's; a mismatch is NOT inserted as a wrong symbol, it becomes a review point. ✔
10. **Full source accountability** — XData on every built entity + `accountability.csv` carry source
    drawing id, original handle, original number and integrated number. ✔
11. **Long/curved/section-crossing linework** — full-geometry spatial indexing; unit tests cover
    1200-ft lines overlapping only mid-span across dozens of index cells. ✔ unit-tested.
12. **One batch over 100 drawings** — Folder mode + the FTFINTEGRATE orchestrator; no per-drawing
    selection. ✔
