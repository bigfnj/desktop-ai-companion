# Proposal for grading random draws in scripts

Status is open for joint review by the converter, oracle, host and comparer owners. The current contract defines a script draw as `script:<refKey>#<attribute>#<k>`. The element reference identifies the source XML element, the attribute uses its source spelling, and `k` is the one-based position of the direct `Math.random()` call within that attribute in source order. The separate `occurrence` counts draws actually executed across all companions. [Parity contract, sections 2 and 9](CONTRACT.md).

The synthetic scenario `S-mute-draw-proof-01` exposes the missing information. The oracle installs one Nashorn callback that passes the string `script` for every script draw. In directed mode the Java runner raises `V1_RNG_SCRIPT_SITE_UNATTRIBUTED` before recording the draw. The host can locate a direct call within an emitted expression, but conversion may combine or move expressions. The host currently reports the mascot type and emitted attribute. [Synthetic scenario](scenarios/make_packs.py), [Java callback](oracle/draft/DraftParityHooks.java), [directed runner](oracle/V1ScenarioRunner.java), [host script context](../../src/dotNet/Shimeji/TickRuntime.cs).

## Proposed changes

1. At Java expression preparation, retain the source element reference and XML attribute spelling. Identify each direct random call by its syntactic position. At evaluation, attach that position to the draw without adding an evaluation, changing JavaScript receiver semantics or consuming a tape value. The implementation needs a defined unresolved outcome for indirect calls and dynamic code.
2. Specify a successor to parity map/3. For each emitted expression, map its direct calls to the originating element, attribute and source ordinal. Include guards merged from different XML elements, parameters moved onto a reference, and calls originating in a cached binding. The validator must check the emitted call positions and require an unambiguous source location. Preserve the existing interpretation of maps 2 and 3.
3. Have the host resolve a draw through the member that owns its compiled program. A transform can replace the mascot's current type while an existing program still has its original owner. A missing position needs an explicit unresolved result. The comparer may grade site equality only after both producers establish the source locations. Preserve the contract's precedence for run status, unexpected draws, exhaustion and draw-count disagreement.

## Synthetic acceptance cases

| Fixture | Expected observation |
|---|---|
| One attribute contains two direct calls and the first branch is skipped | The first executed draw has global occurrence 1 and source ordinal 2. |
| Parent and child guards both contribute a call to one emitted expression | Both source attributes retain ordinal 1 under their own element references. |
| A reference supplies a random parameter to an action, which reads it twice | The recorded key names the reference's attribute. The draw count follows the source cache behavior. |
| A transform or cached evaluation holds a program from another member | The draw identifies the program's source member. |
| A draw cannot be attributed in one producer | The directed comparison records the applicable unresolved outcome. A destination node or default ordinal cannot qualify it. |

For each eligible case, compare the exact order of calls, draw values, global occurrences and resulting states in both runtimes. Repeat with intermediate trace output disabled to check that observation adds no draw or evaluation. Negative controls should exchange an attribute reference, use executed order for the source ordinal, remove one contributor to a merged guard, and substitute the mascot's current type for the program owner. Joint review must settle the map fields, the Java observation method and the unresolved-case result before implementation.
