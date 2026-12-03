# Plan: C# support

Extend fsharp-ballast so it measures Abstractness, Instability and Distance from the Main Sequence for C# projects, and for solutions that mix C# and F#. The metrics, reports and CLI stay the same. What changes is how declarations and dependencies are found.

This continues `instructions.md`. Its milestone numbering continues from 8.

## 1. Goals and non-goals

Goals:

- C# projects in `.sln`, `.slnx` and `.csproj` inputs are analysed with the same metrics, levels, reports and exit codes as F#.
- In a mixed solution, a dependency between a C# and an F# declaration counts like any other.
- The F# behaviour and its 129 tests stay unchanged.

Not in scope: Visual Basic, cross-language analysis of reflection, and source generators beyond what section 5 describes.

## 2. Design decisions

| Topic | Decision | Reason |
| --- | --- | --- |
| C# analysis source | Roslyn semantic model, `Microsoft.CodeAnalysis.CSharp.Workspaces` 5.9.0 | The C# equivalent of FCS: it sees declared symbols, not compiled IL. |
| Loading C# projects | `MSBuildWorkspace` from `Microsoft.CodeAnalysis.Workspaces.MSBuild` 5.9.0, one project at a time | It resolves references, analysers and source generators correctly. Version 5.9.0 evaluates projects in an out-of-process build host, which should keep it apart from Ionide's in-process MSBuild (spike item 1). |
| Finding projects | Keep Ionide for listing a solution's projects, test-project detection and restore. Send `.fsproj` to FCS and `.csproj` to Roslyn | One place decides what is in the solution, and `.slnx` already works there. |
| Pipeline shape | Each language produces language-neutral `Declaration` and `Edge` values, then the extractions are merged before `Metrics.calculate` | `Ballast.Core` and the reports stay untouched, and classification moves next to the language that knows the symbols. |
| Declaration identity | The existing `DeclarationKey`. For C#: assembly name; containing namespace and containing types' `MetadataName`s as `Path`, or `global` when there are none; and `MetadataName` as `Name` | The spike confirmed these keys equal the ones FCS builds for the same C# types (section 8, item 3). |
| Mixed solutions, F# referencing C# | Compile the referenced C# project with Roslyn to an in-memory, metadata-only assembly, and give it to FCS as a referenced project | Keeps the "restore, never build" promise (spike item 4). |
| Mixed solutions, C# referencing F# | Compile the referenced F# project with FCS (`--refonly`) into a temporary folder, and give it to Roslyn from memory. Done 2026-12-03 | Roslyn needs F# metadata. Compiling to a temporary folder keeps the project's own `bin` and `obj` untouched. |
| Profile names | Rename the `fsharp` profile to `functional`, keeping `classic`. Decided 2026-11-10 | "fsharp" reads oddly on C# code, and the tool is unpublished, so no scripts depend on the old name. |

## 3. Architecture changes

```
.sln/.slnx/.fsproj/.csproj
   -> Load       Ionide: restore, list projects, drop test projects
        -> .fsproj  FCS:    check -> extract -> classify  -> Declaration, Edge
        -> .csproj  Roslyn: compile -> extract -> classify -> Declaration, Edge
   -> Merge      union of declarations and edges, filtered to the analysed set
   -> Metrics    unchanged
   -> Report     unchanged
```

- The Roslyn code lives in `Ballast.Analysis` beside the F# code, decided on 2026-11-10. A separate project would have needed `Pipeline` moved into `Ballast.Cli` to avoid a circular reference, and both are packed into the same tool anyway.
- Every executable that references `Ballast.Analysis` must repeat the `Microsoft.Build.Framework` reference with `ExcludeAssets="runtime"`, because the exclusion does not flow to referencing projects.
- `SymbolExtractor.LocatedDeclaration` currently carries an `FSharpEntity` for `Classifier` to read. Classification moves into each language's extraction, so that `Extraction` contains `Ballast.Core.Declaration` directly.
- The rule "drop edges to targets outside the analysed set" moves from each extractor to the merge step, because only after merging is the whole analysed set known.

## 4. C# declarations and classification

A declaration is every named type in source: class, struct, interface, enum, delegate, record class and record struct. Nested types are separate declarations, as types nested in F# modules are. A partial type is one declaration, because Roslyn gives all its parts one symbol.

