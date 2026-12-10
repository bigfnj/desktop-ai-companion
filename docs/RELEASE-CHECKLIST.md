# Releasing

Desktop AI Companion ships Windows x64 builds, **unsigned** unless [`release.yml`](../.github/workflows/release.yml)
finds a signing certificate (`SIGNING_THUMBPRINT`); its release notes say Signed or Unsigned accordingly (RA-002).
To cut a release:

1. Bump `DesktopAICompanionVersion` (and `DesktopAICompanionAssemblyVersion`) in
   [`ProductVersion.props`](../ProductVersion.props).
2. **Regenerate the catalog AFTER the tag is pushed and the release has published**:
   `.\packaging\New-ContentCatalog.ps1`. This is the step that tells existing users the release exists.

   ⚠ **This step used to say "in the same commit as the bump", and that is now wrong.** Corrected
   2026-09-25 after following it produced a no-op. `New-ContentCatalog.ps1` calls
   `Get-NewestPublishedRelease` in `packaging/ReleaseVersions.ps1` for `app.version`. It reads every
   page of GitHub Releases with `gh` and selects the highest published `v<version>`, excluding drafts
   and prereleases. Until the new release publishes, a successful GitHub lookup still returns the
   previous release. Bump the props, push the version commit and tag, let `release.yml` publish,
   then regenerate and push the catalog.

   The concern the old wording existed to address -- leaving `master` red between the bump and the
   tag -- does not arise, because the freshness gate compares `app.version` against the newest
   RELEASE and not against the props. A props version ahead of the newest release is the expected
   state of an unreleased build and passes.

   `catalog.json`'s `app.version` is where the launch update check reads the latest version from, and
   nothing else in a release touches it — `release.yml` does not, and `New-ContentCatalog.ps1` otherwise
   runs only during a *module* publish. So a run of host releases with no module publish between them
   leaves the number behind, and a stale number does not disable the check, it inverts it: every user is
   told they are current. **This happened.** The catalog was generated while the props said 1.1.0, then
   v1.1.1, v1.1.2 and v1.1.3 shipped, and nobody on 1.1.0 was ever offered the tray-icon fix.

   `Test-ModulePublishFreshness.ps1` fails when the two disagree, so `build.yml` will catch a forgotten
   regeneration.

   ⚠ **A paragraph here used to add "that is also why this belongs in the *same commit* as the bump
   rather than after the tag", directly contradicting the correction above it.** It was the old
   instruction, left behind when the ⚠ block was written on 2026-09-25, so this file told you to do
   the thing it had just finished explaining does not work. Removed 2026-09-27; the order above is the
   one to follow. `Get-NewestPublishedRelease` refuses a partially read list and a complete list
   with no published app release. If `gh` is unavailable or cannot read the first page, CI fails.
   A local run in that situation prints a `DEGRADED` warning and uses the highest parseable local
   `v*` tag. This fallback can select a tag whose release failed to publish. Catalog generation
   also refuses a selected version above the version in `ProductVersion.props`.

   The worry that paragraph existed to address — `master` left red between the bump and the tag — does
   not arise, and the ⚠ block above says why: the freshness gate compares `app.version` against the
   newest RELEASE, not against the props, so a props version ahead of the newest release is the
   expected state of an unreleased build and passes.
   **In that same post-tag commit, move the module template's `packageVersion` default** in
   [`template.json`](../templates/desktop-ai-companion-module/.template.config/template.json) to the
   version just released. `release.yml` keeps the three most recent public builds plus the current run's
   release when its tagged commit is older. Drafts are excluded from pruning.

   The ancestry check runs from the workflow stored in the tagged commit, or from the selected
   ref for a manual dispatch. Earlier commits can carry an older workflow. The repository owner
   can restrict creation of `v*` tags with a GitHub tag ruleset to cover those commits.

   `packaging/Test-ModuleTemplate.ps1` (which `build.yml` runs) refuses a default that is not among the
   three newest `v*` tags, so the first push after the new tag fails until the default moves. Before the
   tag the old default is still among the three, which is why this bump belongs after the tag and not
   with the props (RA-003).
