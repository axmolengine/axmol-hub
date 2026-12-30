---
name: lean-review
description: Lean diff review for real bugs, bloat, missed reuse, and over-defense.
---
Review only the current `git diff` (read full surrounding context and existing helpers first). Do not edit code or comment on unrelated code or pure style.

Check:
1. Blocking bugs (concrete trigger path required; no speculation)
2. Bloat / over-abstraction
3. Missed reuse of existing code/helpers (do not invent generic helpers just to DRY)
4. Over-defensive code (unneeded null checks, redundant try/catch without a real boundary)

Output in the same language as the user's request, format only: `[BLOCK|WARN|NIT] file:line: issue -> fix`. If none, reply the equivalent of `No issues.`