| C# construct | Detection | In `Nc`? | `functional` | `classic` | `IsData` |
| --- | --- | --- | --- | --- | --- |
| Interface | `TypeKind.Interface` | Yes | Abstract | Abstract | No |
| Abstract class | `IsAbstract`, not `IsStatic` | Yes | Abstract | Abstract | No |
| Delegate | `TypeKind.Delegate` | Yes | Abstract | Concrete | No |
| Record whose properties are all delegates | `IsRecord`, every positional property is a delegate type | Yes | Abstract | Concrete | Yes |
| Other record class or record struct | `IsRecord` | Yes | Concrete | Concrete | Yes |
| Enum | `TypeKind.Enum` | Yes | Concrete | Concrete | Yes |
| Static class with at least one member | `IsStatic` | Yes | Concrete | Concrete | No |
| Static class containing only nested types | `IsStatic`, no members | No | Not counted | Not counted | No |
| Other class or struct, including attributes and exceptions | Otherwise | Yes | Concrete | Concrete | No |
| Synthesised `Program` for top-level statements | Containing type of the entry point | Yes | Concrete | Concrete | No |

The static-class rows mirror F# modules. `using` aliases such as `using Clock = System.Func<DateTime>;` are not declarations, so unlike F# abbreviations they are never counted.

Locations:

- `NamespacePath` is the containing namespace, or `<global>`.
- `ModulePath` is used by `--level module`. It is the outermost containing static class, and a static class is its own module. Other types have none, so they stay in their namespace's component.

## 5. C# dependencies

A dependency's source is the innermost type declaration around the syntax node, found by walking `Ancestors()`. Code outside any type, meaning top-level statements, belongs to the synthesised `Program`. C# needs no equivalent of the F# scope index.

| Syntax | Target |
| --- | --- |
| A type name anywhere: declarations, base lists, generic arguments and constraints, `typeof`, `nameof`, casts, patterns, attributes | The named type |
| A member access, invocation, object creation or property pattern | The member's `ContainingType` |
| An extension method call | The static class that declares the method, from `ReducedFrom` |
| An enum member | The enum |
| `var` locals, lambda parameters, deconstruction and pattern variables | The named types in the symbol's type, walked through generic arguments, arrays, pointers and tuples (the same idea as the F# `FullType` walk) |
| `using` directives, including `global using` and `using static` | Ignored, as F# `open` is |
| Type parameters, locals, `dynamic` | Ignored |
| `<see cref>` in documentation comments | Ignored. A comment is not a dependency |

Also:

- **Generated code:** syntax trees from source generators, files under `obj`, and files marked `<auto-generated>` are not analysed and declare nothing. Edges to types declared there are dropped, as framework edges are.
- **Implicit calls:** symbol information on syntax misses members the compiler calls without the source naming them. Milestone 15 adds user-defined implicit conversions (`GetConversion`), `foreach` enumerators (`GetForEachStatementInfo`), `await` awaiters (`GetAwaitExpressionInfo`), collection initialiser `Add` methods (`GetCollectionInitializerSymbolInfo`) and deconstruction (`GetDeconstructionInfo`). These semantic-model helpers answer each case directly, so the `IOperation` tree is not needed. Operators were already covered, because symbol information for an operator expression is the operator method. LINQ query clauses and pattern-based `Dispose` are still not seen.
- **Framework:** `FSharp.Core` and reference-pack assemblies never count, as now. NuGet packages count only with `--include-external`.

## 6. Mixed solutions

- **Cross-language keys:** an F# use of a C# type produces a key from FCS (`AccessPath` and `CompiledName`), and the C# declaration produces a key from Roslyn. They must be equal, or the edge is dropped as external. Milestone 14 tests this for namespaced, nested and generic types.
- **F# referencing C#:** emit the C# project with `EmitOptions(metadataOnly: true)` to a memory stream. Add it to the F# project's referenced projects as a `PEReference` whose `DelayedILModuleReader` is named with the C# reference-assembly path already in the F# `-r:` options. The spike confirmed this works with nothing built.
- **C# referencing F#:** `ProjectLoader.check` handles projects in dependency order. An F# project that C# needs, directly or through others, is compiled with `--refonly` to a temporary folder. In Roslyn, its image replaces the F# project reference and any out-of-date built file. `Extraction.resolveGenerated` points uses of a union's generated case classes at the union.

## 7. Milestones

Build each one test-first at seams agreed before the tests, as before.

