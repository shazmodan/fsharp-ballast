# 2. Score each project once in a repository's balance score

Date: 2026-12-14

## Status

Accepted. Resolves issue #12. Supersedes the "counts once for each" part of [ADR 0001](0001-balance-score.md).

## Context

In Azure DevOps mode, a repository's balance score was taken over the components of all its analysed solutions. A project in several solutions counted once for each, which gave it extra weight. Keeping the first component with each name would not work. Two different projects can have the same assembly name, such as two `Common` projects in a monorepo. And a shared project's numbers differ between solutions, because Ca counts only dependents inside the analysed solution, so the score would depend on the order the solutions are listed in.

## Decision

- Each declaration, and so each component, carries the full path of its project file. Projects are identified by that path, not by their name.
- When several solutions of a repository hold a project, its components come from the solution where its Ca, summed over its components, is highest: the solution that sees the most of its dependents. Dependents inside the project count the same in every solution, so those outside it decide. Of two copies with the same Ca, the one whose solution path sorts first (ordinal) wins. The choice does not depend on the order of the solutions.
- Picking the solution with the most projects, as issue #12 proposed, was rejected: a large solution need not contain the projects that use the shared one, and the score would then take the copy that sees none of its dependents.
- The repository score is taken over those components, so each project counts exactly once. The run's score is taken over every repository's components; repositories are never merged.
- Paths are compared case-insensitively, as the loader compares project paths, so one project reached with different casing from two solutions counts once.
- The path is not written to any report, so the clone folder does not show up in the output.
- Two projects with the same assembly name in *one* solution are still not told apart: their declaration keys collide.
- A balance score per project in the combined document, which the issue lists as optional, is left out.

## Consequences

- Repository and run scores no longer depend on how many solutions share a project.
- `CSharpExtractor.extract` takes each compilation with its project file path.
