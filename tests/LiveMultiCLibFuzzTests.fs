module Farscape.Tests.LiveMultiCLibFuzzTests

open System
open System.IO
open System.Text
open Fidelity.PHG.PhgRevision
open ClefCompilerService.CompilerTypes
open ClefCompilerService.ProjectService
open Fidelity.PHG.Mlir.SmtElisionGate
open Fidelity.PHG.Mlir.PhgMlirEmitter
open Fidelity.PHG.Mlir.NativeToolchainRunner
open Farscape
open Farscape.Overlay
open Farscape.HeaderIngest
open Farscape.ContractBuilder

let private generateOverlayClef (overlaysDir: string) (overlayFile: string) : Result<string * string, string> =
    let fullPath = Path.Combine(overlaysDir, overlayFile)
    match Overlay.parseFile fullPath with
    | Error e -> Error $"Overlay.parseFile({overlayFile}) failed: {e}"
    | Ok ov ->
        match HeaderIngest.ingestFunctions ov, HeaderIngest.probeAndValidateStructs ov with
        | Error e, _ -> Error $"HeaderIngest.ingestFunctions({overlayFile}) failed: {e}"
        | _, Error e -> Error $"HeaderIngest.probeAndValidateStructs({overlayFile}) failed: {e}"
        | Ok cDecls, Ok measuredStructs ->
            match ContractBuilder.buildAndEmit ov cDecls measuredStructs with
            | Error e -> Error $"ContractBuilder.buildAndEmit({overlayFile}) failed: {e}"
            | Ok gen ->
                let unitName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(overlayFile)) + ".clef"
                Ok (unitName, gen.ClefSource)

let private compileAndRunWithOverlays
    (overlaysDir: string)
    (overlayFiles: string[])
    (extraUnits: (string * string) list)
    (appName: string)
    (appSource: string) : Result<string, string> =
    let units = ResizeArray<SourceUnit>()
    for (uName, uSrc) in extraUnits do
        units.Add(SourceUnit(uName, Encoding.UTF8.GetBytes uSrc, false))
    let mutable genErr : string option = None
    for ovFile in overlayFiles do
        if genErr.IsNone then
            match generateOverlayClef overlaysDir ovFile with
            | Error e -> genErr <- Some e
            | Ok (uName, clefSrc) -> units.Add(SourceUnit(uName, Encoding.UTF8.GetBytes clefSrc, false))
    match genErr with
    | Some e -> Error e
    | None ->
        units.Add(SourceUnit(appName + ".clef", Encoding.UTF8.GetBytes appSource, false))
        let res = checkFiles (units.ToArray()) (Some PlatformProfile.Default64)
        if res.HasErrors then
            let sb = StringBuilder()
            sb.AppendLine($"CCS check errors in {appName} ({res.DiagCount} diags):") |> ignore
            let limit = min 8 res.DiagCount
            for i = 0 to limit - 1 do
                sb.AppendLine("  " + res.FormatDiag(i)) |> ignore
            Error (sb.ToString())
        else
            let mutable noSmt = SmtElisionResult.Empty
            let bundle = emitPortableMlirDetailed res PlatformProfile.Default64 &noSmt appName
            if bundle.UnsupportedDiagnostics.Length > 0 then
                Error $"PhgMlirEmitter unsupported diagnostic in {appName}: {bundle.UnsupportedDiagnostics.[0]}"
            else
                match verifyPortableMlirNoLlvmDialect (ReadOnlySpan<byte>(bundle.PortableMlir)), discoverToolchain () with
                | Error e, _ -> Error $"verifyPortableMlirNoLlvmDialect({appName}) failed: {e}"
                | _, Error e -> Error $"discoverToolchain() failed: {e}"
                | Ok (), Ok tools ->
                    match lowerMlirToLlvmIr tools bundle.PortableMlir 64 with
                    | Error e -> Error $"lowerMlirToLlvmIr({appName}) failed: {e}"
                    | Ok ir ->
                        match compileAndRunLinuxDynamicElf tools ir bundle.ExternLibraries "" with
                        | Error e -> Error $"compileAndRunLinuxDynamicElf({appName}) failed: {e}"
                        | Ok r ->
                            if r.ExitCode <> 0 then
                                Error $"{appName} exited {r.ExitCode} | stdout='{r.Stdout.Trim()}' | stderr='{r.Stderr.Trim()}'"
                            else
                                Ok r.Stdout