3. Commit and push to `master`; confirm [`build.yml`](../.github/workflows/build.yml) is green.

   **Exception, when this release is the one a module has been waiting for.** If a module's source
   declares a `MinHostVersion` equal to the version being cut, `build.yml` **cannot** be green yet:
   `Test-ModulePublishFreshness.ps1` fails with a version mismatch until the module is published, and the
   "Modules are a separate publish" rule below forbids publishing it until this host release has shipped.
   The two rules genuinely contradict each other, and the resolution is that
   [`release.yml`](../.github/workflows/release.yml) does **not** run the freshness gate — only
   `build.yml` does. So the working order is: push the host → tag → publish the module → CI goes green.
   Confirm the freshness mismatch is the ONLY failure before tagging (`.\tests\run-gate.ps1` locally),
   because that exception is otherwise an excellent way to tag over a real break. The freshness line names
   every module whose version disagrees AND every module whose payload is behind its source, so the
   waiting module appears in both lists; any other module in either list is a real break (until
   N-bd-converter-1-02 a mismatch hid every stale payload behind it). Hit for real on
   2026-09-10 cutting v1.1.0 with aibrain 1.1.0 waiting on it.
4. **Dispatch the leak soak on the version commit** and check the growth numbers. For every release, dispatch
   `build.yml` on the selected version commit and require its **Leak soak (manual)** job to pass (1.15.0:
   `gh workflow run build.yml --ref master` once the version commit was master's head, then the run's head SHA
   checked against it). The job runs only on `workflow_dispatch`, so a push or a tag never starts it by
   itself; it runs `.\tests\runtime-resource-soak.ps1` on a `windows-2025` runner (`build.yml` lines 351-378).
   Use `.\tests\runtime-resource-soak.ps1` for an additional local run when needed → expect
   `"Result": "PASS"`. The figure that
   matters is **`SettledGrowth`**, not `Growth`: `Handles`/`GdiObjects`/`UserObjects` measured after a
   forced `GC` → `WaitForPendingFinalizers` → `GC`, compared between the first post-warm-up sample
   and the last. The bound is 16 each PER SETTLED INTERVAL (the cycles between two settled samples, 40 by
   default), multiplied by the number of intervals the run observed (`Get-SettledResourceResult` in
   `runtime-resource-soak.ps1`, lines 232 and 252-266), so the 1.15.0 run's cycles 40 to 120 were held to 32 each, not 16;
   quote the bound the run applied, not the default. `PrivateBytes` is still judged on the raw samples: `Growth.PrivateBytes` over the
   whole sampling window, at most 64 MiB (67,108,864 bytes; the check fails only above it, `runtime-resource-soak.ps1` line 499).

   Record `SettledGrowth` for handles, GDI and USER objects, and `Growth.PrivateBytes` for the sampling window,
   in the release notes; never the raw `Growth` of the three counters. The raw `Growth` numbers are a
   sawtooth — `Bitmap`, `Font`, `Icon` and `Form` release their native handles only when a finalizer
   runs — and on one unchanged build GDI came out +81, +206, −22 and −3 depending purely on run
   length. See BUG-004 in [`ISSUES-post-1.0.0.md`](ISSUES-post-1.0.0.md); the pre-1.0.0 "GDI −24" baseline in
   [`HISTORY-pre-1.0.0.md`](HISTORY-pre-1.0.0.md) is one of those coin flips, not a target. This is the only gate that catches an
   undisposed HWND, Bitmap, Font or Icon: it drives the app from outside and watches the OS counters, so no
   in-process self-test substitutes for it. It is deliberately not in the blocking push path (it needs a real
   window station, and growth thresholds flake on a headless runner), which is why it is a dispatched job.
   Record the numbers in the release notes so the next release has something to compare against.
   Then **run the fullscreen stand-down probe**, which belongs here for the same reasons as the
   soaks (an interactive desktop, ~20s, and it puts a fullscreen window up):
   `dotnet run --project tests\fullscreen-standdown-probe\walkcount.csproj -c Release -- standdown <exe> <dataRoot>`
   where `<exe>` is the built `build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe` and
   `<dataRoot>` is an empty scratch folder the probe launches the app against. ⚠ Both arguments are
   REQUIRED (`Program.cs:333-337`): this line used to give `-- standdown` alone, which prints the usage line
   and exits **2**, the same code the probe uses for INCONCLUSIVE, so a run that tested nothing read like a
   real verdict. Found cutting v1.3.0 on 2026-10-06.
   It is the only automatic end-to-end check on regression watchlist row 9, "anything visible over a
   fullscreen game", and it checks the invariant that actually holds -- no companion VISIBLE on a
   blocked monitor -- rather than "the companion hides", which passes a build that hides when it
   should have relocated to a free monitor. See its
   [README](../tests/fullscreen-standdown-probe/README.md) for why that distinction is measured
   rather than theoretical.

   Then **run the module-window soak WHEN the release changes how a module window opens, closes, decodes
   images or runs timers**: the controls and handles it creates when it opens and releases when it closes, the
   images it decodes or caches for display, or the timers it starts. Today the soak drives Companion Studio, so
   in practice that means `modules/PetStudio` window code, or converter code its window runs on every
   re-analyze, that does one of those things. The soak constructs Studio's window directly with a recording
   host, loads an existing companion's XML (blue_sheep), analyzes it, selects a node, shows the window and
   closes it; it never clicks Import (`tests/DesktopAICompanion.WindowSoak/Program.cs` lines 45-51 and
   508-543). Changes to the conversion command alone do not exercise this soak's existing-XML scenario. For a
   changed window path, identify the window operations and companion input the run should cover. A change to
   what the analyzer accepts (a feature name or a validation rule, such as 1.15.0's `hex-literals` token) holds
   no window resource, and a pane-only or catalog-only change does not by itself require this soak. If the host
   code that launches module windows changed, the harness constructs Studio directly, so a pass is evidence
   about the module window, not the host launcher; check the launcher in the real app. When the soak does not
   run, say so in the release notes' Release checks section with the reason, as 1.15.0 did.
   Before 1.0.0, an open-and-close soak found that Companion Studio decoded its sprite sheet again after edits.
   Handles stayed flat and no window remained rooted (`HISTORY-pre-1.0.0.md`, af6dff24e; the committed harness
   came after it, `ISSUES-pre-1.0.0.md`). A later release recorded a false alarm from the committed soak's
   private-byte threshold; four comparison runs passed (N-release-150-01, `HISTORY-post-1.0.0.md`). The 1.14.0
   release deferred its desktop soak. These results informed the owner's December 3 (2026) decision to run the
   desktop soak conditionally. The leak soak above stays on every release.
   `.\tests\module-window-soak.ps1` → expect `RESULT=PASS`. The soak above cannot reach a module window at
   all — it drives the shipped app from outside and the app's churn loop never opens one — so this is the only
   check covering a module's own HWNDs, Bitmaps and decoded sprites. It judges private bytes by their slope over
   every segment (five by default) and handles, GDI and USER on the last segment against the previous one, never
   against a cold start, because the first pass legitimately sets a high private-byte watermark while a sprite
   sheet decodes. Record these numbers too.
5. **Re-run the mutation harnesses if any assertion or guard changed since the last release.** They are
   the only thing that distinguishes a passing gate from a gate that cannot fail, and none of them runs
   in CI (each edits source in place and rebuilds what its cases touch, several times per run:
   `mutate-diagnostics.py` builds the host csproj alone (F402), `mutate-agentflow.py` the module's csproj,
   `mutate-selftest-guards.py` the csproj each case names and the whole fixed set afterwards, and
   `mutate-hardening-guards.py` builds nothing and runs the invariant script under `powershell.exe`; a
   shared runner is the wrong place for them):

   | harness | proves | expect |
   |---|---|---|
   | [`tests/mutate-agentflow.py`](../tests/mutate-agentflow.py) | `--module-selftest=agentflow` is not a rubber stamp | exit 0 |
   | [`tests/mutate-selftest-guards.py`](../tests/mutate-selftest-guards.py) | the host self-test assertions that were previously unfailable | exit 0 |
   | [`tests/mutate-hardening-guards.py`](../tests/mutate-hardening-guards.py) | the source invariants in `runtime-hardening-selftest.ps1` | exit 0 |
   | [`tests/mutate-diagnostics.py`](../tests/mutate-diagnostics.py) | the diagnostic-log guards | exit 0 |
   | [`tests/difftest-prompt-options.py`](../tests/difftest-prompt-options.py) | the C# prompt-option classifier still agrees with the Python reference | `no disagreements` |
   | [`docs/agentflow/agentflow_join.py --selftest`](../docs/agentflow/agentflow_join.py) | the research harness's own splitter, matcher (`WebFetch(domain:...)` included) and privacy cases, and the shipped-semantics `fires()` predicate behind its recall figure | exit 0 |
   | [`docs/agentflow/agentflow_join.py --difftest`](../docs/agentflow/agentflow_join.py) | the Python splitter agrees with the JS original (`ai-acolyte`'s `auto-learn.js`) on every labelled and harvested command; it needs node and that checkout (found beside the main checkout, from a worktree too), and prints DEGRADED and exits 3 rather than passing without them; a disagreement exits 1 | `all N agree with the JS original`, exit 0 |
   | [`docs/agentflow/agentflow_classifier.py --audit`](../docs/agentflow/agentflow_classifier.py) | the option table still covers the INSTALLED Claude Code bundle | `audit OK` |
   | [`docs/agentflow/agentflow_headers.py --audit`](../docs/agentflow/agentflow_headers.py) | the prompt-HEADER table still covers the INSTALLED bundle, so the log names what it pressed | `audit OK` |
   | [`docs/agentflow/agentflow_headers.py --selftest`](../docs/agentflow/agentflow_headers.py) | that audit's bundle extractor works, with no bundle installed | exit 0 |
   | [`docs/agentflow/agentflow_cdp_probe.py --selftest`](../docs/agentflow/agentflow_cdp_probe.py) | the live probe's copies of the two read expressions still match the module: each anchor is looked for inside the read it mirrors, and a change to that read alone is named | exit 0 |

   On Windows, a guarded alternative for the fixed newest 120 eligible Claude transcripts is
   `python -I -S -X utf8 tools/agentbroker/Test-AgentFlowHistoryDiff.py --apply`
   ([helper](../tools/agentbroker/Test-AgentFlowHistoryDiff.py)). Omit `--apply` for metadata only;
   use `--self-test` for ordinary synthetic fixtures. It compares the same Python splitter with
   the verified original JS source, leaves the JS files unchanged, and passes data through local
   memory and stdin without writing a corpus copy. Output contains aggregate counts and mismatch
   indices only. Require `status: pass` and exit 0; an empty corpus, changed or unavailable selected
   file, mismatch, source change or bound refusal is not a pass.

   Both AgentFlow audits read whatever Claude Code is installed, and **neither is a formality**:
   run against 2.1.280 on 2026-09-23 they failed, together, on a bundle that had moved underneath
   tables last verified at 2.1.274. The option audit found `Yes, and use auto mode` and
   `Send feedback and keep planning` unclassified; the header audit found a shape that logged as
   "an unrecognised prompt". Both defects land on the LOG rather than on what gets pressed — the
   plan prompt those options belong to has no approve-once row and was never pressable — but both
   made the module describe its own behaviour wrongly, in the file SUPPORT.md asks users to attach
   to an issue. Neither had any other symptom. An audit that has never failed is the one to
   distrust; these have.

   **EXIT CODE, NOT A COUNT, AND THAT IS A CORRECTION.** This table used to name an exact
   figure per harness -- `23/23 fired.` and so on. On 2026-09-22 `mutate-agentflow.py` reported
   **80/83**, and the documented number was **23**: it had drifted by sixty cases and nobody
   noticed, so comparing against it would have flagged nothing. A hand-maintained duplicate of a
   fact the machine already knows will eventually contradict it, and then it is worse than
   absent, because it looks like a check.

   Every harness already returns non-zero unless every case fires, so the exit code is the
   authority and cannot go stale. Read the printed ratio for information; judge on the exit code.

   ⚠ **A NO-OP IS NOT A PASS EITHER.** When a harness prints `NO-OP (pattern matched 0 times)` it
   means the source it mutates has MOVED and that guard is no longer being tested at all -- a
   silent loss of coverage rather than a failure. Three cases here were NO-OP on 2026-09-22
   because that day's work renamed a tray string, replaced a constant with a user setting, and
   moved a call site. Re-point them at the current source and confirm each one FIRES; a
   re-targeted case that still does not fire is a real gap.

   The two `--audit` rows are not mutation suites and are cheap, but they belong in the same step: the
   classifier is what decides whether AgentFlow presses a button, its table is transcribed BY HAND
   from a bundle that auto-updates underneath us, and `--audit` is the only thing that notices a new
   option string. An unclassified option is not a cosmetic gap -- one of them refuses the whole
   prompt, which is the designed behaviour, so the module silently stops approving anything until
   the table is updated.

   A clean `0/N fired` is a red flag and never a result — it usually means the harness rebuilt the wrong
   project, which is why each case names its own csproj and asserts the artifact's timestamp advanced.
   Three of these four had **zero inbound references from anywhere in the repo** until 2026-09-17, which is
   how `tests/runtime-resource-soak.ps1` once got deleted as "an unreferenced script" three hours after CI
   stopped calling it, leaving the only leak gate unrunnable. This table is the reference.

   **Run each one WHOLE, not the cases you touched.** Measured 2026-09-18: running
   `mutate-agentflow.py` in full at the end of a session reported 14/23, because
   `TreatWarningsAsErrors` had been turned on for module projects that morning and nine of its
   mutations disable a line with `if (false)`, which is CS0162. Hours of per-case runs had all
   looked green. The counts above are the numbers a whole run must print.

   A whole guard suite may run as a verified union of isolated shards using
   `pwsh -NoProfile -File tools/agentbroker/Invoke-MutationShards.ps1 -Commit <full-commit> -Shards 4 -MaxParallel 2`.
   Select `-Suite AgentFlow` for that module's complete inventory; the default is `Guards`.
   Commit the final source first. The controller pins every worktree to that commit, validates the complete
   inventory and disjoint global case indices, builds all modules before each shard's full baseline,
   checks every verdict and final rebuild, and requires tracked source and the exact mutation-target
   file hashes to remain unchanged afterward. Across simultaneous invocations, keep at most two heavy
   workers running in total, for example `-MaxParallel 1` for each of two suites.
   Logs and worktrees are retained. Only the two explicitly named physical-key cases may be withheld;
   a failed baseline, missing case, changed inventory, no-op, broken mutation or survivor fails the run.
   `-SelfTest` checks the controller without creating worktrees or starting processes.

   Mutation subprocess output is captured as bytes and decoded strictly as UTF-8, with a lossless Windows
   code-page fallback for legacy diagnostics. Verdict marker files remain strict UTF-8. Repeat the shared
   infrastructure checks with `python -X utf8 -m unittest discover -s tests -p test_mutation_*.py`.

   Every count was measured on 2026-09-17, and running them is what found the reason to write this
   step down: `mutate-diagnostics.py` came back **19/20**, because one case had searched for a log line
   that was rewritten in 1.1.1. It printed `NO-OP pattern matched 0 times` every run, honestly, to nobody.
   A mutation suite that is not itself run rots into a suite that reports more coverage than it has.
6. **Walk the live smoke script** below. Everything above is a self-test: it proves invariants, not that the
   app still works. This is the class of check that caught the S6p2 UI, a stale install being debugged as if
   it were current, and the OCR mojibake — none of which any automated gate noticed.
7. Tag and push: `git tag vX.Y.Z && git push origin vX.Y.Z`.

## Installer shutdown checks

Run `pwsh -NoProfile -File tests/Test-InstallerCompilerEnvironment.ps1` to check
bounded compiler setup and caller environment restoration, then
`pwsh -NoProfile -File installer/build-scoped-shutdown.ps1 -Tests -VerifyReproducibility`,
then `pwsh -NoProfile -File tests/Test-InstallerShutdown.ps1 -SkipBuild`. Both build and
release CI run these checks before packaging. They verify the native x64 helper's
system-only imports, absent CLR dependency, reproducibility, policy assertions and
owned synthetic process shutdown. Building requires existing MSVC/Windows SDK
tools, without adding a runtime prerequisite to the installed MSI.

`tests/Test-IsolatedMsiLifecycle.ps1` defaults to building unique synthetic MSI
fixtures and validating their tables. Its explicit Apply mode requires fresh
public-image preflight evidence and exercises isolated upgrade, repair, rollback
and uninstall. It does not qualify the full .NET host or replace the real N-1
upgrade smoke. Keep all portable/test companion instances closed throughout the
first upgrade from a historical MSI whose cached uninstall still has the old
basename-wide shutdown action. See [installation-scoped shutdown](installer-scoped-shutdown.md).

## Live smoke script

**It lives in [`SMOKETEST.md`](../SMOKETEST.md).** Install the built MSI over the previous version (never
onto a clean machine only, since the upgrade path is the one users take), then walk it.

Sections A through E are the 12-minute Core pass and catch the class of bug that has actually shipped;
do at least those before every tag. The rest is worth a full pass when the release touches those areas.

The ten-row table that used to sit here was replaced in 2026-09-02 because it had not grown with the
product: it predated companions climbing, jumping, gripping windows, multi-monitor pinning, fullscreen
stand-down, per-companion speech routing and the update check, so a green pass over it said almost nothing about
a modern release. `SMOKETEST.md` also carries a regression watchlist naming each bug that reached users and
the row that would have caught it.

[`release.yml`](../.github/workflows/release.yml) then builds the portable ZIP + MSI, writes
`SHA256SUMS.txt`, and publishes them on the GitHub release for that tag.

## Modules are a separate publish

Modules do **not** ship with a release. `modules-dist/` is served off `master` via raw.githubusercontent, so
**merging to master is the module publish** — it reaches every existing user with no tag involved. Use:

```powershell
.\packaging\New-ModulePublish.ps1 -ModuleId <id> -Commit
```

It builds, zips, updates `modules-dist/modules.json`, commits, regenerates `catalog.json` and verifies, in the
one order that works: the catalog records the SHA-256 of the **committed** git blob, so the zip must be
committed before the catalog is generated. It refuses to continue otherwise.

Sequencing that matters when a module needs a new host: publish the module only **after** the host release it
declares in `MinHostVersion` has shipped, or the catalog offers users a module their host correctly refuses.
That is why Companion Studio 1.1.0 was published after `v1.4.6`, not with it.

A commit under `src/DesktopAICompanion.ModuleKit` makes every module zip stale for the freshness check (ModuleKit
ships inside every zip), so it needs every module republished. Do not expect that republish to reproduce the zips
already published. ModuleKit and each module's own assembly carry the commit in their version stamp (the version, a
plus sign and the commit), so a build at a later commit makes other bytes even when no code changed. What was measured
for N-fulltier-1123-06 (2026-11-27) is narrower: at one revision, a plain `dotnet build -c Release` and a shipping
build of Contracts hash equal. ModuleKit's half of that change is held until the next AgentBroker payload release,
because it would stale every zip, agentbroker.zip included. So at a republish, compare the actual artifacts: for each zip,
list the entries whose bytes differ from the zip it replaces (`git show origin/master:modules-dist/<id>.zip`) and
account for each before merging. ModuleKit or the module's own assembly differing by its stamp is expected; a
third-party assembly or any other entry that changed is a real change to read.

## Before landing a lane

A lane is a branch of work landed onto `master` by someone other than its author. Before it lands:

1. Run all five pattern checks, not only those of the harnesses the lane edited: `mutate-selftest-guards.py`,
   `mutate-hardening-guards.py`, `mutate-offline-scripts.py`, `mutate-agentflow.py` and `mutate-diagnostics.py`,
   each with `--check-patterns`. A product edit can stale an anchor in a harness the lane never opened (324d1e97
   staled a `mutate-diagnostics.py` case through `StartUp.cs`). Record each one's exit code and its
   `N cases, 0 not matching exactly once.` line, and the offline runner's `PASS: N offline script checks.` line,
   in the hand-back, one harness per line, so a missing result is visible to a mechanical check
   (N-lanes-all-harness-patterns-01).
2. When the lane changes a fixture or check body in a window suite and that check can run without a window, run
   the actual check body windowlessly: load the rebuilt assembly containing the check in PowerShell 7 and invoke
   the check method, then require the expected PASS on the fixed build and the expected failure label on a
   targeted mutant of the fixture. W's local release legs passed without running its transient checkpoint check
   bodies, whose Duration was a literal that never ran; hosted CI first exposed the defect, and a windowless run of
   the same check bodies then reproduced it, with its mutants, before the W3 push
   (N-ci-window-check-windowless-repro-01). Checks that need a real window stay with hosted CI.

> The former enterprise release process — reproducible double-builds, SBOM/SPDX, code signing, and
> source-rights / pack-rights evidence gates — was retired in favor of this lean hobby-grade flow.
> Provenance for bundled third-party content is documented in
> [`../THIRD_PARTY_NOTICES.md`](../THIRD_PARTY_NOTICES.md), not gated.
