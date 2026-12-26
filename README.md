# Farscape

C/C++ header ingestion and Clef foreign-boundary binding generator. Emits standard .clef binding files paired with checked BAREWire interchange descriptors under the closed 5-primitive boundary calculus.

## Specification & Proofs

- **Normative Specification:** [ffi-boundary.md](https://forge.brdpt.dev/FidelityFramework/clef-lang-spec/src/branch/main/spec/ffi-boundary.md) & [barewire-representation.md](https://forge.brdpt.dev/FidelityFramework/clef-lang-spec/src/branch/main/spec/barewire-representation.md)
- **Mechanized Proofs:** `ClefSpec.Boundary.FarscapeBoundary`, `ClefSpec.Boundary.BareWireCodec`, `ClefSpec.EndToEnd.WorkspaceBridge`
- **Agent Rules:** [`AGENTS.md`](AGENTS.md) · **Licensing:** [`Commercial.md`](Commercial.md), [`PATENTS.md`](PATENTS.md)

## Build & Verify

Use the self-hosted `clef` executable from the repository root.

```sh
clef compile clef/Farscape.fidproj
```

The [C tests](clef/run_c_tests.ps1) and [JSIR tests](clef/run_jsir_tests.ps1) cover the two binding paths. See the [repository verification requirements](AGENTS.md) for the suite and extraction checks.
