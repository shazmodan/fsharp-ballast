# 3. Compare a change with its base by facts, not by scores

Date: 2026-12-23

## Status

Accepted as a report that somebody asks for. Not as a gate: see the trial below.

## Context

The tool should tell an author, often a coding agent, what a change made worse, also in code that was bad already. Comparing the metrics before and after does not do that well:

- A, I and D depend on who calls whom, so a new caller changes the numbers of a component that nobody edited.
- Abstractness goes up with every interface, needed or not. E goes down with every pure type, while the side effects stay.
- A module is effectful or not. Going from one function that reads files to ten changes nothing.
- In a component with two declarations, one more moves every ratio a lot.

## Decision

- `--facts <file>` writes the declarations, effects and dependencies of a solution. `--compare <file>` reports what is new since then. The tool does not read git; its caller analyses both versions.
- An effect belongs to a member: the owner, the member and the kind of effect are its identity, never its line. The kind of an API use is the type, such as `System.IO.File`, so a second use of the same type in the same member is not new.
- **BAL001**: a new effect in a component that others depend on. **BAL002**: a new dependency on code in another component that uses an effectful API, from a component that others depend on. Mutable state of the code that is used does not count here: every class with a settable property has it, and using data is no side effect. So a new call to a module that changes a global variable is not seen, only the variable itself when it is new. It is reported at the caller. **BAL003**: a new abstraction that nothing uses, always a note. **BAL004**: code that is not analysed. A warning, except for a new test project that no analysed code depends on, which is a note.
- An effect counts whatever its declaration is classified as. An abstract class, a record of functions or a module without members can have code too. For those, only calls count, not types in signatures or signs of effects, because those are what a port looks like.
- Code in a component that nothing depends on is the edge of the program. Effects belong there, so neither BAL001 nor BAL002 applies to it. For BAL002 this goes further than the first plan, which would have reported every program entry point.
- The metrics count everything in namespaces such as `System.IO` as effectful. At a line that would be wrong for types that only work in memory (`StringWriter`, `MemoryStream`, exceptions, enums), so the facts leave a short list of them out. `Stream`, `TextReader` and `TextWriter` are on it, because they only pass on what other code opened, and opening is reported.
- Uses of effectful APIs and mutable state are certain. Returning unit or a task, and taking unit, are only signs: they are notes, and are left out for a member that has a certain effect too.
- A declaration that is gone and a new one count as the same when the name is the same and there is one of each, or else when their effects and the names of their dependencies are the same. When several fit, none is matched, and what they have is a note. A dependency on new code counts as moved too, when it replaces one on code that is gone and that used one of the same APIs. An effect that disappeared from one place and appeared in another is a note, and so is a dependency. Each one that disappeared accounts for at most one new one, so removing an effect does not excuse others. Neither applies to code that moves from the edge into a component that others depend on: that is worse, although the code is old.
- Files that call themselves generated, files in `obj` and projects that call themselves test projects are left out of every analysis. The author of a change controls that, so the comparison names them (BAL004). A file is only left unnamed when it declares nothing, as those that the SDK writes to `obj`; its name and its folder do not matter. Output of source generators, which is on no disk, is not named either.
- Two projects with the same assembly name that declare the same type cannot be told apart, so `--facts` refuses them.
- Names in the output cannot give commands to a build log of Azure Pipelines or GitHub Actions: `##` is escaped in JSON and SARIF and broken up in text, and no line of text starts with `::`.
- The facts file is read strictly. Missing facts would look like new code, or hide it, so anything unexpected is an error, also a file that was made with another `--level`, `--include-tests`, `--configuration` or `--framework`.
- Options that only mean something for a report, such as `--min-score`, are refused with `--facts` and `--compare`, so that nobody relies on a gate that is not active.
- Warnings do not change the exit code, unless `--fail-on-warning` is given.
- The metrics, the zones, the balance score and the reports are unchanged, with one exception. F# source files with another extension than `.fs` in lower case, such as `.FS` and `.fsx`, were skipped without a word. Now they are analysed, in reports too, so the numbers of a project with such files change.

## Consequences

- An effect behind a call to code that was not analysed, such as a NuGet package, is not seen. Neither is one behind a call into another component further down: only the direct dependency counts.
- The advice in the findings never says to add an abstraction, because that can be done without improving anything.
- What BAL004 named once is old in the next comparison. Effects that are added later to a file that calls itself generated are not seen, so a person has to look at the first warning.
- Whoever controls the facts file of the base decides what is new. A gate has to make that file itself, from the base commit.
- Facts files have a format version. A change of what the extractors find also needs a new one, because old facts would then differ from new ones without a change of the code.

## Trial

The comparison ran on past merges, 20 each of agent-gates and Sightlines and 7 commits of a fork of Fantomas. The bar for a gate step, set before, was that at least 80 % of the warnings are useful.

- 49 warnings and 20 notes in 47 comparisons. No comparison failed.
- 2 warnings were clearly useful: a renderer that began to write files itself. 7 more could be argued for. That is 4 %, or 18 % at best.
- 23 warnings were about the command-line project of Sightlines, which only its tests depend on. Those tests do not call themselves a test project, so they counted as a component that depends on it. Without these it is 35 % at best.
- Most others were right about the effect and wrong about the advice: code whose purpose is to run git or to find a folder got another function that does so.
- Reporting only the first effect in a component would leave 2 warnings, both about a file that is shared by two programs, and would miss the renderer.

Whether an effect is in the wrong place depends on what a component is for, and the facts do not say that. A gate would need the author to declare it, for example a list of components that have to stay pure.
