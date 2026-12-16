# Agent guidance

## Implementation and review methodology

### Implementation

- Establish the acceptance criteria and existing behavioral invariants before implementing changes.
- Prefer the simplest coherent implementation that satisfies the requirements, rather than the smallest incremental patch.
- Match implementation complexity and defensive safeguards to the actual operational risk.
- Avoid speculative robustness improvements, unnecessary abstractions, and unrelated refactoring.
- Keep supplementary functionality independent of primary application operations.
- Do not silently expand or reduce the acceptance criteria.

### Corrective work

- Address underlying causes rather than accumulating symptom-specific workarounds.
- If two consecutive correction cycles expose additional defects in the same subsystem, reassess the implementation design before continuing.
- Prefer removing unnecessary state, dependencies, and coordination mechanisms over adding further defensive layers.
- Preserve previously established behavioral requirements, but do not treat the existing implementation as an immutable design constraint.

### Verification

- Test behavioral contracts and invariants, not implementation details.
- Add focused regression coverage for demonstrated defects.
- Use deterministic test synchronization rather than arbitrary delays.
- Reuse existing verification evidence when it applies to the current implementation.
- Select verification scope according to the changes and their associated risks.
- Do not weaken tests merely to obtain passing results.

### Review

- Perform a bounded acceptance and regression review against the original requirements and the complete change.
- Classify findings according to demonstrated impact:
  - **Blocking:** Acceptance failures, material introduced regressions, or significant correctness, security, or data-integrity defects.
  - **Nonblocking:** Minor defects with limited operational impact.
  - **Pre-existing:** Defects not introduced or worsened by the change.
  - **Accepted limitations:** Inherent platform constraints and documented, proportionate tradeoffs.
  - **Optional improvements:** Enhancements without a demonstrated requirement or material defect.
- Provide concrete evidence and impact for blocking findings.
- Do not expand review into unrelated application-wide auditing. Report significant security, correctness, or data-integrity risks encountered during the review even if they are outside the original acceptance criteria.
- Track unrelated defects separately.

### Completion

- Verify the original acceptance criteria, previously identified blockers, and material regression risks.
- Ensure verification evidence corresponds to the exact implementation being delivered.
- Report verification limitations explicitly.
- Stop when sufficient evidence establishes that the requirements are satisfied and no material blockers remain.
- Do not initiate additional review rounds solely to search for more defects.
- Leave final merge authorization to the maintainer.
