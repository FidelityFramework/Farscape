# Farscape

C/C++ header ingestion and Clef foreign-boundary binding generator. Emits standard .clef binding files paired with checked BAREWire interchange descriptors under the closed 5-primitive boundary calculus.

## Specification & Proofs

- **Normative Specification:** [`../clef-lang-spec/spec/ffi-boundary.md`](../clef-lang-spec/spec/ffi-boundary.md) & [`../clef-lang-spec/spec/barewire-representation.md`](../clef-lang-spec/spec/barewire-representation.md)
- **Mechanized Proofs:** `ClefSpec.Boundary.FarscapeBoundary`, `ClefSpec.Boundary.BareWireCodec`, `ClefSpec.EndToEnd.WorkspaceBridge`
- **Agent Rules:** [`AGENTS.md`](AGENTS.md) · **Licensing:** [`Commercial.md`](Commercial.md), [`PATENTS.md`](PATENTS.md)

## Build & Verify

```powershell
dotnet build src/Farscape/Farscape.fsproj
& ..\clef-lang-spec\build.ps1 runners run --name farscape-boundary-extract
& ..\clef-lang-spec\build.ps1 runners run --name extraction-drift-gate
```