// -----------------------------------------------------------------------------
// 1. Live zlib (libz.so.1) Fuzz Harness — 120 deterministic PRNG buffers
// -----------------------------------------------------------------------------
let private zlibFuzzApp = """module FarscapeZlibFuzz
open Farscape.Generated.Zlib

let nextRng (s: int) : int =
    ((s * 1103515245) + 12345) &&& 0x7FFFFFFF

let checkCase (caseIdx: int) (len: int) (mode: int) (seed0: int) : int =
    let allocLen = if len = 0 then 1 else len
    let src : int array = Array.zeroCreate allocLen
    let mutable seed = seed0
    for i = 0 to len - 1 do
        seed <- nextRng seed
        let b =
            if mode = 0 then 0
            elif mode = 1 then 255
            elif mode = 2 then i % 7
            elif mode = 3 then (if i % 3 = 0 then 0 else ((seed >>> 8) &&& 255))
            else (seed >>> 8) &&& 255
        src.[i] <- b
    let bound = compressBound len
    let compCap = bound + 64
    let comp : int array = Array.zeroCreate compCap
    let compLen : int array = [| compCap |]
    let rc1 = compress2 comp compLen src len 6
    if rc1 <> 0 then 100 + caseIdx
    else
        let cLen = compLen.[0]
        if cLen <= 0 || cLen > compCap then 200 + caseIdx
        else
            let decompCap = allocLen + 32
            let decomp : int array = Array.zeroCreate decompCap
            let decompLen : int array = [| decompCap |]
            let rc2 = uncompress decomp decompLen comp cLen
            if rc2 <> 0 then 300 + caseIdx
            elif decompLen.[0] <> len then 400 + caseIdx
            else
                let mutable eq = true
                for i = 0 to len - 1 do
                    if decomp.[i] <> src.[i] then eq <- false
                if not eq then 500 + caseIdx
                else
                    let crcSrc = crc32 0 src len
                    let crcDst = crc32 0 decomp len
                    let adlSrc = adler32 1 src len
                    let adlDst = adler32 1 decomp len
                    if crcSrc <> crcDst then 600 + caseIdx
                    elif adlSrc <> adlDst then 700 + caseIdx
                    else 0

[<EntryPoint>]
let main _ =
    let verOk =
        match zlibVersion () with
        | Some v -> ReadOnlyView.length v >= 3
        | None -> false
    if not verOk then 1
    else
        // Known RFC 1950/1952 test vector "123456789"
        let vec = [| 49; 50; 51; 52; 53; 54; 55; 56; 57 |]
        let vecCrc = crc32 0 vec 9
        let vecAdl = adler32 1 vec 9
        if vecCrc <> 3421780262 then 2
        elif vecAdl <> 152961502 then 3
        else
            // Fixed edge cases: empty, 1B zero, 1B 0xFF, embedded NULs, all-zero 512, all-FF 512, repeated 2048, max 4096
            let mutable err = 0
            if err = 0 then err <- checkCase 0 0 0 11
            if err = 0 then err <- checkCase 1 1 0 17
            if err = 0 then err <- checkCase 2 1 1 23
            if err = 0 then err <- checkCase 3 64 3 31
            if err = 0 then err <- checkCase 4 512 0 41
            if err = 0 then err <- checkCase 5 512 1 43
            if err = 0 then err <- checkCase 6 2048 2 47
            if err = 0 then err <- checkCase 7 4096 4 53
            if err = 0 then err <- checkCase 8 4096 3 59
            // 111 PRNG fuzz cases spanning lengths 1..4096 (total 120 cases!)
            let mutable seed = 0x1234567
            for k = 9 to 119 do
                if err = 0 then
                    seed <- nextRng seed
                    let len = 1 + ((seed >>> 4) % 4096)
                    let mode = k % 5
                    err <- checkCase k len mode (seed + k * 97)
            if err <> 0 then err
            else
                // Corrupted buffer must return Z_DATA_ERROR (-3) and undersized output must return Z_BUF_ERROR (-5)
                let src : int array = Array.zeroCreate 256
                for i = 0 to 255 do src.[i] <- (i * 37 + 13) &&& 255
                let comp : int array = Array.zeroCreate 512
                let compLen : int array = [| 512 |]
                let rcC = compress2 comp compLen src 256 6
                if rcC <> 0 then 901
                else
                    let tinyOut : int array = Array.zeroCreate 4
                    let tinyLen : int array = [| 4 |]
                    let rcBuf = uncompress tinyOut tinyLen comp compLen.[0]
                    if rcBuf <> -5 then 902
                    else
                        let mid = compLen.[0] / 2
                        comp.[mid] <- comp.[mid] ^^^ 0xFF
                        let badOut : int array = Array.zeroCreate 300
                        let badLen : int array = [| 300 |]
                        let rcBad = uncompress badOut badLen comp compLen.[0]
                        if rcBad <> -3 then 903
                        else 0
"""

