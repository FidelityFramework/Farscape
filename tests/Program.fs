module Farscape.Tests.Program

open System
open System.Collections.Generic
open System.IO
open BAREWire.Encoding
open BAREWire.Hardware
open Fidelity.PHG.GeneratedBoundaryPlan
open Fidelity.PHG.PhgBoundaryStore
open Farscape
open Farscape.Overlay
open Farscape.HeaderIngest
open Farscape.ContractBuilder

let mutable private passed = 0
let mutable private failed = 0

let private runTest (name: string) (fn: unit -> Result<unit, string>) =
    try
        match fn () with
        | Ok () ->
            passed <- passed + 1
            printfn "  [PASS] %s" name
        | Error msg ->
            failed <- failed + 1
            eprintfn "  [FAIL] %s: %s" name msg
    with ex ->
        failed <- failed + 1
        eprintfn "  [FAIL] %s: unexpected exception %s: %s" name (ex.GetType().Name) ex.Message

let private check (cond: bool) (msg: string) : Result<unit, string> =
    if cond then Ok () else Error msg

let private expectError (res: Result<'a, string>) (ctx: string) : Result<string, string> =
    match res with
    | Error e -> Ok e
    | Ok _ -> Error $"Expected Error for {ctx}, but got Ok"

let private resolveRepoRoot () : string =
    let rec walk (dir: string) =
        if String.IsNullOrEmpty dir then
            failwith "Could not locate Farscape repository root containing overlays/"
        elif Directory.Exists(Path.Combine(dir, "overlays")) && File.Exists(Path.Combine(dir, "Farscape.slnx")) then
            dir
        else
            let parent = Directory.GetParent(dir)
            if isNull parent then failwith "Could not locate Farscape repository root containing overlays/"
            else walk parent.FullName
    let cwd = Directory.GetCurrentDirectory()
    if Directory.Exists(Path.Combine(cwd, "overlays")) && File.Exists(Path.Combine(cwd, "Farscape.slnx")) then cwd
    else walk AppContext.BaseDirectory

/// Cross-decode the entire `PhgBoundaryBareCodec` wire stream using `BAREWire.Encoding.Decoder`
/// and verify every header field, hypothesis, struct, struct field, callback, and extern matches `store`
/// with zero cursor faults and zero trailing bytes.
let private crossDecodeWithBareWire (bytes: byte[]) (store: PhgBoundaryStore) : Result<unit, string> =
    let mutable off = 0
    let mutable err : string option = None
    let fail msg = if err.IsNone then err <- Some msg
    let checkCursor (label: string) =
        if err.IsNone && Cursor.isFault off then fail $"BAREWire cursor fault at {label}"

    // 1. Header: magic + version
    let magic, o1 = Decoder.readU32 bytes off
    off <- o1
    checkCursor "magic"
    if err.IsNone && magic <> BoundaryMagicU32 then
        fail $"Header magic mismatch: expected 0x{BoundaryMagicU32:X8}, got 0x{magic:X8}"

    let ver, o2 = Decoder.readU32 bytes off
    off <- o2
    checkCursor "version"
    if err.IsNone && ver <> BoundaryFormatVersion then
        fail $"Header version mismatch: expected {BoundaryFormatVersion}, got {ver}"

    // 2. Hypotheses
    let hc, o3 = Decoder.readUInt bytes off
    off <- o3
    checkCursor "hypothesisCount"
    if err.IsNone && hc <> uint64 store.HypothesisCount then
        fail $"Hypothesis count mismatch: expected {store.HypothesisCount}, got {hc}"
    for i = 0 to store.HypothesisCount - 1 do
        if err.IsNone then
            let h = store.Hypotheses.[i]
            let id, oA = Decoder.readString bytes off
            let v, oB = Decoder.readString bytes oA
            let src, oC = Decoder.readString bytes oB
            off <- oC
            checkCursor $"hypothesis[{i}]"
            if err.IsNone && (id <> h.Identity || v <> h.Version || src <> h.Source) then
                fail $"Hypothesis[{i}] mismatch"

    // 3. Structs
    let sc, o4 = Decoder.readUInt bytes off
    off <- o4
    checkCursor "structCount"
    if err.IsNone && sc <> uint64 store.StructCount then
        fail $"Struct count mismatch: expected {store.StructCount}, got {sc}"
    for i = 0 to store.StructCount - 1 do
        if err.IsNone then
            let s = store.Structs.[i]
            let nm, oA = Decoder.readString bytes off
            let sz, oB = Decoder.readUInt bytes oA
            let al, oC = Decoder.readUInt bytes oB
            let isU, oD = Decoder.readBool bytes oC
            let mayA, oE = Decoder.readBool bytes oD
            let fc, oF = Decoder.readUInt bytes oE
            off <- oF
            checkCursor $"struct[{i}]"
            if err.IsNone && (nm <> s.Name || sz <> uint64 s.Size || al <> uint64 s.Align || isU <> s.IsUnion || mayA <> s.MayAlias || fc <> uint64 s.FieldCount) then
                fail $"Struct[{i}] '{s.Name}' metadata mismatch"
            for j = 0 to s.FieldCount - 1 do
                if err.IsNone then
                    let f = store.Fields.[s.FieldStart + j]
                    let fnm, f1 = Decoder.readString bytes off
                    let foff, f2 = Decoder.readUInt bytes f1
                    let fsz, f3 = Decoder.readUInt bytes f2
                    let fal, f4 = Decoder.readUInt bytes f3
                    let ct, f5 = Decoder.readU8 bytes f4
                    let aux, f6 = Decoder.readInt bytes f5
                    let acc, f7 = Decoder.readU8 bytes f6
                    off <- f7
                    checkCursor $"struct[{i}].field[{j}]"
                    if err.IsNone && (fnm <> f.Name || foff <> uint64 f.Offset || fsz <> uint64 f.Size || fal <> uint64 f.Align || ct <> f.CarrierTag || aux <> int64 f.WidthOrAux || acc <> f.AccessTag) then
                        fail $"Struct[{i}].field[{j}] '{f.Name}' mismatch"

    // 4. Callbacks
    let cbc, o5 = Decoder.readUInt bytes off
    off <- o5
    checkCursor "callbackCount"
    if err.IsNone && cbc <> uint64 store.CallbackCount then
        fail $"Callback count mismatch: expected {store.CallbackCount}, got {cbc}"
    for i = 0 to store.CallbackCount - 1 do
        if err.IsNone then
            let cb = store.Callbacks.[i]
            let pc, c1 = Decoder.readUInt bytes off
            off <- c1
            checkCursor $"callback[{i}].paramCount"
            if err.IsNone && pc <> uint64 cb.ParamCount then
                fail $"Callback[{i}] param count mismatch"
            for j = 0 to cb.ParamCount - 1 do
                if err.IsNone then
                    let pTag, p1 = Decoder.readU8 bytes off
                    let pAux, p2 = Decoder.readInt bytes p1
                    off <- p2
                    checkCursor $"callback[{i}].param[{j}]"
                    if err.IsNone && (pTag <> store.CbParamCarriers.[cb.ParamStart + j] || pAux <> int64 store.CbParamAux.[cb.ParamStart + j]) then
                        fail $"Callback[{i}].param[{j}] mismatch"
            let rTag, r1 = Decoder.readU8 bytes off
            let rAux, r2 = Decoder.readInt bytes r1
            off <- r2
            checkCursor $"callback[{i}].ret"
            if err.IsNone && (rTag <> cb.RetCarrierTag || rAux <> int64 cb.RetWidthOrAux) then
                fail $"Callback[{i}] return mismatch"

    // 5. Externs
    let ec, o6 = Decoder.readUInt bytes off
    off <- o6
    checkCursor "externCount"
    if err.IsNone && ec <> uint64 store.ExternCount then
        fail $"Extern count mismatch: expected {store.ExternCount}, got {ec}"
    for i = 0 to store.ExternCount - 1 do
        if err.IsNone then
            let ex = store.Externs.[i]
            let bNode, e1 = Decoder.readInt bytes off
            let lib, e2 = Decoder.readString bytes e1
            let cname, e3 = Decoder.readString bytes e2
            let clefCnt, e4 = Decoder.readUInt bytes e3
            let pCnt, e5 = Decoder.readUInt bytes e4
            off <- e5
            checkCursor $"extern[{i}]"
            if err.IsNone && (bNode <> int64 ex.BindingNodeG || lib <> ex.Library || cname <> ex.CName || clefCnt <> uint64 ex.ClefParamCount || pCnt <> uint64 ex.ParamCount) then
                fail $"Extern[{i}] '{ex.CName}' header mismatch"
            for j = 0 to ex.ParamCount - 1 do
                if err.IsNone then
                    let p = store.Params.[ex.ParamStart + j]
                    let ct, p1 = Decoder.readU8 bytes off
                    let aux, p2 = Decoder.readInt bytes p1
                    let rt, p3 = Decoder.readU8 bytes p2
                    let at, p4 = Decoder.readU8 bytes p3
                    let et, p5 = Decoder.readU8 bytes p4
                    let ea, p6 = Decoder.readInt bytes p5
                    let nt, p7 = Decoder.readU8 bytes p6
                    let hi, p8 = Decoder.readInt bytes p7
                    let fv, p9 = Decoder.readInt bytes p8
                    let co, p10 = Decoder.readInt bytes p9
                    off <- p10
                    checkCursor $"extern[{i}].param[{j}]"
                    if err.IsNone && (ct <> p.CarrierTag || aux <> int64 p.WidthOrAux || rt <> p.RoleTag || at <> p.AccessTag || et <> p.ExtentTag || ea <> int64 p.ExtentAux || nt <> p.NullabilityTag || hi <> int64 p.HypothesisId || fv <> p.FixedValue || co <> int64 p.ClefParamOrd) then
                        fail $"Extern[{i}] '{ex.CName}' param[{j}] mismatch"
            let rC, r1 = Decoder.readU8 bytes off
            let rA, r2 = Decoder.readInt bytes r1
            let rEt, r3 = Decoder.readU8 bytes r2
            let rEa, r4 = Decoder.readInt bytes r3
            let caCnt, r5 = Decoder.readUInt bytes r4
            off <- r5
            checkCursor $"extern[{i}].ret"
            if err.IsNone && (rC <> ex.RetCarrierTag || rA <> int64 ex.RetWidthOrAux || rEt <> ex.RetExtentTag || rEa <> int64 ex.RetExtentAux || caCnt <> uint64 ex.RetCompanionArgCount) then
                fail $"Extern[{i}] '{ex.CName}' return metadata mismatch"
            for j = 0 to ex.RetCompanionArgCount - 1 do
                if err.IsNone then
                    let ca, caNext = Decoder.readUInt bytes off
                    off <- caNext
                    checkCursor $"extern[{i}].compArg[{j}]"
                    if err.IsNone && ca <> uint64 store.CompanionArgs.[ex.RetCompanionArgStart + j] then
                        fail $"Extern[{i}] '{ex.CName}' companionArg[{j}] mismatch"
            let rLt, l1 = Decoder.readU8 bytes off
            let rOw, l2 = Decoder.readInt bytes l1
            let rRo, l3 = Decoder.readInt bytes l2
            let rNt, l4 = Decoder.readU8 bytes l3
            let rHi, l5 = Decoder.readInt bytes l4
            let invCnt, l6 = Decoder.readUInt bytes l5
            off <- l6
            checkCursor $"extern[{i}].lifetime"
            if err.IsNone && (rLt <> ex.RetLifetimeTag || rOw <> int64 ex.RetOwnerOrReleaseExt || rRo <> int64 ex.RetReleaseParamOrd || rNt <> ex.RetNullabilityTag || rHi <> int64 ex.RetHypothesisId || invCnt <> uint64 ex.InvalidatorCount) then
                fail $"Extern[{i}] '{ex.CName}' lifetime metadata mismatch"
            for j = 0 to ex.InvalidatorCount - 1 do
                if err.IsNone then
                    let ie, i1 = Decoder.readUInt bytes off
                    let ip, i2 = Decoder.readUInt bytes i1
                    off <- i2
                    checkCursor $"extern[{i}].inv[{j}]"
                    let inv = store.Invalidators.[ex.InvalidatorStart + j]
                    if err.IsNone && (ie <> uint64 inv.ExternId || ip <> uint64 inv.ParamOrd) then
                        fail $"Extern[{i}] '{ex.CName}' invalidator[{j}] mismatch"

    match err with
    | Some e -> Error e
    | None ->
        if Cursor.isFault off then Error "BAREWire cursor entered Fault state"
        elif off <> bytes.Length then Error $"BAREWire cross-decode left {bytes.Length - off} trailing byte(s)"
        else Ok ()

let private testOverlayEndToEnd (overlayPath: string) : Result<GeneratedOutput, string> =
    match Overlay.parseFile overlayPath with
    | Error e -> Error $"Overlay.parseFile failed: {e}"
    | Ok ov ->
        match HeaderIngest.ingestFunctions ov, HeaderIngest.probeAndValidateStructs ov with
        | Error e, _ -> Error $"HeaderIngest.ingestFunctions failed: {e}"
        | _, Error e -> Error $"HeaderIngest.probeAndValidateStructs failed: {e}"
        | Ok cDecls, Ok measuredStructs ->
            if measuredStructs.Length <> ov.Structs.Length then
                Error $"Measured struct count {measuredStructs.Length} <> overlay struct count {ov.Structs.Length}"
            else
                match ContractBuilder.buildAndEmit ov cDecls measuredStructs with
                | Error e -> Error $"ContractBuilder.buildAndEmit failed: {e}"
                | Ok gen ->
                    match gen.Store.Validate() with
                    | Error e -> Error $"PhgBoundaryStore.Validate() failed: {e}"
                    | Ok () ->
                        let enc1 = gen.BareInterchangeBytes
                        let rtStore = PhgBoundaryStore()
                        match PhgBoundaryBareCodec.decodeInto (ReadOnlySpan<byte>(enc1)) rtStore with
                        | Error e -> Error $"PhgBoundaryBareCodec.decodeInto failed: {e}"
                        | Ok () ->
                            let enc2 = PhgBoundaryBareCodec.encode rtStore
                            if enc1.Length <> enc2.Length || not (ReadOnlySpan<byte>(enc1).SequenceEqual(ReadOnlySpan<byte>(enc2))) then
                                Error $"PhgBoundaryBareCodec round-trip bytes differed ({enc1.Length} vs {enc2.Length})"
                            elif rtStore.ExternCount <> gen.Store.ExternCount || rtStore.StructCount <> gen.Store.StructCount || rtStore.CallbackCount <> gen.Store.CallbackCount || rtStore.FieldCount <> gen.Store.FieldCount then
                                Error "Round-tripped PhgBoundaryStore counts differed"
                            else
                                match rtStore.Validate() with
                                | Error e -> Error $"Round-tripped store Validate() failed: {e}"
                                | Ok () ->
                                    match crossDecodeWithBareWire enc1 gen.Store with
                                    | Error e -> Error $"BAREWire.Encoding.Decoder cross-decode failed: {e}"
                                    | Ok () ->
                                        match ContractBuilder.lintClefSurface gen.ClefSource with
                                        | Error e -> Error $"lintClefSurface failed: {e}"
                                        | Ok () ->
                                            if not (gen.ClefSource.Contains($"module {ov.ModuleName}", StringComparison.Ordinal)) then
                                                Error $"Generated .clef missing expected module header 'module {ov.ModuleName}'"
                                            elif gen.FunctionCount <= 0 then
                                                Error "Generated output had 0 extern functions"
                                            else
                                                Ok gen

let private withTempFile (content: string) (fn: string -> Result<unit, string>) : Result<unit, string> =
    let path = Path.Combine(Path.GetTempPath(), $"farscape_test_{Guid.NewGuid():N}.farscape.toml")
    File.WriteAllText(path, content)
    try fn path
    finally
        try File.Delete(path) with _ -> ()

[<EntryPoint>]
let main _ =
    let repoRoot = resolveRepoRoot ()
    let overlaysDir = Path.Combine(repoRoot, "overlays")
    printfn "=== Farscape Test Suite ==="
    printfn "Repo root: %s" repoRoot

    // -------------------------------------------------------------------------
    // 1. End-to-end overlay pipeline tests (ALL 9 overlays)
    // -------------------------------------------------------------------------
    printfn "\n--- 1. End-to-End Overlay Pipeline (All Overlays) ---"

    let expectedOverlays = [|
        "bzlib.farscape.toml"
        "expat.farscape.toml"
        "libc.farscape.toml"
        "math.farscape.toml"
        "pcre2.farscape.toml"
        "pthread.farscape.toml"
        "wayland_core.farscape.toml"
        "sqlite3.farscape.toml"
        "sqlite3_connection.farscape.toml"
        "sqlite3_statement.farscape.toml"
        "sqlite3_function.farscape.toml"
        "sqlite3_library.farscape.toml"
        "time_struct.farscape.toml"
        "zlib.farscape.toml"
    |]

    runTest "overlays directory matches expected complete overlay set" (fun () ->
        let diskFiles =
            Directory.GetFiles(overlaysDir, "*.farscape.toml")
            |> Array.map Path.GetFileName
            |> Array.sort
        let expectedSorted = Array.sort expectedOverlays
        check (diskFiles = expectedSorted) $"Disk overlays [{String.Join(',', diskFiles)}] <> expected [{String.Join(',', expectedSorted)}]")

    for fileName in expectedOverlays do
        let fullPath = Path.Combine(overlaysDir, fileName)
        runTest $"E2E overlay: {fileName}" (fun () ->
            match testOverlayEndToEnd fullPath with
            | Error e -> Error e
            | Ok gen ->
                if fileName = "time_struct.farscape.toml" then
                    // Verify TimeSpec (Sint64/Sint64) + BrokenDownTime (Sint32/Sint64/OpaqueHandle pointer field) + difftime (Float64)
                    if gen.StructCount <> 2 then Error $"Expected 2 structs in time_struct, got {gen.StructCount}"
                    elif gen.FunctionCount <> 4 then Error $"Expected 4 externs in time_struct, got {gen.FunctionCount}"
                    elif not (gen.ClefSource.Contains("Carrier = OpaqueHandle", StringComparison.Ordinal)) then
                        Error "Expected BrokenDownTime.Zone to emit Carrier = OpaqueHandle for C `const char *`"
                    elif not (gen.ClefSource.Contains("Zone: option<CHandle<unit>>", StringComparison.Ordinal)) then
                        Error "Expected BrokenDownTime.Zone to emit option<CHandle<unit>>"
                    elif not (gen.ClefSource.Contains("Ret = Float64", StringComparison.Ordinal)) then
                        Error "Expected difftime to emit Ret = Float64"
                    else
                        let tmStruct = gen.Store.Structs.[1]
                        let zoneField = gen.Store.Fields.[tmStruct.FieldStart + tmStruct.FieldCount - 1]
                        if zoneField.Name <> "Zone" || zoneField.CarrierTag <> BoundaryCarrierTag.OpaqueHandle || zoneField.Offset <> 48 then
                            Error $"BrokenDownTime.Zone PHG field mismatch: name={zoneField.Name}, tag={zoneField.CarrierTag}, off={zoneField.Offset}"
                        else Ok ()
                elif fileName = "libc.farscape.toml" then
                    if gen.StructCount <> 3 then Error $"Expected 3 structs (TimeSpec, DivT, LDivT) in libc, got {gen.StructCount}"
                    elif not (gen.ClefSource.Contains("Ret = Struct(\"DivT\")", StringComparison.Ordinal)) then
                        Error "Expected c_div to emit Ret = Struct(\"DivT\")"
                    elif not (gen.ClefSource.Contains("Ret = Struct(\"LDivT\")", StringComparison.Ordinal)) then
                        Error "Expected c_ldiv to emit Ret = Struct(\"LDivT\")"
                    else Ok ()
                elif fileName = "zlib.farscape.toml" then
                    if gen.FunctionCount <> 6 then Error $"Expected 6 externs in zlib, got {gen.FunctionCount}"
                    elif not (gen.ClefSource.Contains("FidelityExtern(\"z\", \"compressBound\", Ret = Uint64)", StringComparison.Ordinal)) then
                        Error "Expected compressBound typedef uLong to desugar to Ret = Uint64"
                    else Ok ()
                elif fileName = "expat.farscape.toml" then
                    if gen.FunctionCount <> 8 then Error $"Expected 8 externs in expat, got {gen.FunctionCount}"
                    elif gen.Store.CallbackCount <> 3 then Error $"Expected 3 callback sigs in expat, got {gen.Store.CallbackCount}"
                    elif not (gen.ClefSource.Contains("FidelityExtern(\"expat\", \"XML_Parse\", Ret = Sint32)", StringComparison.Ordinal)) then
                        Error "Expected XML_Parse enum XML_Status to emit Ret = Sint32"
                    elif not (gen.ClefSource.Contains("CHandle<XmlParser>", StringComparison.Ordinal)) then
                        Error "Expected XML_Parser typedef to resolve to CHandle<XmlParser>"
                    else Ok ()
                elif fileName = "pcre2.farscape.toml" then
                    if gen.FunctionCount <> 6 then Error $"Expected 6 externs in pcre2, got {gen.FunctionCount}"
                    elif not (gen.ClefSource.Contains("OwnedReturn(\"pcre2_code_free_8\")", StringComparison.Ordinal)) then
                        Error "Expected pcre2_compile_8 OwnedReturn"
                    elif not (gen.ClefSource.Contains("CHandle<Pcre2Code>", StringComparison.Ordinal)) then
                        Error "Expected pcre2_code_8 to resolve to CHandle<Pcre2Code>"
                    else Ok ()
                else Ok ())

    // -------------------------------------------------------------------------
    // 2. Field representation inference, live POSIX structs/unions & BAREWire validation
    // -------------------------------------------------------------------------
    printfn "\n--- 2. Field Representation Inference & Struct/Union ABI Validation ---"

    runTest "inferRepr & inferReprFromKind preserve signed, unsigned, float, double, bool, pointer" (fun () ->
        let cases = [|
            ("sint 1", inferReprFromKind 1 1 "sint", Repr.I8)
            ("sint 2", inferReprFromKind 2 2 "sint", Repr.I16)
            ("sint 4", inferReprFromKind 4 4 "sint", Repr.I32)
            ("sint 8", inferReprFromKind 8 8 "sint", Repr.I64)
            ("uint 1", inferReprFromKind 1 1 "uint", Repr.U8)
            ("uint 2", inferReprFromKind 2 2 "uint", Repr.U16)
            ("uint 4", inferReprFromKind 4 4 "uint", Repr.U32)
            ("uint 8", inferReprFromKind 8 8 "uint", Repr.U64)
            ("float 4", inferReprFromKind 4 4 "float", Repr.F32)
            ("float 8", inferReprFromKind 8 8 "float", Repr.F64)
            ("bool 1", inferReprFromKind 1 1 "bool", Repr.Bool)
            ("ptr 8", inferReprFromKind 8 8 "ptr", Repr.Pointer)
        |]
        let mutable err : string option = None
        for (label, actual, expected) in cases do
            if err.IsNone && actual <> expected then
                err <- Some $"{label}: expected {expected}, got {actual}"
        match err with Some e -> Error e | None -> Ok ())

    runTest "Live Clang probe of POSIX struct iovec preserves Pointer + U64" (fun () ->
        let ov : FarscapeOverlay = {
            ModuleName = "Farscape.Test.IoVec"
            Library = "c"
            TargetTriple = "x86_64-unknown-linux-gnu"
            Headers = [| "sys/uio.h" |]
            Defines = Array.empty
            IncludeDirs = Array.empty
            OpenModules = Array.empty
            EmitHandles = true
            IncludeFunctions = [| "readv" |]
            OpaqueHandles = Array.empty
            Structs = [|
                { CName = "struct iovec"
                  ClefName = "IoVec"
                  IsUnion = false
                  Fields = ResizeArray([ ("iov_base", "Base"); ("iov_len", "Len") ]) }
            |]
            Functions = Dictionary(StringComparer.Ordinal)
            Hypotheses = Array.empty
        }
        match HeaderIngest.ingestFunctions ov, HeaderIngest.probeAndValidateStructs ov with
        | Error e, _ | _, Error e -> Error e
        | Ok cDecls, Ok measured ->
            if measured.Length <> 1 then Error "Expected 1 measured struct"
            else
                let ms = measured.[0]
                if ms.Size <> 16 || ms.Align <> 8 then Error $"Unexpected iovec layout {ms.Size}/{ms.Align}"
                elif ms.Fields.[0].Repr <> Repr.Pointer then Error $"Expected iov_base Repr.Pointer, got {ms.Fields.[0].Repr}"
                elif ms.Fields.[1].Repr <> Repr.U64 then Error $"Expected iov_len Repr.U64, got {ms.Fields.[1].Repr}"
                else
                    match ContractBuilder.buildAndEmit ov cDecls measured with
                    | Error e -> Error e
                    | Ok gen ->
                        let f0 = gen.Store.Fields.[0]
                        let f1 = gen.Store.Fields.[1]
                        if f0.CarrierTag <> BoundaryCarrierTag.OpaqueHandle then Error $"Expected Base OpaqueHandle, got {f0.CarrierTag}"
                        elif f1.CarrierTag <> BoundaryCarrierTag.Uint || f1.WidthOrAux <> int BoundaryWidthTag.W64 then Error $"Expected Len Uint64, got tag={f1.CarrierTag} w={f1.WidthOrAux}"
                        elif not (gen.ClefSource.Contains("Carrier = OpaqueHandle", StringComparison.Ordinal)) then Error "Missing Carrier = OpaqueHandle"
                        elif not (gen.ClefSource.Contains("Carrier = Uint64", StringComparison.Ordinal)) then Error "Missing Carrier = Uint64"
                        else crossDecodeWithBareWire gen.BareInterchangeBytes gen.Store)

    runTest "Live Clang probe of POSIX union sigval validates via BAREWire & PhgBoundaryStore" (fun () ->
        let ov : FarscapeOverlay = {
            ModuleName = "Farscape.Test.SigVal"
            Library = "c"
            TargetTriple = "x86_64-unknown-linux-gnu"
            Headers = [| "signal.h" |]
            Defines = Array.empty
            IncludeDirs = Array.empty
            OpenModules = Array.empty
            EmitHandles = true
            IncludeFunctions = [| "raise" |]
            OpaqueHandles = Array.empty
            Structs = [|
                { CName = "union sigval"
                  ClefName = "SigVal"
                  IsUnion = true
                  Fields = ResizeArray([ ("sival_int", "IntVal"); ("sival_ptr", "PtrVal") ]) }
            |]
            Functions = Dictionary(StringComparer.Ordinal)
            Hypotheses = Array.empty
        }
        match HeaderIngest.ingestFunctions ov, HeaderIngest.probeAndValidateStructs ov with
        | Error e, _ | _, Error e -> Error e
        | Ok cDecls, Ok measured ->
            let ms = measured.[0]
            if not ms.IsUnion || ms.Size <> 8 || ms.Align <> 8 then Error $"Unexpected sigval layout {ms.Size}/{ms.Align}"
            elif ms.Fields.[0].Repr <> Repr.I32 || ms.Fields.[0].Offset <> 0 then Error $"Unexpected sival_int {ms.Fields.[0].Repr}@{ms.Fields.[0].Offset}"
            elif ms.Fields.[1].Repr <> Repr.Pointer || ms.Fields.[1].Offset <> 0 then Error $"Unexpected sival_ptr {ms.Fields.[1].Repr}@{ms.Fields.[1].Offset}"
            else
                match ContractBuilder.buildAndEmit ov cDecls measured with
                | Error e -> Error e
                | Ok gen ->
                    if not (gen.ClefSource.Contains("[<AbiUnion(Size = 8, Align = 8)>]", StringComparison.Ordinal)) then
                        Error "Missing [<AbiUnion(Size = 8, Align = 8)>]"
                    else
                        crossDecodeWithBareWire gen.BareInterchangeBytes gen.Store)

    runTest "Mixed AbiStruct with unsigned, float, double, bool, and pointer validates and emits exact carriers" (fun () ->
        let mixedStruct : MeasuredStruct = {
            CName = "struct mixed_abi"
            ClefName = "MixedAbi"
            Size = 40
            Align = 8
            IsUnion = false
            Fields = [|
                { CName = "flag";   ClefName = "Flag";   Offset = 0;  Size = 1; Align = 1; Repr = Repr.Bool }
                { CName = "u8";     ClefName = "U8";     Offset = 1;  Size = 1; Align = 1; Repr = Repr.U8 }
                { CName = "u16";    ClefName = "U16";    Offset = 2;  Size = 2; Align = 2; Repr = Repr.U16 }
                { CName = "u32";    ClefName = "U32";    Offset = 4;  Size = 4; Align = 4; Repr = Repr.U32 }
                { CName = "f32";    ClefName = "F32";    Offset = 8;  Size = 4; Align = 4; Repr = Repr.F32 }
                { CName = "i32";    ClefName = "I32";    Offset = 12; Size = 4; Align = 4; Repr = Repr.I32 }
                { CName = "f64";    ClefName = "F64";    Offset = 16; Size = 8; Align = 8; Repr = Repr.F64 }
                { CName = "u64";    ClefName = "U64";    Offset = 24; Size = 8; Align = 8; Repr = Repr.U64 }
                { CName = "handle"; ClefName = "Handle"; Offset = 32; Size = 8; Align = 8; Repr = Repr.Pointer }
            |]
        }
        match HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 mixedStruct with
        | Error e -> Error e
        | Ok () ->
            let ov : FarscapeOverlay = {
                ModuleName = "Farscape.Test.Mixed"
                Library = "c"
                TargetTriple = "x86_64-unknown-linux-gnu"
                Headers = [| "stdlib.h" |]
                Defines = Array.empty
                IncludeDirs = Array.empty
                OpenModules = Array.empty
                EmitHandles = true
                IncludeFunctions = Array.empty
                OpaqueHandles = Array.empty
                Structs = Array.empty
                Functions = Dictionary(StringComparer.Ordinal)
                Hypotheses = Array.empty
            }
            match ContractBuilder.buildAndEmit ov (Dictionary(StringComparer.Ordinal)) [| mixedStruct |] with
            | Error e -> Error e
            | Ok gen ->
                let expectedCarriers = [|
                    "Carrier = Bool"
                    "Carrier = Uint8"
                    "Carrier = Uint16"
                    "Carrier = Uint32"
                    "Carrier = Float32"
                    "Carrier = Sint32"
                    "Carrier = Float64"
                    "Carrier = Uint64"
                    "Carrier = OpaqueHandle"
                |]
                let missing = expectedCarriers |> Array.tryFind (fun tok -> not (gen.ClefSource.Contains(tok, StringComparison.Ordinal)))
                match missing with
                | Some tok -> Error $"Generated .clef missing '{tok}'"
                | None -> crossDecodeWithBareWire gen.BareInterchangeBytes gen.Store)

    runTest "Synthetic AbiUnion with Uint32, Float32, Float64, Pointer validates and round-trips" (fun () ->
        let u : MeasuredStruct = {
            CName = "union value_u"
            ClefName = "ValueUnion"
            Size = 8
            Align = 8
            IsUnion = true
            Fields = [|
                { CName = "u32"; ClefName = "AsU32"; Offset = 0; Size = 4; Align = 4; Repr = Repr.U32 }
                { CName = "f32"; ClefName = "AsF32"; Offset = 0; Size = 4; Align = 4; Repr = Repr.F32 }
                { CName = "f64"; ClefName = "AsF64"; Offset = 0; Size = 8; Align = 8; Repr = Repr.F64 }
                { CName = "ptr"; ClefName = "AsPtr"; Offset = 0; Size = 8; Align = 8; Repr = Repr.Pointer }
            |]
        }
        match HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 u with
        | Error e -> Error e
        | Ok () ->
            let ov : FarscapeOverlay = {
                ModuleName = "Farscape.Test.Union"
                Library = "c"
                TargetTriple = "x86_64-unknown-linux-gnu"
                Headers = [| "stdlib.h" |]
                Defines = Array.empty
                IncludeDirs = Array.empty
                OpenModules = Array.empty
                EmitHandles = true
                IncludeFunctions = Array.empty
                OpaqueHandles = Array.empty
                Structs = Array.empty
                Functions = Dictionary(StringComparer.Ordinal)
                Hypotheses = Array.empty
            }
            match ContractBuilder.buildAndEmit ov (Dictionary(StringComparer.Ordinal)) [| u |] with
            | Error e -> Error e
            | Ok gen -> crossDecodeWithBareWire gen.BareInterchangeBytes gen.Store)

    // -------------------------------------------------------------------------
    // 3. Negative Tests
    // -------------------------------------------------------------------------
    printfn "\n--- 3. Negative Tests ---"

    runTest "Negative: missing function in C header returns Error" (fun () ->
        let ov : FarscapeOverlay = {
            ModuleName = "Farscape.Test.MissingFn"
            Library = "c"
            TargetTriple = "x86_64-unknown-linux-gnu"
            Headers = [| "stdlib.h" |]
            Defines = Array.empty
            IncludeDirs = Array.empty
            OpenModules = Array.empty
            EmitHandles = true
            IncludeFunctions = [| "farscape_definitely_missing_c_symbol_42" |]
            OpaqueHandles = Array.empty
            Structs = Array.empty
            Functions = Dictionary(StringComparer.Ordinal)
            Hypotheses = Array.empty
        }
        match HeaderIngest.ingestFunctions ov with
        | Error e -> Error $"Expected AST dump to succeed before missing-fn check, got: {e}"
        | Ok cDecls ->
            match expectError (ContractBuilder.buildAndEmit ov cDecls Array.empty) "missing C function" with
            | Error e -> Error e
            | Ok errMsg ->
                check (errMsg.Contains("farscape_definitely_missing_c_symbol_42", StringComparison.Ordinal))
                    $"Error message did not name missing function: {errMsg}")

    runTest "Negative: malformed TOML (missing required [library] fields) returns Error" (fun () ->
        withTempFile "[library]\nmodule = \"OnlyModule\"\n" (fun path ->
            expectError (Overlay.parseFile path) "incomplete [library]" |> Result.map ignore))

    runTest "Negative: malformed TOML (unclosed section header) returns Error" (fun () ->
        withTempFile "[library\nmodule = \"M\"\nname = \"c\"\nheaders = [\"stdlib.h\"]\n" (fun path ->
            expectError (Overlay.parseFile path) "unclosed section header" |> Result.map ignore))

    runTest "Negative: malformed TOML (unclosed array literal) returns Error" (fun () ->
        withTempFile "[library]\nmodule = \"M\"\nname = \"c\"\nheaders = [\"stdlib.h\"\n" (fun path ->
            expectError (Overlay.parseFile path) "unclosed array literal" |> Result.map ignore))

    runTest "Negative: malformed TOML (unterminated string literal) returns Error" (fun () ->
        withTempFile "[library]\nmodule = \"M\nname = \"c\"\nheaders = [\"stdlib.h\"]\n" (fun path ->
            expectError (Overlay.parseFile path) "unterminated string" |> Result.map ignore))

    runTest "Negative: malformed TOML (non key-value garbage line) returns Error" (fun () ->
        withTempFile "[library]\nmodule = \"M\"\nname = \"c\"\nheaders = [\"stdlib.h\"]\nthis is not valid toml\n" (fun path ->
            expectError (Overlay.parseFile path) "garbage line" |> Result.map ignore))

    runTest "Negative: missing overlay file path returns Error" (fun () ->
        let bogus = Path.Combine(Path.GetTempPath(), $"does_not_exist_{Guid.NewGuid():N}.farscape.toml")
        expectError (Overlay.parseFile bogus) "missing file" |> Result.map ignore)

    runTest "Negative: misaligned AbiStruct fails BAREWire validation and PhgBoundaryStore.Validate()" (fun () ->
        let misaligned : MeasuredStruct = {
            CName = "struct bad_align"
            ClefName = "BadAlign"
            Size = 8
            Align = 4
            IsUnion = false
            Fields = [|
                { CName = "a"; ClefName = "A"; Offset = 2; Size = 4; Align = 4; Repr = Repr.I32 }
            |]
        }
        let store = PhgBoundaryStore()
        store.AddStruct("BadAlign", 8, 4, false, false, [|
            PhgBoundaryField("A", 2, 4, 4, BoundaryCarrierTag.Sint, int BoundaryWidthTag.W32, BoundaryAccessTag.ReadWrite)
        |]) |> ignore
        match expectError (HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 misaligned) "misaligned BAREWire struct",
              expectError (store.Validate()) "misaligned PhgBoundaryStore struct" with
        | Ok _, Ok e2 -> check (e2.Contains("CCS8207", StringComparison.Ordinal)) $"Expected CCS8207, got {e2}"
        | Error e, _ | _, Error e -> Error e)

    runTest "Negative: overlapping AbiStruct fields fail BAREWire validation and PhgBoundaryStore.Validate()" (fun () ->
        let overlapping : MeasuredStruct = {
            CName = "struct bad_overlap"
            ClefName = "BadOverlap"
            Size = 16
            Align = 8
            IsUnion = false
            Fields = [|
                { CName = "a"; ClefName = "A"; Offset = 0; Size = 8; Align = 8; Repr = Repr.I64 }
                { CName = "b"; ClefName = "B"; Offset = 4; Size = 8; Align = 8; Repr = Repr.I64 }
            |]
        }
        let store = PhgBoundaryStore()
        store.AddStruct("BadOverlap", 16, 8, false, false, [|
            PhgBoundaryField("A", 0, 8, 8, BoundaryCarrierTag.Sint, int BoundaryWidthTag.W64, BoundaryAccessTag.ReadWrite)
            PhgBoundaryField("B", 4, 8, 8, BoundaryCarrierTag.Sint, int BoundaryWidthTag.W64, BoundaryAccessTag.ReadWrite)
        |]) |> ignore
        match expectError (HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 overlapping) "overlapping BAREWire struct",
              expectError (store.Validate()) "overlapping PhgBoundaryStore struct" with
        | Ok _, Ok e2 -> check (e2.Contains("CCS8207", StringComparison.Ordinal)) $"Expected CCS8207, got {e2}"
        | Error e, _ | _, Error e -> Error e)

    runTest "Negative: unaligned AbiStruct size fails BAREWire validation, buildAndEmit, and PhgBoundaryStore.Validate()" (fun () ->
        let badSize : MeasuredStruct = {
            CName = "struct bad_size"
            ClefName = "BadSize"
            Size = 10
            Align = 8
            IsUnion = false
            Fields = [|
                { CName = "a"; ClefName = "A"; Offset = 0; Size = 8; Align = 8; Repr = Repr.U64 }
            |]
        }
        let ov : FarscapeOverlay = {
            ModuleName = "Farscape.Test.BadSize"
            Library = "c"
            TargetTriple = "x86_64-unknown-linux-gnu"
            Headers = [| "stdlib.h" |]
            Defines = Array.empty
            IncludeDirs = Array.empty
            OpenModules = Array.empty
            EmitHandles = true
            IncludeFunctions = Array.empty
            OpaqueHandles = Array.empty
            Structs = Array.empty
            Functions = Dictionary(StringComparer.Ordinal)
            Hypotheses = Array.empty
        }
        let store = PhgBoundaryStore()
        store.AddStruct("BadSize", 10, 8, false, false, [|
            PhgBoundaryField("A", 0, 8, 8, BoundaryCarrierTag.Uint, int BoundaryWidthTag.W64, BoundaryAccessTag.ReadWrite)
        |]) |> ignore
        match expectError (HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 badSize) "bad-size BAREWire struct",
              expectError (ContractBuilder.buildAndEmit ov (Dictionary(StringComparer.Ordinal)) [| badSize |]) "bad-size buildAndEmit",
              expectError (store.Validate()) "bad-size PhgBoundaryStore" with
        | Ok _, Ok _, Ok e3 -> check (e3.Contains("CCS8207", StringComparison.Ordinal)) $"Expected CCS8207, got {e3}"
        | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e)

    runTest "Negative: invalid AbiUnion (non-zero member offset / undersized union) fails BAREWire & PhgBoundaryStore" (fun () ->
        let badOffsetUnion : MeasuredStruct = {
            CName = "union bad_off"
            ClefName = "BadUnionOff"
            Size = 8
            Align = 8
            IsUnion = true
            Fields = [|
                { CName = "a"; ClefName = "A"; Offset = 4; Size = 4; Align = 4; Repr = Repr.I32 }
            |]
        }
        let undersizedUnion : MeasuredStruct = {
            CName = "union bad_sz"
            ClefName = "BadUnionSz"
            Size = 4
            Align = 4
            IsUnion = true
            Fields = [|
                { CName = "d"; ClefName = "D"; Offset = 0; Size = 8; Align = 8; Repr = Repr.F64 }
            |]
        }
        let store = PhgBoundaryStore()
        store.AddStruct("BadUnionSz", 4, 4, true, false, [|
            PhgBoundaryField("D", 0, 8, 8, BoundaryCarrierTag.Float, int BoundaryWidthTag.W64, BoundaryAccessTag.ReadWrite)
        |]) |> ignore
        match expectError (HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 badOffsetUnion) "union member offset != 0",
              expectError (HeaderIngest.validateMeasuredStruct Abi.sysvAmd64 undersizedUnion) "undersized union BAREWire",
              expectError (store.Validate()) "undersized union PhgBoundaryStore" with
        | Ok _, Ok _, Ok e3 -> check (e3.Contains("CCS8207", StringComparison.Ordinal)) $"Expected CCS8207, got {e3}"
        | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e)

    runTest "Negative: lintClefSurface rejects all forbidden tokens (dynamically constructed)" (fun () ->
        let forbiddenSamples = [|
            ("raw ptr 1", "let x : " + "native" + "ptr<byte> = NativeDefault.zeroed ()")
            ("raw ptr 2", "let x : " + "void" + "ptr = NativeDefault.zeroed ()")
            ("raw ptr 3", "let x : " + "native" + "int = 0n")
            ("sidecar ext lower", "// sidecar: output" + ".fb" + "nd")
            ("sidecar ext upper", "// sidecar: output" + ".FB" + "ND")
            ("dynamic loader", "let sym = " + "dl" + "sym h name")
            ("pointer prop", "let p = x" + ".Poi" + "nter")
            ("ptr module", "let v = " + "Pt" + "r.read p")
            ("ptr generic", "let p : " + "Pt" + "r<int> = NativeDefault.zeroed ()")
            ("pinvoke", "[<" + "Dll" + "Import(\"c\")>] extern int abs(int x)")
            ("quotation", "let q = " + "<" + "@ 1 + 1 @" + ">")
            ("expr type", "let e : " + "Ex" + "pr<int> = NativeDefault.zeroed ()")
            ("ntu width byte", "let buf : byte array = NativeDefault.zeroed ()")
            ("ntu width uint", "let x : uint = 0")
            ("ntu width uint64", "let x : uint64 = 0")
            ("ntu width int32", "let x : int32 = 0")
            ("ntu width float32", "let x : float32 = 0.0")
            ("placeholder zeroed", "val f () : int = NativeDefault.zeroed ()")
        |]
        let mutable err : string option = None
        for (label, sample) in forbiddenSamples do
            if err.IsNone then
                match ContractBuilder.lintClefSurface sample with
                | Ok () -> err <- Some $"lintClefSurface failed to reject '{label}'"
                | Error _ -> ()
        match err with
        | Some e -> Error e
        | None ->
            let clean = "module Clean\n[<FidelityExtern(\"c\", \"qsort\")>]\nval c_qsort ([<ByRef(ReadWrite); Abi(Uint8)>] buf: int array) ([<Abi(Uint64)>] n: int) (cb: FnPtr<CHandle<unit> -> int>) : unit\n"
            ContractBuilder.lintClefSurface clean)

    // -------------------------------------------------------------------------
    // 4. Adversarial C Header & Implicit-Conversion Hardening Suite
    // -------------------------------------------------------------------------
    Farscape.Tests.AdversarialTests.run runTest

    // -------------------------------------------------------------------------
    // 5. Live Multi-C-Lib Runtime & Fuzz Execution Suite (WSL2 Linux x86_64 ELFs)
    // -------------------------------------------------------------------------
    Farscape.Tests.LiveMultiCLibFuzzTests.run overlaysDir runTest

    printfn "\n=== Farscape.Tests Summary: %d passed, %d failed (total %d) ===" passed failed (passed + failed)
    if failed = 0 then 0 else 1
