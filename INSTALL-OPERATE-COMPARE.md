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

This is exactly your workflow: SUE has it → ours goes nonplot; SUE lacks it → ours
keeps plotting; SUE has only part → only the overlapping stations go nonplot;
questionable → clouded on `PMX-COMP-REVIEW`, still plotting; overhead and
unrelated features are untouched; everything restorable.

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
- [ ] **Overhead protected:** spot-check aerial power/comm — NOT suppressed.
      Check the profile has no overhead conductor mapped into an underground
      category.
- [ ] **Unrelated survey info** (surface, topo, non-utility) untouched.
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

## Default tolerances (tune per consultant in the profile)

Point match 2.0 ft · line offset 1.0 ft · angle 15° · discrepancy 0.5 ft horiz /
0.5 ft vert · partial full-coverage 97% · min uncovered run 3.0 ft · auto-accept
confidence 0.75. These live in the profile's `tolerances` block.