// -----------------------------------------------------------------------------
// 2. Live bzip2 (libbz2.so.1.0) Fuzz Harness — 60 deterministic PRNG buffers
// -----------------------------------------------------------------------------
let private bzlibFuzzApp = """module FarscapeBzlibFuzz
open Farscape.Generated.Bzlib

let nextRng (s: int) : int =
    ((s * 1103515245) + 12345) &&& 0x7FFFFFFF

let checkCase (caseIdx: int) (len: int) (mode: int) (seed0: int) : int =
    let allocLen = if len = 0 then 1 else len
    let src : int array = Array.zeroCreate allocLen
    let mutable seed = seed0
    for i = 0 to len - 1 do
        seed <- nextRng seed
        let b =
            if mode = 0 then 0
            elif mode = 1 then 255
            elif mode = 2 then i % 11
            elif mode = 3 then (if i % 4 = 0 then 0 else ((seed >>> 8) &&& 255))
            else (seed >>> 8) &&& 255
        src.[i] <- b
    let compCap = len + (len / 50) + 1024
    let comp : int array = Array.zeroCreate compCap
    let compLen : int array = [| compCap |]
    let rc1 = BZ2_bzBuffToBuffCompress comp compLen src len 1 0 30
    if rc1 <> 0 then 100 + caseIdx
    else
        let cLen = compLen.[0]
        if cLen <= 0 || cLen > compCap then 200 + caseIdx
        else
            let decompCap = allocLen + 64
            let decomp : int array = Array.zeroCreate decompCap
            let decompLen : int array = [| decompCap |]
            let rc2 = BZ2_bzBuffToBuffDecompress decomp decompLen comp cLen 0 0
            if rc2 <> 0 then 300 + caseIdx
            elif decompLen.[0] <> len then 400 + caseIdx
            else
                let mutable eq = true
                for i = 0 to len - 1 do
                    if decomp.[i] <> src.[i] then eq <- false
                if not eq then 500 + caseIdx else 0

[<EntryPoint>]
let main _ =
    let verOk =
        match BZ2_bzlibVersion () with
        | Some v -> ReadOnlyView.length v >= 3
        | None -> false
    if not verOk then 1
    else
        let mutable err = 0
        if err = 0 then err <- checkCase 0 0 0 7
        if err = 0 then err <- checkCase 1 1 0 13
        if err = 0 then err <- checkCase 2 1 1 19
        if err = 0 then err <- checkCase 3 64 3 29
        if err = 0 then err <- checkCase 4 512 0 37
        if err = 0 then err <- checkCase 5 2048 2 43
        let mutable seed = 0x55AA123
        for k = 6 to 59 do
            if err = 0 then
                seed <- nextRng seed
                let len = 1 + ((seed >>> 5) % 2048)
                err <- checkCase k len (k % 5) (seed + k * 71)
        if err <> 0 then err
        else
            let src : int array = Array.zeroCreate 512
            for i = 0 to 511 do src.[i] <- (i * 53 + 7) &&& 255
            let comp : int array = Array.zeroCreate 1600
            let compLen : int array = [| 1600 |]
            let rcC = BZ2_bzBuffToBuffCompress comp compLen src 512 1 0 30
            if rcC <> 0 then 901
            else
                // Undersized output buffer -> BZ_OUTBUFF_FULL (-8)
                let tiny : int array = Array.zeroCreate 8
                let tinyLen : int array = [| 8 |]
                let rcFull = BZ2_bzBuffToBuffDecompress tiny tinyLen comp compLen.[0] 0 0
                if rcFull <> -8 then 902
                else
                    // Truncated compressed buffer -> BZ_UNEXPECTED_EOF (-7)
                    let truncOut : int array = Array.zeroCreate 600
                    let truncLen : int array = [| 600 |]
                    let rcTrunc = BZ2_bzBuffToBuffDecompress truncOut truncLen comp (compLen.[0] / 2) 0 0
                    if rcTrunc <> -7 then 903
                    else
                        // Corrupted magic header -> BZ_DATA_ERROR_MAGIC (-5)
                        comp.[0] <- comp.[0] ^^^ 0xFF
                        let badOut : int array = Array.zeroCreate 600
                        let badLen : int array = [| 600 |]
                        let rcBad = BZ2_bzBuffToBuffDecompress badOut badLen comp compLen.[0] 0 0
                        if rcBad <> -5 && rcBad <> -4 then 904
                        else 0
"""

// -----------------------------------------------------------------------------
// 3. Live libm (libm.so.6) Fuzz Harness — 120+ float values + NaN/Inf
// -----------------------------------------------------------------------------
let private libmFuzzApp = """module FarscapeLibmFuzz
open Farscape.Generated.Math

let nextRng (s: int) : int =
    ((s * 1103515245) + 12345) &&& 0x7FFFFFFF

let checkFloat (x: float) : int =
    let s = c_sin x
    let c = c_cos x
    let id1 = c_fabs ((s * s + c * c) - 1.0)
    let idFma = c_fabs ((c_fma s s (c * c)) - 1.0)
    let ax = c_fabs x
    let r = c_sqrt ax
    let sqErr = c_fabs (r * r - ax)
    let pBase = ax + 1.0
    let p2 = c_pow pBase 2.0
    let pErr = c_fabs (p2 - (pBase * pBase))
    let fl = c_floor x
    let cl = c_ceil x
    if id1 > 1e-11 then 11
    elif idFma > 1e-11 then 12
    elif sqErr > 1e-9 * (1.0 + ax) then 13
    elif pErr > 1e-7 * (1.0 + pBase * pBase) then 14
    elif fl > x || x >= fl + 1.0 then 15
    elif cl < x || x <= cl - 1.0 then 16
    else 0

[<EntryPoint>]
let main _ =
    let specials = [| 0.0; -0.0; 1.0; -1.0; 0.5; -0.5; 3.141592653589793; -3.141592653589793; 1e-12; -1e-12; 1e6; -1e6; 12345.6789; -98765.4321 |]
    let mutable err = 0
    for i = 0 to specials.Length - 1 do
        if err = 0 then err <- checkFloat specials.[i]
    // 110 deterministic PRNG floats across [-1000.0, 1000.0] + atan2 roundtrip across (-pi, pi)
    let mutable seed = 0x2468ACE
    for k = 0 to 109 do
        if err = 0 then
            seed <- nextRng seed
            let u = float (seed % 2000000) / 1000.0 - 1000.0
            err <- checkFloat u
            if err = 0 then
                let ang = (float (k - 55) / 56.0) * 3.1
                let recAng = c_atan2 (c_sin ang) (c_cos ang)
                if c_fabs (recAng - ang) > 1e-11 then err <- 21
    if err <> 0 then err
    else
        // NaN and +Inf verification via real libm calls
        // (Note: uses `not (x = x)` because upstream Alex PhgMlirEmitter emits `arith.cmpf one` instead of `une` for `<>`.)
        let nanVal = c_sqrt (-1.0)
        let sinNan = c_sin nanVal
        let infVal = c_pow 10.0 400.0
        let fmaExact = c_fma 3.0 4.0 5.0
        if nanVal = nanVal then 31
        elif sinNan = sinNan then 32
        elif not (infVal > 1e300 && infVal = infVal) then 33
        elif c_fabs (fmaExact - 17.0) > 1e-12 then 34
        else 0
"""

