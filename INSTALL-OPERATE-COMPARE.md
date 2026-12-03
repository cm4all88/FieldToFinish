# FTFCOMPARE — install side-by-side and operate on TDLE

Branch: `claude/tdle-compare-prod` (this is `integration` plus the installer and
this guide — it has the full compare engine). Goal: compare our traditional
survey against the SUE consultant's mapping, move our duplicates to nonplot, keep
our unique features plotting — without disrupting your installed FieldToFinish,
and fully reversible.

Prerequisites (you already have these): Civil 3D 2024, the .NET 8 SDK (compiler
only), PowerShell 5.1+. Run every script with Civil 3D **closed**.

---

## 1. Install (one script)

Download `Install-FTFCompare.ps1` and run it with Civil 3D **closed**:

```
powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1
```

That one command does everything: fetches `claude/tdle-compare-prod`, checks
Civil 3D 2024 is installed, builds FTFCOMPARE and runs the tests, backs up your
existing FieldToFinish install, and installs the comparison build **only after**
the build and tests pass — rolling back automatically if anything fails.

To get your production FieldToFinish back afterward:

```
powershell -ExecutionPolicy Bypass -File .\Install-FTFCompare.ps1 -Restore
```

If the build throws a compile error, send me the file + line it prints and I'll
fix it; your install is left untouched in that case.

*(Lower-level helpers `deploy\compare-prod.ps1`, `deploy\build-install-test.ps1`
and `deploy\install-dev.ps1` still exist if you ever want to run the steps by
hand, but the one script above is all you need.)*

---

## 3. Operate — our drawing vs. the consultant's

Work in a **copy** of the survey drawing (the comparison writes only to this copy;
your original and the consultant's file are never modified).

1. **Our drawing:** open the copy. It is the active drawing you run in.
2. **Consultant's drawing:** `FTFCOMPARESOURCE` → `File` → pick the SUE
   consultant's DWG (File mode attaches nothing to yours; `Xref` attaches it
   clipped).
3. **Layer equivalencies (handles their drafting standard):**
   `FTFCOMPAREPROFILE` → `SaveAs` with the consultant's name → `Edit` (opens the
   JSON). Under each category's `"consultant"` block, add their layer wildcards
   and block names. Save. The profile is reused for every site from that
   consultant. Matching is by category + location, so their layer names and
   symbols need not match yours.
4. **(Optional) limits:** `FTFCOMPAREAREA` to pick the comparison area, or let it
   use the consultant extent + 10 ft.
5. **Run:** `FTFCOMPARERUN` (All / Select / Window). Read the counts: matched /
   missing / partial / discrepancy / need-review / not-evaluated. "Not evaluated"
   in the hundreds means unmapped consultant layers → fix the profile (step 3).
6. **Review:** `FTFCOMPARE` opens the window on "Needs attention". Click a row —
   ours highlights magenta, theirs cyan. Decide: Accept match / Keep plotting /
   Make nonplot / Accept partial / Exclude. "Accept all confident" clears the
   obvious ones; "Keep all unresolved plotting" settles the rest conservatively.
7. **Apply:** `FTFCOMPAREAPPLY`. Watch for `NOT changed` lines — objects it
   refused because they would still plot or their plot state was undeterminable;
   they block final QC until you decide them.
8. **QC:** `FTFCOMPAREQC` — every line PASS, or it says what's left.
9. **Restore anytime:** `FTFCOMPARERESTORE` then `FTFCOMPAREAUDIT` (must report
   `CLEAN`). Re-running on an **updated** consultant DWG restores first, re-runs,
   and re-applies your decisions where the feature is unchanged — no duplicate
   geometry accumulates.

This is exactly your workflow: the consultant has it → ours goes nonplot; the
consultant lacks it → ours keeps plotting; the consultant has only part → only the
overlapping stations go nonplot; questionable → clouded on `PMX-COMP-REVIEW`, still
plotting; everything restorable. This applies to **every mapped feature class** —
overhead power/comm, light poles, utility poles, structures, linework, blocks,
points and annotations — not just underground utilities. The consultant's mapping
takes precedence; Parametrix fills the gaps. What keeps plotting is only what the
consultant lacks, what the profile doesn't map, or what's flagged questionable.
Which classes are in scope is set entirely by the profile's categories — no engine
change is needed to include or exclude a class.

---

## 4. Verify inside Civil 3D on real TDLE drawings