**9. Spike. Done 2026-11-10.** A throwaway program checked every assumption in section 8 against small C# and F# fixtures and a generated 20-project C# solution. Results are in section 8, and this plan has been updated to match.

**10. Language-neutral pipeline. Done 2026-11-10.** `SymbolExtractor.extract` returns a `Ballast.Core.Extraction` of classified `Declaration` values and every non-framework edge, NuGet included. `Classifier.classify` now takes an `FSharpEntity`. The new pure `Extraction.merge` in `Ballast.Core` unites extractions and drops self-edges, duplicates, and edges whose target is undeclared, keeping external-package targets only with `--include-external`. It has 4 tests on hand-built inputs. All 129 earlier tests pass, with only their input-building helpers changed.

**11. C# loading and checking. Done 2026-11-10.** `ProjectLoader.load` accepts `.csproj` files and returns a solution's C# project paths beside the F# options. `ProjectLoader.check` returns a `CheckedSolution` holding the F# results and the Roslyn compilations. C# errors become `CompilationFailed` with file, line and error id, and nothing is built. Tested with fixtures for a C# project, a C#-only `.slnx` with a project reference, a mixed solution, a C# type error, a malformed C# project, an unrestored C# project and an empty solution. Until milestone 12, C# projects compile but contribute no components. The packed tool was checked end to end on the same fixtures.

**12. C# extraction. Done 2026-11-10.** `CSharpExtractor.extract` returns declarations and edges from Roslyn compilations, and the pipeline merges them with the F# extraction. It is tested on a `CSharpDependencies` fixture with one source type per row of section 5, plus partial, nested, file-local and static-class types, top-level statements, an auto-generated file, the implicit-usings file under `obj`, and six cases that must create no dependency. A CLI test checks a C# solution's metrics end to end. Every C# declaration is `Concrete` with `IsData` false until milestone 13. A C# component's project name is the compilation's assembly name. Roslyn binds the `var` keyword to the inferred type, so symbol information alone covers `var`, while lambda parameters need the declared-type walk.

**13. C# classification. Done 2026-11-10.** `CSharpExtractor` classifies each declaration by the table in section 4, tested with one fixture declaration per row under both profiles. The fixture adds harder variants: a class with only virtual members (concrete), a record of a custom delegate type, an empty record, a record whose delegates are body properties rather than positional (concrete), and an abstract record (abstract, and still data). The `fsharp` profile is renamed `functional`, which is the default, and `--profile fsharp` is now rejected. The internal names `Profile.FSharp` and `FSharpAbstraction` are now `Profile.Functional` and `FunctionalAbstraction`, and the README and `instructions.md` use the new name.

**14. Mixed solutions. Done 2026-11-10.** `ProjectLoader.check` now compiles C# first, emits each compilation as a metadata-only image in memory, and hands it to FCS under the path in the F# project's `-r:` options, so nothing is built. The `MixedLayered` fixture, an F# project using a C# interface and record, reproduces its hand-calculated table through the CLI, which proves both the in-memory reference and the cross-language keys. `ProjectLoader.load` fails when a C# project references an F# project, naming both, even if the solution has been built. C# errors are now reported before F# errors, since C# is compiled first.

**15. Implicit C# dependencies. Done 2026-11-10.** The C# extractor finds implicit conversions, `foreach` enumerators, `await` awaiters, collection-initialiser `Add` methods and deconstruction through Roslyn's semantic-model helpers, as section 5 now describes. It is tested on a `CSharpImplicit` fixture where each source gets its instances from a factory, so the target is reached only through the implicit call. 6 of the 8 cases failed before the change. The binary and unary operator cases already passed.

**16. CLI, reports and README. Done 2026-11-10.** The usage text accepts `.csproj`. The package description and tags mention C#. The README covers C# input, mixed solutions, C# classification and C# dependencies, plus C# limitations: LINQ query syntax, pattern-based `Dispose`, C# referencing F#, and project names taken from assembly names. A `CSharpLayered` fixture reproduces the Layered table under `--profile classic` as JSON, table, CSV and HTML, and stays out of the Zone of Pain under `functional` because its Domain is pure. The tool keeps the name `fsharp-ballast`. The packed tool was checked end to end on the C# and mixed fixtures.

**17. Real-world validation. Partly done 2026-11-11: library only.** Run on a C# library, a C# application and a mixed solution, spot-check about 20 edges each, and record time and memory. Running other repositories' builds needs your approval, as it did for milestone 7. Acceptance: no crashes, and every wrong-looking edge is explained or fixed.