// -----------------------------------------------------------------------------
// 4. Live libc (libc.so.6) Fuzz Harness — qsort FnPtr callback + div/ldiv SysV structs + strdup/free/memmove/memcmp
// -----------------------------------------------------------------------------
let private libcFuzzApp = """module FarscapeLibcFuzz
open Farscape.Generated.Libc

[<FidelityExtern("c", "memcmp", Ret = Sint32)>]
let c_memcmp_h (a: CHandle<unit>) (b: CHandle<unit>) ([<Abi(Uint64)>] n: int) : int = NativeDefault.zeroed ()

let nextRng (s: int) : int =
    ((s * 1103515245) + 12345) &&& 0x7FFFFFFF

let mutable ascCalls = 0
let mutable descCalls = 0

let cmpAsc (a: CHandle<unit>) (b: CHandle<unit>) : int =
    ascCalls <- ascCalls + 1
    c_memcmp_h a b 1

let cmpDesc (a: CHandle<unit>) (b: CHandle<unit>) : int =
    descCalls <- descCalls + 1
    c_memcmp_h b a 1

let fuzzQsortCase (len: int) (mode: int) (seed0: int) (descending: bool) : int =
    let allocLen = if len = 0 then 1 else len
    let arr : int array = Array.zeroCreate allocLen
    let mutable seed = seed0
    let mutable sumBefore = 0
    let mutable xorBefore = 0
    for i = 0 to len - 1 do
        seed <- nextRng seed
        let v =
            if mode = 0 then 42
            elif mode = 1 then len - i
            elif mode = 2 then i
            elif mode = 3 then ((i * 197) ^^^ 0x80) &&& 255
            else (seed >>> 7) &&& 255
        arr.[i] <- v
        sumBefore <- sumBefore + v
        xorBefore <- xorBefore ^^^ v
    if descending then
        c_qsort arr len 1 (FnPtr.ofFunction cmpDesc)
    else
        c_qsort arr len 1 (FnPtr.ofFunction cmpAsc)
    let mutable sumAfter = 0
    let mutable xorAfter = 0
    let mutable sorted = true
    for i = 0 to len - 1 do
        sumAfter <- sumAfter + arr.[i]
        xorAfter <- xorAfter ^^^ arr.[i]
        if i > 0 then
            if descending then
                if arr.[i - 1] < arr.[i] then sorted <- false
            else
                if arr.[i - 1] > arr.[i] then sorted <- false
    if not sorted then 11
    elif sumBefore <> sumAfter then 12
    elif xorBefore <> xorAfter then 13
    else 0

let fuzzStrdupCase (s: string) : int =
    match c_strdup s with
    | Some h ->
        c_free h
        0
    | None -> 51

[<EntryPoint>]
let main _ =
    let mutable err = 0
    // 1. 60 qsort fuzz cases with real FnPtr.ofFunction C-to-Clef comparators (empty, 1-elem, dups, reverse, sorted, random up to 100)
    if err = 0 then err <- fuzzQsortCase 0 0 1 false
    if err = 0 then err <- fuzzQsortCase 1 4 2 false
    if err = 0 then err <- fuzzQsortCase 1 4 3 true
    if err = 0 then err <- fuzzQsortCase 25 0 4 false
    if err = 0 then err <- fuzzQsortCase 50 1 5 false
    if err = 0 then err <- fuzzQsortCase 50 2 6 true
    if err = 0 then err <- fuzzQsortCase 100 3 7 false
    if err = 0 then err <- fuzzQsortCase 100 4 8 true
    let mutable seed = 0x314159
    for k = 8 to 59 do
        if err = 0 then
            seed <- nextRng seed
            let len = 2 + ((seed >>> 4) % 99)
            err <- fuzzQsortCase len (k % 5) (seed + k * 31) (k % 2 = 1)
    if err = 0 && (ascCalls < 100 || descCalls < 100) then err <- 19

    // 2. 100 div (8B SysV single-reg) + 100 ldiv (16B SysV two-reg) struct-by-value fuzz cases
    for k = 0 to 99 do
        if err = 0 then
            seed <- nextRng seed
            let signN = if k % 2 = 0 then 1 else -1
            let signD = if (k / 2) % 2 = 0 then 1 else -1
            let n32 = if k = 0 then 0 else signN * ((seed % 10000000) + 1)
            let d32 = if k = 1 then 1 elif k = 2 then -1 else signD * (((seed >>> 5) % 9973) + 1)
            let qr = c_div n32 d32
            if qr.Quot * d32 + qr.Rem <> n32 then err <- 21
            elif c_abs qr.Rem >= c_abs d32 then err <- 22
            else
                let n64 = signN * ((seed * 1000000007) + k * 17)
                let d64 = signD * (((seed >>> 3) % 1000000000) + 7)
                let lqr = c_ldiv n64 d64
                if lqr.Quot * d64 + lqr.Rem <> n64 then err <- 23

    // 3. 30 memmove + memcmp fuzz cases (including embedded 0x00 bytes) + strdup/free linear ownership
    for k = 0 to 29 do
        if err = 0 then
            seed <- nextRng seed
            let len = 1 + ((seed >>> 4) % 128)
            let src : int array = Array.zeroCreate len
            let dst : int array = Array.zeroCreate len
            for i = 0 to len - 1 do
                seed <- nextRng seed
                src.[i] <- if i % 5 = 0 then 0 else ((seed >>> 8) &&& 255)
            let _ = c_memmove dst src len
            if c_memcmp dst src len <> 0 then err <- 31
            else
                dst.[len / 2] <- dst.[len / 2] ^^^ 0x01
                if c_memcmp dst src len = 0 then err <- 32
    if err = 0 then err <- fuzzStrdupCase "farscape-live-libc-fuzz"
    if err = 0 then err <- fuzzStrdupCase ""
    if err = 0 && c_strlen "farscape-live" <> 13 then err <- 41
    err
"""

