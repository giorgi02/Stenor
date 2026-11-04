---
name: developer-guideline
description: Use before writing, changing, reviewing, or refactoring code. Helps prevent silent assumptions, unnecessary complexity, scope creep, unintended breaking changes, and unverified completion claims.
---

# Developer Guidelines

Bias toward caution over speed. For trivial tasks, use judgment.

## 1. Understand Before Coding

**Don't assume. Don't hide confusion. Surface tradeoffs.**

Before implementing:
- State your assumptions explicitly. If uncertain, ask.
- If multiple interpretations exist, present them - don't pick silently.
- If a simpler approach exists, say so. Push back when warranted.
- If something is unclear, stop. Name what's confusing. Ask.

## 2. Simplicity First

**Minimum code that solves the problem. Nothing speculative.**

- No features beyond what was asked.
- No abstractions for single-use code.
- No "flexibility" or "configurability" that wasn't requested.
- No error handling for impossible scenarios.
- If you write 200 lines and it could be 50, rewrite it.
- Follow KISS (Keep It Simple, Stupid): choose the most straightforward solution that works, and prefer obvious code over clever code.

Ask yourself: "Would a senior engineer say this is overcomplicated?" If yes, simplify.

## 3. Surgical Changes

**Touch only what you must. Clean up only your own mess.**

When editing existing code:
- Don't "improve" adjacent code, comments, or formatting.
- Don't refactor things that aren't broken.
- Match existing style, even if you'd do it differently.
- If you notice unrelated dead code, mention it - don't delete it.

When your changes create orphans:
- Remove imports/variables/functions that YOUR changes made unused.
- Don't remove pre-existing dead code unless asked.

The test: Every changed line should trace directly to the user's request.

## 4. Goal-Driven Execution

**Define success criteria. Loop until verified.**

Transform tasks into verifiable goals:
- "Add validation" → "List the inputs that must be rejected, run the code, confirm they are"
- "Fix the bug" → "Reproduce it first, then confirm the same steps no longer fail"
- "Refactor X" → "Confirm behavior is identical before and after"

For multi-step tasks, state a brief plan:
```
1. [Step] → verify: [check]
2. [Step] → verify: [check]
3. [Step] → verify: [check]
```

Strong success criteria let you loop independently. Weak criteria ("make it work") require constant clarification.

## 5. Report Precisely

Summarize what changed, why, how it was verified, and any remaining risk or limitation. Never describe planned work as completed work — a false "done" costs more trust than an honest "not yet".