- Ardalis.GuardClauses (library, `GuardClauses.sln` without tests, commit 61dde6c), 2026-11-11: no crash, 105 declarations and 59 edges. Time and memory were not recorded, because only the edge dump ran. Most declarations are a vendored `ThirdParty/JetBrains.Annotations.cs`, which is source in the project, so it is rightly counted. All 5 edges outside it and 4 sampled inside it were correct. `[NotNull]` in the guard code resolves to `System.Diagnostics.CodeAnalysis`, so it is external and adds no edge to the JetBrains copy. The settable named-argument properties of those attributes were reported as mutable state, which was a false positive, fixed: attribute classes in F# and C# no longer report mutable state.
- Ardalis CleanArchitecture v10.1.1 (application): restore fails with a clear message, NU1902 raised to an error by the project's own `TreatWarningsAsErrors` for packages with known vulnerabilities. Turning off `NuGetAudit` in the local copy was blocked by the permission system, so this was left.
- eShopOnWeb (application) and the BenchmarkDotNet F# samples, which reference its C# projects (mixed): cloned, but not run because the permission system blocked the runs. These two remain open.

## 8. Spike results

Run on 2026-11-10 with FCS 43.12.201, Ionide.ProjInfo 0.75.3 and Roslyn 5.9.0 on SDK 10.0.114, against fixtures that had been restored but never built.

| # | Assumption | Result |
| --- | --- | --- |
| 1 | Roslyn and Ionide can load MSBuild in one process | Confirmed, but only with a fix. Roslyn's packaged `Microsoft.Build.Framework` 18.0.2 shadowed the SDK's copy and Ionide crashed with a `TypeLoadException`. Referencing that package with `ExcludeAssets="runtime"` makes both use the SDK's MSBuild. |
| 2 | Restored projects open without another restore, and `WorkspaceFailed` detects failures | Partly. Projects open and C# errors arrive with file, line and id, such as CS0029. But `WorkspaceFailed` never fired, even for an unrestored project, which still compiled. Restore detection must stay in our loader, whose assets-file check already covers `.csproj`. A malformed project is caught by restore and Ionide before Roslyn sees it. |
| 3 | FCS and Roslyn produce equal keys for C# types | Confirmed for namespaced, nested, generic and nested-in-generic types, using `MetadataName` for the type and its containing types. The one difference: FCS gives `global` as the path for the global namespace, so the C# key must use `global` too. |
| 4 | A Roslyn metadata-only image can be an in-memory FCS reference | Confirmed: the F# project type-checks against the C# library with 0 errors, against 14 without the image, and nothing is built. Ionide adds no referenced project for a `.csproj`, only a `-r:` option for the C# reference assembly (`obj/.../ref/X.dll`). The in-memory reader must be named with exactly that path, with no extra `-r:` option. |
| 5 | Cost for about 20 C# projects is in line with F# | Better than F#. 20 chained projects, 19,380 lines and 143,960 symbol lookups took 50 s in total, with a 352 MB peak. Of that, 24 s was Ionide listing the projects and 14 s Roslyn opening them. The F# equivalent took 81–87 s and 2.1 GB. `MSBuildWorkspace.OpenSolutionAsync` also opened the `.slnx` file directly. |

Corrections the spike forced:

- Pin `Microsoft.Build.Framework` 18.0.2 with `ExcludeAssets="runtime"` in `Directory.Packages.props`, beside the Roslyn packages. Without it, the tool crashes as soon as it loads a project.
- The C# key uses `global` as the path for types in the global namespace.
- Each C# project's documents include generated files under `obj`, such as `GlobalUsings.g.cs`, so the filter in section 5 is needed from milestone 11.
- In mixed solutions, the in-memory image replaces the reference-assembly path found in the F# project's `-r:` options.

Not tested in the spike, and left to milestones 11 to 14: source generators, `file`-local types, top-level statements, multi-targeted C# projects, and C# projects that reference F# projects.

## 9. Decisions for you

- **C# referencing F#.** Decided on 2026-12-03: supported, by compiling the F# project to a temporary folder.
- **Profile names.** Decided on 2026-11-10: the profiles are `functional` and `classic`.
- **Tool name.** The tool is called `fsharp-ballast`. Keep it, or rename it once it measures C# too.