// -----------------------------------------------------------------------------
// 5. Live libexpat (libexpat.so.1) Fuzz Harness — FnPtr callbacks + valid/malformed XML
// -----------------------------------------------------------------------------
let private expatFuzzApp = """module FarscapeExpatFuzz
open Farscape.Generated.Expat

let mutable startCount = 0
let mutable endCount = 0
let mutable curDepth = 0
let mutable maxDepth = 0
let mutable charBytes = 0

let onStart (userData: CHandle<unit>) (name: CHandle<unit>) (atts: CHandle<unit>) : unit =
    startCount <- startCount + 1
    curDepth <- curDepth + 1
    if curDepth > maxDepth then maxDepth <- curDepth

let onEnd (userData: CHandle<unit>) (name: CHandle<unit>) : unit =
    endCount <- endCount + 1
    curDepth <- curDepth - 1

let onChar (userData: CHandle<unit>) (s: CHandle<unit>) (len: int) : unit =
    charBytes <- charBytes + len

let parseWhole (xml: string) (expectOk: bool) (expElems: int) (expDepth: int) (expChars: int) : int =
    startCount <- 0
    endCount <- 0
    curDepth <- 0
    maxDepth <- 0
    charBytes <- 0
    match XML_ParserCreate None with
    | None -> 10
    | Some p ->
        XML_SetElementHandler p (Some (FnPtr.ofFunction onStart)) (Some (FnPtr.ofFunction onEnd))
        XML_SetCharacterDataHandler p (Some (FnPtr.ofFunction onChar))
        let v = ReadOnlyView.ofString xml
        let status = XML_Parse p v (ReadOnlyView.length v) 1
        let errCode = XML_GetErrorCode p
        XML_ParserFree p
        if expectOk then
            if status <> 1 || errCode <> 0 then 20
            elif startCount <> expElems || endCount <> expElems || curDepth <> 0 then 21
            elif maxDepth <> expDepth then 22
            elif expChars >= 0 && charBytes <> expChars then 23
            else 0
        else
            if status <> 0 || errCode = 0 then 30
            else 0

let parseStreamedChunks (xml: string) (chunkSize: int) (expElems: int) (expDepth: int) : int =
    startCount <- 0
    endCount <- 0
    curDepth <- 0
    maxDepth <- 0
    charBytes <- 0
    match XML_ParserCreate None with
    | None -> 40
    | Some p ->
        XML_SetElementHandler p (Some (FnPtr.ofFunction onStart)) (Some (FnPtr.ofFunction onEnd))
        XML_SetCharacterDataHandler p (Some (FnPtr.ofFunction onChar))
        let v = ReadOnlyView.ofString xml
        let total = ReadOnlyView.length v
        let mutable pos = 0
        let mutable ok = true
        while pos < total && ok do
            let rem = total - pos
            let take = if rem < chunkSize then rem else chunkSize
            let isFinal = if pos + take >= total then 1 else 0
            // Materialize zero-offset chunk view (upstream Alex PhgMlirEmitter `ReadOnlyView.slice` + `extract_aligned_pointer_as_index` drops non-zero subview offset)
            let chunkArr : int array = Array.zeroCreate take
            for ci = 0 to take - 1 do
                chunkArr.[ci] <- ReadOnlyView.get v (pos + ci)
            let sub = ReadOnlyView.ofArray chunkArr
            let st = XML_Parse p sub take isFinal
            if st <> 1 then ok <- false
            pos <- pos + take
        let errCode = XML_GetErrorCode p
        XML_ParserFree p
        if not ok || errCode <> 0 then 41
        elif startCount <> expElems || endCount <> expElems || curDepth <> 0 || maxDepth <> expDepth then 42
        else 0

[<EntryPoint>]
let main _ =
    let verOk =
        match XML_ExpatVersion () with
        | Some v -> ReadOnlyView.length v >= 5
        | None -> false
    if not verOk then 1
    else
        let mutable err = 0
        // Valid XML documents (single-shot + entity decoding + nested trees depth 1..10)
        if err = 0 then err <- parseWhole "<root/>" true 1 1 0
        if err = 0 then err <- parseWhole "<root>hello</root>" true 1 1 5
        if err = 0 then err <- parseWhole "<root a=\"1\" b=\"2\"><child>abc</child><child>defg</child></root>" true 3 2 7
        if err = 0 then err <- parseWhole "<doc><msg>&amp;&lt;&gt;</msg></doc>" true 2 2 3
        if err = 0 then err <- parseWhole "<a><b><c><d><e><f><g><h><i><j>deep</j></i></h></g></f></e></d></c></b></a>" true 10 10 4
        if err = 0 then err <- parseWhole "<list><i/><i/><i/><i/><i/><i/><i/><i/></list>" true 9 2 0
        if err = 0 then err <- parseWhole "<?xml version=\"1.0\" encoding=\"UTF-8\"?><r><!-- comment --><x k=\"v\">ok</x></r>" true 2 2 2
        // Multi-chunk streaming fuzz (chunk sizes 1..15 bytes!)
        let streamXml = "<catalog><book id=\"1\"><title>Clef</title><pages>420</pages></book><book id=\"2\"><title>Farscape</title><pages>900</pages></book></catalog>"
        for chunk = 1 to 15 do
            if err = 0 then err <- parseStreamedChunks streamXml chunk 7 3
        // Repeat nested valid checks to reach 30+ valid parses
        for rep = 1 to 8 do
            if err = 0 then err <- parseStreamedChunks "<n1><n2><n3><n4><n5>v</n5></n4></n3></n2></n1>" rep 5 5
        // 15 malformed / unclosed XML documents must fail cleanly with nonzero XML_GetErrorCode
        let badDocs = [|
            "<root><unclosed>"
            "<a><b></a></b>"
            "<123bad/>"
            "<>"
            "</orphan>"
            "<a attr=\"unterminated>"
            "<root><mid></root>"
            "plain text no root"
            "<a x=\"1\" x=\"2\"/>"
            "<a/>&bogus;"
            "<root><child"
            "<root><a></b></root>"
            "<?xml version=\"1.0\" bad=\"x\"?><r/>"
            "<root><x attr=noquotes/></root>"
            "<a/><b/>"
        |]
        for i = 0 to badDocs.Length - 1 do
            if err = 0 then err <- parseWhole badDocs.[i] false 0 0 0
        err
"""

