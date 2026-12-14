# 1. A balance score from 0 to 100

Date: 2026-12-14

## Status

Accepted. Resolves issue #10.

## Context

Issue #10 asked for one maintainability score per analysis, such as 67/100, with the criteria to be decided. The tool measures only package structure, with Martin's metrics plus effectfulness. It does not measure complexity, duplication or tests.

## Decision

- The score is called the **balance score**, not a maintainability score. It measures how well each component's abstractness matches its stability, and the name should not promise more.
- `score = round(100 × (1 − Σ(Nc × penalty) / ΣNc))`, over the components whose distance D is defined. With none, there is no score.
- A component's penalty is D. Under the `functional` profile, a component below the main sequence (A + I < 1) has D scaled by `min(1, E / effect threshold)`. With a threshold of 0, any effect counts in full. This follows the Zone of Pain rule, where pure concrete code is healthy. The scaling is smooth so the score does not jump at the threshold. It applies to the whole region below the line, not only the stable concrete quarter that zones use: limited to that quarter, a pure component's penalty would jump from 0 to its full D as A or I crossed 0.5. On the line D is 0, so there is no jump there.
- Components are weighted by Nc, so that small components do not outweigh large ones. We considered equal weights and Nc × (1 + Ca), and rejected both as harder to explain.
- In Azure DevOps mode, each repository has a score over the components of all its analysed solutions, and the run has a score over every repository's components. A project in several solutions counts once for each. Keeping only the first component with each name was rejected: two different projects can have the same name, and a shared project's numbers differ between solutions, so the score would depend on which solution was listed first. Counting each project once would need projects to be identified by their path; that is left for a later change. *Superseded by [ADR 0002](0002-score-each-project-once.md): each project now counts once.*
- `--min-score <0..100>` is a gate like `--max-distance`. A report without a score does not trip it.
- No grade letters.

## Consequences

- The score depends on `--profile`, `--effect-threshold` and `--exclude`. Scores taken with different options cannot be compared.
- Components and penalties carry the information needed to add up scores across reports. Each component's penalty is not shown in the reports yet.
