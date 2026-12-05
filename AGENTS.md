# Farscape — Agent Rules Redirect

All normative architecture rules, language specifications, and mechanized Rocq proofs are governed centrally by:

- **Workspace Agent Rules:** [`../AGENTS.md`](../AGENTS.md)
- **Primary Specification:** [`../clef-lang-spec/spec/ffi-boundary.md`](../clef-lang-spec/spec/ffi-boundary.md)
- **Backing ClefSpec Proofs:** `ClefSpec.Boundary.FarscapeBoundary, ClefSpec.Boundary.BareWireCodec`
- **Central Verification & Fuzzing:** `& C:\wk\ClefWorkspace\clef-lang-spec\build.ps1 ci` and `build.ps1 runners run`

> Outputs standard `.clef` binding files + BAREWire interchange descriptors only.
> Do **not** add competing architectural specs here or invoke ocq/coqc/coqdep/ocqchk directly; transpose proofs into clef-lang-spec per the clef-spec-proofs skill.