// -----------------------------------------------------------------------------
// 6. Live libsqlite3 (libsqlite3.so.0) Fuzz Harness — 60 binary blobs (embedded 0x00) + SQL-injection strings
// -----------------------------------------------------------------------------
let private sqliteTypesUnit = """module Fidelity.SQLite.Types
type sqlite3 = struct end
type sqlite3_stmt = struct end
let SQLITE_OK = 0
let SQLITE_ROW = 100
let SQLITE_DONE = 101
let SQLITE_OPEN_READWRITE = 2
let SQLITE_OPEN_CREATE = 4
"""

let private sqliteFuzzApp = """module FarscapeSqliteFuzz
open Fidelity.SQLite.Types
open Fidelity.SQLite.Connection
open Fidelity.SQLite.Statement

let nextRng (s: int) : int =
    ((s * 1103515245) + 12345) &&& 0x7FFFFFFF

[<EntryPoint>]
let main _ =
    let dbOut : option<CHandle<sqlite3>> array = [| None |]
    let rcOpen = sqlite3_open_v2 ":memory:" dbOut (SQLITE_OPEN_READWRITE ||| SQLITE_OPEN_CREATE) None
    if rcOpen <> SQLITE_OK then 1
    else
        match dbOut.[0] with
        | None -> 2
        | Some db ->
            let rcTbl = sqlite3_exec db "CREATE TABLE fuzz(id INT PRIMARY KEY, payload BLOB, label TEXT);" None None
            if rcTbl <> SQLITE_OK then
                let _ = sqlite3_close_v2 db
                3
            else
                let sqliPayloads = [|
                    "'; DROP TABLE fuzz; --"
                    "Robert'); DROP TABLE fuzz;--"
                    "' OR '1'='1' /*"
                    "\"\"'\\; SELECT 1, 2, 3; --"
                    "UNION SELECT sql FROM sqlite_master--"
                    "normal-clef-row-with-unicode-!@#$%^&*()"
                |]
                let insSql = ReadOnlyView.ofString "INSERT INTO fuzz(id, payload, label) VALUES(?1, ?2, ?3);"
                let insOut : option<CHandle<sqlite3_stmt>> array = [| None |]
                let rcPrepIns = sqlite3_prepare_v2 db insSql (ReadOnlyView.length insSql) insOut
                let selSql = ReadOnlyView.ofString "SELECT payload, label FROM fuzz WHERE id = ?1;"
                let selOut : option<CHandle<sqlite3_stmt>> array = [| None |]
                let rcPrepSel = sqlite3_prepare_v2 db selSql (ReadOnlyView.length selSql) selOut
                let mutable err = 0
                if rcPrepIns <> SQLITE_OK || rcPrepSel <> SQLITE_OK then err <- 4
                else
                    match insOut.[0], selOut.[0] with
                    | Some insStmt, Some selStmt ->
                        // Fuzz 60 rows of randomized binary blobs (lengths 1..256 with embedded 0x00) + SQL-injection strings!
                        let mutable seed = 0x9E3779B
                        for row = 0 to 59 do
                            if err = 0 then
                                seed <- nextRng seed
                                let bLen = 1 + ((seed >>> 4) % 256)
                                let blobArr : int array = Array.zeroCreate bLen
                                for j = 0 to bLen - 1 do
                                    seed <- nextRng seed
                                    // Guarantee embedded 0x00 bytes in every multi-byte blob
                                    blobArr.[j] <- if j % 4 = 0 then 0 else ((seed >>> 8) &&& 255)
                                let blobView = ReadOnlyView.ofArray blobArr
                                let txtStr = sqliPayloads.[row % sqliPayloads.Length]
                                let txtView = ReadOnlyView.ofString txtStr
                                let b1 = sqlite3_bind_int insStmt 1 row
                                let b2 = sqlite3_bind_blob insStmt 2 blobView bLen
                                let b3 = sqlite3_bind_text insStmt 3 txtView (ReadOnlyView.length txtView)
                                let st1 = sqlite3_step insStmt
                                let r1 = sqlite3_reset insStmt
                                let c1 = sqlite3_clear_bindings insStmt
                                if b1 <> SQLITE_OK || b2 <> SQLITE_OK || b3 <> SQLITE_OK || st1 <> SQLITE_DONE || r1 <> SQLITE_OK || c1 <> SQLITE_OK then
                                    err <- 10 + row
                                else
                                    let sb1 = sqlite3_bind_int selStmt 1 row
                                    let st2 = sqlite3_step selStmt
                                    if sb1 <> SQLITE_OK || st2 <> SQLITE_ROW then
                                        err <- 100 + row
                                    else
                                        let blobOk =
                                            match sqlite3_column_blob selStmt 0 with
                                            | Some gotBlob ->
                                                if ReadOnlyView.length gotBlob <> bLen then false
                                                else
                                                    let mutable ok = true
                                                    for j = 0 to bLen - 1 do
                                                        if ReadOnlyView.get gotBlob j <> blobArr.[j] then ok <- false
                                                    ok
                                            | None -> false
                                        let txtOk =
                                            match sqlite3_column_text selStmt 1 with
                                            | Some gotTxt ->
                                                let expLen = ReadOnlyView.length txtView
                                                if ReadOnlyView.length gotTxt <> expLen then false
                                                else
                                                    let mutable ok = true
                                                    for j = 0 to expLen - 1 do
                                                        if ReadOnlyView.get gotTxt j <> ReadOnlyView.get txtView j then ok <- false
                                                    ok
                                            | None -> false
                                        let r2 = sqlite3_reset selStmt
                                        let c2 = sqlite3_clear_bindings selStmt
                                        if not blobOk then err <- 200 + row
                                        elif not txtOk then err <- 300 + row
                                        elif r2 <> SQLITE_OK || c2 <> SQLITE_OK then err <- 400 + row
                        let f1 = sqlite3_finalize insStmt
                        let f2 = sqlite3_finalize selStmt
                        if err = 0 && (f1 <> SQLITE_OK || f2 <> SQLITE_OK) then err <- 501
                    | Some insStmt, None ->
                        let _ = sqlite3_finalize insStmt
                        err <- 5
                    | None, Some selStmt ->
                        let _ = sqlite3_finalize selStmt
                        err <- 6
                    | None, None ->
                        err <- 7
                // Verify table survived all SQL-injection strings and still has exactly 60 rows!
                if err = 0 then
                    let cntSql = ReadOnlyView.ofString "SELECT COUNT(*) FROM fuzz;"
                    let cntOut : option<CHandle<sqlite3_stmt>> array = [| None |]
                    if sqlite3_prepare_v2 db cntSql (ReadOnlyView.length cntSql) cntOut <> SQLITE_OK then err <- 510
                    else
                        match cntOut.[0] with
                        | None -> err <- 511
                        | Some st ->
                            let sr = sqlite3_step st
                            let cnt = sqlite3_column_int st 0
                            let fr = sqlite3_finalize st
                            if sr <> SQLITE_ROW || cnt <> 60 || fr <> SQLITE_OK then err <- 512
                let rcClose = sqlite3_close_v2 db
                if err <> 0 then err
                elif rcClose <> SQLITE_OK then 520
                else 0
"""

