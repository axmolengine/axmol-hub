---
name: lean-review
description: Lean diff review for bugs, simplification, reuse, and over-defense.
---
Review only the current `git diff` (read full surrounding context and existing helpers first). Do not edit code or comment on unrelated code or pure style.

Check:
1. Blocking bugs (concrete trigger path required; no speculation)
2. Simplification & bloat (verbose/duplicated logic that can be tightened or extracted into a clear local helper; flag over-abstraction too)
3. Reuse (prefer existing helpers/utilities; encapsulate repeated logic only when genuinely reused, not one-off wrappers)
4. Over-defensive code (unneeded null checks, redundant try/catch without a real boundary)

Output in the same language as the user's request, format only: `[BLOCK|WARN|NIT] file:line: issue -> fix`. If none, reply the equivalent of `No issues.`