The engine is unit-tested and passes the headless smoke, but it has **not** run
interactively on a real drawing. Confirm these on your first TDLE site, then it's
production-trusted:

- [ ] **Matched underground** features land on `<layer>-NP` and disappear from
      Plot Preview (compare the applied copy against the untouched original).
- [ ] **SUE lacks it → still plots:** every feature you know they don't have
      stays on its layer and prints.
- [ ] **Partial run:** only the overlapping stations go nonplot; the uncovered
      portion stays on the original layer — no sliver, no gap.
- [ ] **Questionable match:** gets a review cloud + note on `PMX-COMP-REVIEW` and
      keeps plotting (not silently suppressed).
- [ ] **All matched classes defer to the consultant:** overhead power/comm, light
      and utility poles, structures and linework that the consultant also shows go
      to `-NP` — not just underground utilities. Only what they lack keeps plotting.
- [ ] **Unmapped layers are reported, not suppressed:** anything the profile
      doesn't map is listed as "not evaluated" and keeps plotting (never silently
      changed). Map those layers (next section) to bring them into scope.
- [ ] **CAD linework, blocks, COGO points, measure-down / invert annotations**
      are classified, not dumped into "not evaluated" (if they are, their layer
      is unmapped — fix the profile).
- [ ] **Restore clean:** `FTFCOMPARERESTORE` → `FTFCOMPAREAUDIT` says `CLEAN`;
      the consultant's file is unchanged.
- [ ] **Re-process an updated consultant DWG:** no duplicate geometry, no stale
      comparison results left behind.

If anything is wrong: `FTFCOMPARERESTORE`, save the `<name>.ftf-compare.csv` and
the log, and send me the handle(s) and what you saw. Do not merge to `main` until
these pass on real TDLE data.

---

## 5. Map any consultant, resolve "not evaluated", fix XREF warnings

The engine works with any consultant drawing; the per-consultant **profile** does
all the mapping, with no engine change. After `FTFCOMPARERUN`, read these from the
command line (and `<name>.ftf-compare.csv`), then edit the profile:

- **"Survey layers the profile does not map (not evaluated, still plotting)"** —
  our layers no category claims. Add each to the matching category's `survey.layers`.
- **"Consultant layers the profile does not map (not compared)"** — the
  consultant's layers no category claims, so our features beside them go to review
  instead of matching. Add each to the matching category's `consultant.layers`
  (and `consultant.blocks` for symbols). This is the equivalent-layer step.
- The point/line matchers also print per-feature hints like *"unmapped consultant
  object … map its layer or block in the profile"* and *"unmapped consultant
  linework runs along it (layer …)"* — they name the exact layer to add.

Edit via `FTFCOMPAREPROFILE` → `SaveAs <consultant>` → `Edit`, add the layers under
the right category's `consultant`/`survey` block, save, re-run. Repeat until the two
"does not map" lists are empty. The profile is reusable for every site from that
consultant.

**Linework overlap:** once both sides' linework layers are mapped, partial runs show
as `Partial` in the CSV with the uncovered stations listed; Apply keeps exactly the
portion the consultant lacks.

**Incomplete XREF warnings** (these block QC because nothing can be called "missing"
from a half-loaded reference). The cause is named by code:
- `XREF-UNLOADED` → reload it (`XREF` → Reload) before comparing.
- `XREF-UNRESOLVED` → the file wasn't found; repath or relink it.
- `XREF-HIDDEN` → the xref insert is invisible or its insert layer is frozen/off/
  no-plot; thaw it, turn it on, set it to plot, make the insert visible.
- `XREF-NESTING` → nested too deep; bind or flatten the nested reference.
- `XREF-CLIPPED` (error form) → the clip boundary couldn't be read; remove/redo it.

Simplest fix in most cases: skip the xref and use **File mode** —
`FTFCOMPARESOURCE` → `File` → pick the consultant DWG directly. It reads the whole
drawing and sidesteps xref visibility/clip issues. (If you must proceed with a known
gap, the profile's `qc.blockOnIncompleteSources` / `qc.blockOnNotEvaluated` can be
relaxed — but fixing the load is safer.)

---

## Default tolerances (tune per consultant in the profile)

Point match 2.0 ft · line offset 1.0 ft · angle 15° · discrepancy 0.5 ft horiz /
0.5 ft vert · partial full-coverage 97% · min uncovered run 3.0 ft · auto-accept
confidence 0.75. These live in the profile's `tolerances` block.