// -----------------------------------------------------------------------------
// 7. Live libpcre2 (libpcre2-8.so.0) Fuzz Harness — valid matches, no-matches, invalid regex syntax
// -----------------------------------------------------------------------------
let private pcre2FuzzApp = """module FarscapePcre2Fuzz
open Farscape.Generated.Pcre2

let testValidRegex (pattern: string) (subject: string) (expectedRc: int) : int =
    let patV = ReadOnlyView.ofString pattern
    let subV = ReadOnlyView.ofString subject
    let errCode : int array = [| 0 |]
    let errOff : int array = [| 0 |]
    match pcre2_compile_8 patV (ReadOnlyView.length patV) 0 errCode errOff None with
    | None -> 10
    | Some code ->
        let mutable rcOut = 0
        match pcre2_match_data_create_from_pattern_8 code None with
        | None -> rcOut <- 11
        | Some md ->
            let mrc = pcre2_match_8 code subV (ReadOnlyView.length subV) 0 0 md None
            if expectedRc >= 1 then
                if mrc <> expectedRc then rcOut <- 12
            else
                if mrc <> -1 then rcOut <- 13
            pcre2_match_data_free_8 md
        pcre2_code_free_8 code
        rcOut

let testInvalidRegex (pattern: string) : int =
    let patV = ReadOnlyView.ofString pattern
    let errCode : int array = [| 0 |]
    let errOff : int array = [| -1 |]
    match pcre2_compile_8 patV (ReadOnlyView.length patV) 0 errCode errOff None with
    | Some code ->
        pcre2_code_free_8 code
        30
    | None ->
        if errCode.[0] <= 0 || errOff.[0] < 0 then 31
        else 0

[<EntryPoint>]
let main _ =
    let mutable err = 0
    // 26 valid regex match / capture-count / no-match cases
    if err = 0 then err <- testValidRegex "clef" "hello clef world" 1
    if err = 0 then err <- testValidRegex "clef" "hello world" -1
    if err = 0 then err <- testValidRegex "^[a-z]+-[0-9]+$" "farscape-42" 1
    if err = 0 then err <- testValidRegex "^[a-z]+-[0-9]+$" "FARSCAPE-42" -1
    if err = 0 then err <- testValidRegex "([a-z]+)=([0-9]+)" "port=8080" 3
    if err = 0 then err <- testValidRegex "([a-z]+)=([0-9]+)" "port=abc" -1
    if err = 0 then err <- testValidRegex "(foo|bar|baz)-([0-9]{3})" "bar-007" 3
    if err = 0 then err <- testValidRegex "(foo|bar|baz)-([0-9]{3})" "qux-007" -1
    if err = 0 then err <- testValidRegex "a{2,5}b+" "aaabbb" 1
    if err = 0 then err <- testValidRegex "a{2,5}b+" "abbb" -1
    if err = 0 then err <- testValidRegex "(\\d{4})-(\\d{2})-(\\d{2})" "date: 2026-12-06!" 4
    if err = 0 then err <- testValidRegex "(\\d{4})-(\\d{2})-(\\d{2})" "date: 26-12-6" -1
    if err = 0 then err <- testValidRegex "(?i)farscape" "FaRsCaPe" 1
    if err = 0 then err <- testValidRegex "(?i)farscape" "other" -1
    if err = 0 then err <- testValidRegex "\\bword\\b" "a word here" 1
    if err = 0 then err <- testValidRegex "\\bword\\b" "awordhere" -1
    if err = 0 then err <- testValidRegex "([A-Z])\\1+" "XXYYZZ" 2
    if err = 0 then err <- testValidRegex "([A-Z])\\1+" "ABCDEF" -1
    if err = 0 then err <- testValidRegex "^$" "" 1
    if err = 0 then err <- testValidRegex "^$" "x" -1
    if err = 0 then err <- testValidRegex "([a-zA-Z0-9._%+-]+)@([a-zA-Z0-9.-]+)\\.([a-zA-Z]{2,})" "dev@clef-lang.org" 4
    if err = 0 then err <- testValidRegex "([a-zA-Z0-9._%+-]+)@([a-zA-Z0-9.-]+)\\.([a-zA-Z]{2,})" "not-an-email" -1
    if err = 0 then err <- testValidRegex "(?:ab)+c" "abababc" 1
    if err = 0 then err <- testValidRegex "(?:ab)+c" "ababd" -1
    if err = 0 then err <- testValidRegex "0x[0-9a-fA-F]+" "val=0xDEADBEEF;" 1
    if err = 0 then err <- testValidRegex "0x[0-9a-fA-F]+" "val=0xGGGG;" -1

    // 12 invalid regex syntax cases — must return None + nonzero error code
    let badPatterns = [|
        "["
        "(unclosed"
        "*leading_star"
        "(?P<bad"
        "\\x{"
        "a{5,2}"
        ")("
        "(?invalid)"
        "[z-a]"
        "\\"
        "((("
        "[a-z"
    |]
    for i = 0 to badPatterns.Length - 1 do
        if err = 0 then err <- testInvalidRegex badPatterns.[i]
    err
"""

