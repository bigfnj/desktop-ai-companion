# Script draw provenance

Trace/2 records a script draw as `site: "script:draw"`. A producer declaring `scriptSites: 1` identifies a direct call by its original XML element, attribute spelling and one-based source ordinal. The separate `occurrence` counts executed draws across all companions. A missing capability or unresolved call leaves site comparison pending after the earlier run and RNG checks. Map/4 binding and the qualification requirements are specified in [contract section 12](CONTRACT.md#12-script-draw-provenance-and-mute-behavior-v15).

## Running the Java fixtures

Generate the synthetic packs with `scenarios/make_packs.py` in a private output directory. Run the oracle's usual `Draft` action against the pinned source archive. The `ScriptSites` action accepts the same private cache, output, JDK and data roots as `V1`. Pass the generated directory as `-SharedRoot`. It compiles one runner, executes the five fixtures in four modes, and writes a results file alongside the traces. The usual `Bridge` action runs fixed Java 8 checks for script frames, aliases, computed calls and source-sensitive programs. [Scenario generator](scenarios/make_packs.py) · [Oracle launcher](oracle/Invoke-Oracle.ps1) · [Java checks](oracle/ScriptDrawObserverTest.java)

| Scenario suffix | Observation |
|---|---|
| `skip` | The first draw has occurrence 1 and source ordinal 2. |
| `guards` | The group and child guard have equal expressions and different XML references, each with ordinal 1. |
| `reference` | The guard and Mute read the reference's cached Sound. One tape draw supplies the clip. |
| `retained` | Beta holds a sequence defined by Alpha. The draw after the transform names Alpha's Sound. |
| `unresolved` | A dormant read of `mascot.stack` makes the Java observer preserve the original program and filename. The converter accepts the direct call and warns that the dormant property is absent. |

Each suffix belongs to a scenario named `S-script-sites-<suffix>-01`. For a single V1 control, `-NoScriptSites` prepares the original program and omits the capability. The four-mode action binds both attribution modes to the same runner and source-action JAR. [Java observer](oracle/draft/ScriptDrawObserver.java) · [Source parser](oracle/draft/script-draw-grammar.js) · [Four-mode action](oracle/prove_script_observation.py)

## Checking a producer's four traces

The offline gate runs the script-site comparison and observation-verifier unit tests through `python comparer/compare.py --self-test`. These checks use synthetic trace records and need only Python. [Comparer self-test](comparer/compare.py)

Pass five paths to `python prove_script_observation.py` in the oracle directory. Supply the scenario first, then the traced and trace-off outputs with attribution enabled, followed by the traced and trace-off outputs with attribution disabled. The verifier checks each trace-off result against the physical event bytes, final states and draw totals. It then compares the ordered records from the two full traces, allowing only the two provenance fields on script draws to differ. Joint qualification also requires the host map-binding controls and an actual cross-runtime grade. [Observation verifier](oracle/prove_script_observation.py) · [Directed proof controls](oracle/test_script_observation.py)
