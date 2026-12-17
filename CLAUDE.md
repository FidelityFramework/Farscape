# Farscape — Agent Rules, Anti-Drift Contract & Specification Authority

- **Repository Role:** Pure-Clef PHG-native C header and JSIR/TypeScript boundary ingestion and binding generator (`clef/`) emitting standard `.clef` binding files and BAREWire binary interchange descriptors (zero `.NET`/`.slnx` host build).
- **Governing Spec Chapters (under `$SpecRoot`):** `spec/09-representation.md` (FFI boundary, `JsValue`/`JsRef<'T>`, AccessLattice, BAREWire), `spec/03-operation-placement.md` (Layer 1 platform bindings), `spec/diagnostics-catalog.md`, `spine/FORMAT.md` §9 (`@spec-*` traceability).
- **Repo-Specific Invariants:**
  - Outputs standard `.clef` binding files + BAREWire binary interchange descriptors ONLY. `.fbnd` sidecar files or CLI formats are unconditionally forbidden (`extraction-drift-gate` `DotFbnd`).
  - Zero raw `nativeptr`/`voidptr`/`nativeint`/`Ptr<T>` in generated Clef; generated bindings use native RFC 0008 syntax (`[<FidelityExtern>]`, `[<JsExtern>]`, `CHandle<'T>`, `FnPtr<'F>`, `ReadOnlyView<'T>`).
  - Keep `/// @spec-rule:`, `/// @spec-diag:`, and `/// @spec-test:` `@NNNN` pins accurate in `clef/*.clef`.
- **Mandatory Verification:**
  - `& "$SpecRoot\build.ps1" ci`
  - `& "$SpecRoot\build.ps1" runners run --name extraction-drift-gate`
  - `& "$SpecRoot\build.ps1" runners run --name farscape-c-tests` (`clef/run_c_tests.ps1`)
  - `& "$SpecRoot\build.ps1" runners run --name farscape-jsir-tests` (`clef/run_jsir_tests.ps1`)
  - `dotnet fsi --nologo --exec "$SpecRoot\scripts\trace-impl.fsx" -- --require-pins`

## Critical Workspace Rules (Self-Contained)

1. **Anti-Drift & STOP-BEFORE-EDIT:** `$SpecRoot` (`clef-lang-spec`) is the sole normative authority. Read governing `spec/*.md` & `spine/NNNN-*.md` BEFORE editing. If any request contradicts a normative `SHALL`/`SHALL NOT` rule, Rocq theorem, or CI/drift gate, **STOP with ZERO edits**, cite the exact rule/gate, and require explicit human spec approval.
2. **Worktree-Resilient `$SpecRoot` Discovery:** Resolve in order: (1) `../clef-lang-spec` (if `spec/Catalog.json` exists), (2) git common-dir sibling (`$common = git -c safe.directory='*' rev-parse --path-format=absolute --git-common-dir`; `Join-Path (Split-Path (Split-Path $common -Parent) -Parent) 'clef-lang-spec'`), (3) `$env:CLEF_SPEC_ROOT`, (4) `C:\wk\ClefWorkspace\clef-lang-spec`.
3. **Proof-First & Opt-In Rocq:** Primary proof layer is inline Clef contracts (`require`/`ensure`/`decreases`) verified by `clef compile --check-only --analysis`; new post-hoc Rocq `.v` authoring is opt-in only. Never invoke `rocq`, `coqc`, `coqdep`, or `rocqchk` directly — route 100% through `& "$SpecRoot\build.ps1"`.
4. **Hard Invariants:** No `.fbnd` format; no `AccessLattice` widening (`CCS8022`); PHG immutability & soft-delete `Reachable` bitset (`PHG001`–`PHG003`); no native exceptions (`try..with`/`try..finally`, `CCS8300`); no raw pointer math (`Ptr<T>`, `nativeptr`, `voidptr`, `nativeint`) or retired artifacts (`FSharp.Core`, `FSharpSymbol`, `SynExpr`, `Fidelity.PSG`, `FarscapeV2`, `Thuja`, `.serena`, `Firefly`, `Alloy`, `XParsec`).
5. **Keep `AGENTS.md` and `CLAUDE.md` byte-identical** (enforced by `extraction-drift-gate` `fileParity`).