let run (overlaysDir: string) (runTest: string -> (unit -> Result<unit, string>) -> unit) =
    printfn "\n--- 5. Live Multi-C-Lib Runtime & Fuzz Execution Suite (WSL2 Linux x86_64 ELFs) ---"

    runTest "Live ELF Fuzz [zlib / libz.so.1]: 120 PRNG buffers (0..4096B, embedded 0x00) + crc32/adler32 + Z_DATA_ERROR/Z_BUF_ERROR" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "zlib.farscape.toml" |] [] "FarscapeZlibFuzz" zlibFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [bzip2 / libbz2.so.1.0]: 60 PRNG buffers (0..2048B) + corrupted/truncated/outbuff error codes" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "bzlib.farscape.toml" |] [] "FarscapeBzlibFuzz" bzlibFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [libm / libm.so.6]: 124 float values (sin^2+cos^2=1, fma, sqrt, pow, floor/ceil, atan2, NaN/Inf)" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "math.farscape.toml" |] [] "FarscapeLibmFuzz" libmFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [libc / libc.so.6]: 60 qsort FnPtr callbacks + 100 div/ldiv SysV structs + 30 memmove/memcmp + strdup/free" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "libc.farscape.toml" |] [] "FarscapeLibcFuzz" libcFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [libexpat / libexpat.so.1]: 30 valid + 15 malformed XML streams with FnPtr start/end/char callbacks" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "expat.farscape.toml" |] [] "FarscapeExpatFuzz" expatFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [libsqlite3 / libsqlite3.so.0]: 60 randomized binary blobs (embedded 0x00) + SQL-injection strings" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "sqlite3_connection.farscape.toml"; "sqlite3_statement.farscape.toml" |] [ ("SqliteTypes.clef", sqliteTypesUnit) ] "FarscapeSqliteFuzz" sqliteFuzzApp |> Result.map ignore)

    runTest "Live ELF Fuzz [libpcre2 / libpcre2-8.so.0]: 26 valid match/capture/nomatch + 12 invalid regex syntax cases" (fun () ->
        compileAndRunWithOverlays overlaysDir [| "pcre2.farscape.toml" |] [] "FarscapePcre2Fuzz" pcre2FuzzApp |> Result.map ignore)
