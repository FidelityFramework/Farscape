module Farscape.ContractBuilder

open System
open System.Collections.Generic
open System.Text
open BAREWire.Hardware
open Fidelity.PHG.GeneratedBoundaryPlan
open Fidelity.PHG.PhgBoundaryStore
open Farscape.Overlay
open Farscape.HeaderIngest

/// Forbidden tokens banned from Farscape pure `.clef` output (hard fail-closed lint!).
let private forbiddenTokens = [|
    "native" + "ptr"
    "void" + "ptr"
    "native" + "int"
    "dlsym"
    ".Pointer"
    "DllImport"
    "<@"
    "Expr<"
|]

/// Forbidden identifier-boundary tokens (must not match legitimate `FnPtr<...>` / `FnPtr.*`).
let private forbiddenBoundaryTokens = [|
    "Ptr."
    "Ptr<"
|]

let private forbiddenCaseInsensitiveTokens = [|
    ".fb" + "nd"
|]

let private containsAtWordBoundary (src: string) (tok: string) : bool =
    let mutable found = false
    let mutable startIdx = 0
    while not found && startIdx < src.Length do
        let idx = src.IndexOf(tok, startIdx, StringComparison.Ordinal)
        if idx < 0 then
            startIdx <- src.Length
        else
            let prevIsIdent = idx > 0 && (Char.IsLetterOrDigit(src.[idx - 1]) || src.[idx - 1] = '_')
            if not prevIsIdent then found <- true
            else startIdx <- idx + 1
    found

let private forbiddenWidthTypeTokens = [|
    "int8"; "uint8"; "byte"; "sbyte"
    "int16"; "uint16"; "int32"; "uint32"; "int64"; "uint64"
    "uint"; "float32"; "float64"; "single"; "double"
|]

let private containsExactWord (src: string) (word: string) : bool =
    let mutable found = false
    let mutable startIdx = 0
    while not found && startIdx < src.Length do
        let idx = src.IndexOf(word, startIdx, StringComparison.Ordinal)
        if idx < 0 then
            startIdx <- src.Length
        else
            let prevIsIdent = idx > 0 && (Char.IsLetterOrDigit(src.[idx - 1]) || src.[idx - 1] = '_')
            let endIdx = idx + word.Length
            let nextIsIdent = endIdx < src.Length && (Char.IsLetterOrDigit(src.[endIdx]) || src.[endIdx] = '_')
            if not prevIsIdent && not nextIsIdent then found <- true
            else startIdx <- idx + 1
    found

/// Strip `//...` comments, string literals, and `[<...>]` attributes so pure-NTU type lint only inspects Clef type/value syntax.
let private stripCommentsAndAttrs (src: string) : string =
    let sb = StringBuilder(src.Length)
    let mutable i = 0
    let mutable attrDepth = 0
    let mutable inStr = false
    while i < src.Length do
        let c = src.[i]
        if inStr then
            if c = '\\' && i + 1 < src.Length then i <- i + 2
            elif c = '"' then inStr <- false; i <- i + 1
            else i <- i + 1
        elif attrDepth > 0 then
            if c = '>' && i + 1 < src.Length && src.[i + 1] = ']' then
                attrDepth <- attrDepth - 1
                sb.Append(' ') |> ignore
                i <- i + 2
            else i <- i + 1
        elif c = '/' && i + 1 < src.Length && src.[i + 1] = '/' then
            while i < src.Length && src.[i] <> '\n' do i <- i + 1
        elif c = '"' then
            inStr <- true
            sb.Append(' ') |> ignore
            i <- i + 1
        elif c = '[' && i + 1 < src.Length && src.[i + 1] = '<' then
            attrDepth <- attrDepth + 1
            sb.Append(' ') |> ignore
            i <- i + 2
        else
            sb.Append(c) |> ignore
            i <- i + 1
    sb.ToString()

/// Hard fail-closed surface linter: refuses any `.clef` output containing legacy pointer/quotation/dlsym/sidecar/width-type vestiges.
let lintClefSurface (clefSource: string) : Result<unit, string> =
    let mutable violation : string option = None
    for tok in forbiddenTokens do
        if violation.IsNone && clefSource.Contains(tok, StringComparison.Ordinal) then
            violation <- Some $"Farscape lint violation: forbidden token '{tok}' found in generated .clef surface"
    for tok in forbiddenBoundaryTokens do
        if violation.IsNone && containsAtWordBoundary clefSource tok then
            violation <- Some $"Farscape lint violation: forbidden token '{tok}' found in generated .clef surface"
    for tok in forbiddenCaseInsensitiveTokens do
        if violation.IsNone && clefSource.Contains(tok, StringComparison.OrdinalIgnoreCase) then
            violation <- Some $"Farscape lint violation: forbidden token '{tok}' found in generated .clef surface"
    if violation.IsNone then
        let codeOnly = stripCommentsAndAttrs clefSource
        for w in forbiddenWidthTypeTokens do
            if violation.IsNone && containsExactWord codeOnly w then
                violation <- Some $"Farscape lint violation (CCS8706): forbidden width-named type '{w}' found in generated .clef surface"
    match violation with
    | Some e -> Error e
    | None -> Ok ()

let private parseAbiName (name: string) : Result<struct (byte * int * string), string> =
    match name.Trim() with
    | "Sint8"  -> Ok (struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W8, "Sint8"))
    | "Sint16" -> Ok (struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W16, "Sint16"))
    | "Sint32" -> Ok (struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W32, "Sint32"))
    | "Sint64" -> Ok (struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W64, "Sint64"))
    | "Uint8"  -> Ok (struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W8, "Uint8"))
    | "Uint16" -> Ok (struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W16, "Uint16"))
    | "Uint32" -> Ok (struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W32, "Uint32"))
    | "Uint64" -> Ok (struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W64, "Uint64"))
    | "Float32" -> Ok (struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W32, "Float32"))
    | "Float64" -> Ok (struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W64, "Float64"))
    | "OpaqueHandle" -> Ok (struct (BoundaryCarrierTag.OpaqueHandle, 0, "OpaqueHandle"))
    | "Bool" -> Ok (struct (BoundaryCarrierTag.Bool, 0, "Bool"))
    | "Void" -> Ok (struct (BoundaryCarrierTag.Void, 0, "Void"))
    | other -> Error $"Unknown ABI carrier name '{other}'"

/// Map a Clang desugared C type string into `(CarrierTag, WidthOrAux, abiAttrNameOpt, defaultClefType)`.
let private classifyCType
    (desugared: string)
    (qual: string)
    (handleMap: Dictionary<string, string>) : struct (byte * int * string option * string) =
    let d = desugared.Replace("restrict", "").Replace("volatile", "").Trim()
    let q = qual.Replace("restrict", "").Replace("volatile", "").Trim()
    let isConstCharPtr =
        d = "const char *" || d = "const unsigned char *" || q = "const char *" || q = "const unsigned char *"
    if d = "void" then
        struct (BoundaryCarrierTag.Void, 0, None, "unit")
    elif d = "_Bool" || d = "bool" then
        struct (BoundaryCarrierTag.Bool, 0, None, "bool")
    elif d.Contains("(*)") then
        struct (BoundaryCarrierTag.FnEntry, -1, None, "FnPtr<CHandle<unit> -> int>")
    elif d.Contains("*") then
        // Check if pointing to a declared opaque handle struct (e.g. `sqlite3 *` -> `CHandle<SqliteDb>`)
        let basePart = d.Replace("const ", "").Replace("struct ", "").Replace("*", "").Trim()
        let qBasePart = q.Replace("const ", "").Replace("struct ", "").Replace("*", "").Trim()
        let handleOpt =
            match handleMap.TryGetValue(qBasePart) with
            | true, h -> Some h
            | false, _ ->
                match handleMap.TryGetValue(basePart) with
                | true, h -> Some h
                | false, _ -> None
        match handleOpt with
        | Some h -> struct (BoundaryCarrierTag.OpaqueHandle, 0, None, $"CHandle<{h}>")
        | None when isConstCharPtr -> struct (BoundaryCarrierTag.OpaqueHandle, 0, None, "string")
        | None -> struct (BoundaryCarrierTag.OpaqueHandle, 0, None, "CHandle<unit>")
    elif d = "signed char" || d = "char" then
        struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W8, Some "Sint8", "int")
    elif d = "unsigned char" then
        struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W8, Some "Uint8", "int")
    elif d = "short" || d = "short int" then
        struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W16, Some "Sint16", "int")
    elif d = "unsigned short" || d = "unsigned short int" then
        struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W16, Some "Uint16", "int")
    elif d = "int" || d = "signed int" || d = "int32_t" || d = "__int32_t" then
        struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W32, Some "Sint32", "int")
    elif d = "unsigned int" || d = "uint32_t" || d = "__uint32_t" then
        struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W32, Some "Uint32", "int")
    elif d = "long" || d = "long int" || d = "long long" || d = "long long int" || d = "int64_t" || d = "__int64_t" || d = "ssize_t" || d = "ptrdiff_t" || d = "intptr_t" || d = "sqlite3_int64" then
        struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W64, Some "Sint64", "int")
    elif d = "unsigned long" || d = "unsigned long int" || d = "unsigned long long" || d = "unsigned long long int" || d = "size_t" || d = "uint64_t" || d = "__uint64_t" || d = "uintptr_t" || d = "sqlite3_uint64" then
        struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W64, Some "Uint64", "int")
    elif d = "float" then
        struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W32, Some "Float32", "float")
    elif d = "double" then
        struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W64, Some "Float64", "float")
    else
        struct (BoundaryCarrierTag.OpaqueHandle, 0, None, "CHandle<unit>")

let private sanitizeClefIdent (raw: string) : string =
    match raw with
    | "type" | "val" | "in" | "end" | "base" | "open" | "match" | "with" | "fun" | "let" | "rec" | "do" | "done" | "to" | "for" | "if" | "then" | "else" ->
        raw + "_"
    | "" -> "arg"
    | _ -> raw

/// Parse callback spec `"OpaqueHandle, Sint32, ..., Ret = Sint32"` into a `PhgBoundaryCallbackSig`.
let private parseCallbackSpec (store: PhgBoundaryStore) (spec: string) : Result<int, string> =
    let parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun s -> s.Trim())
    let pC = ResizeArray<byte>()
    let pA = ResizeArray<int>()
    let mutable rC = BoundaryCarrierTag.Void
    let mutable rA = 0
    let mutable err : string option = None
    for p in parts do
        if err.IsNone then
            if p.StartsWith("Ret", StringComparison.Ordinal) && p.Contains("=") then
                let rhs = p.Substring(p.IndexOf('=') + 1).Trim()
                match parseAbiName rhs with
                | Ok (struct (c, a, _)) -> rC <- c; rA <- a
                | Error e -> err <- Some e
            else
                match parseAbiName p with
                | Ok (struct (c, a, _)) -> pC.Add(c); pA.Add(a)
                | Error e -> err <- Some e
    match err with
    | Some e -> Error e
    | None -> Ok (store.AddCallbackSig(pC.ToArray(), pA.ToArray(), rC, rA))

type GeneratedOutput = {
    ClefSource: string
    Store: PhgBoundaryStore
    BareInterchangeBytes: byte[]
    FunctionCount: int
    StructCount: int
}

/// Map a BAREWire hardware `Repr` into `(BoundaryCarrierTag, WidthOrAux, clefCarrierAttr, clefFieldType)` (pure NTU field types!).
let private boundaryCarrierOfRepr (repr: Repr) : struct (byte * int * string * string) =
    if repr = Repr.I8 then struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W8, "Sint8", "int")
    elif repr = Repr.I16 then struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W16, "Sint16", "int")
    elif repr = Repr.I32 then struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W32, "Sint32", "int")
    elif repr = Repr.I64 then struct (BoundaryCarrierTag.Sint, int BoundaryWidthTag.W64, "Sint64", "int")
    elif repr = Repr.U8 then struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W8, "Uint8", "int")
    elif repr = Repr.U16 then struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W16, "Uint16", "int")
    elif repr = Repr.U32 then struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W32, "Uint32", "int")
    elif repr = Repr.U64 then struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W64, "Uint64", "int")
    elif repr = Repr.F32 then struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W32, "Float32", "float")
    elif repr = Repr.F64 then struct (BoundaryCarrierTag.Float, int BoundaryWidthTag.W64, "Float64", "float")
    elif repr = Repr.Bool then struct (BoundaryCarrierTag.Bool, 0, "Bool", "bool")
    elif repr = Repr.Pointer then struct (BoundaryCarrierTag.OpaqueHandle, 0, "OpaqueHandle", "option<CHandle<unit>>")
    else struct (BoundaryCarrierTag.Uint, int BoundaryWidthTag.W64, "Uint64", "int")

/// Build and validate `PhgBoundaryStore` (Rocq `boundary_store_well_formed` + `struct_layout_wf` +
/// BAREWire wire interchange round-trip) and emit a single clean pure 5-primitive `.clef` file!
let buildAndEmit
    (overlay: FarscapeOverlay)
    (cDecls: Dictionary<string, CFunctionDecl>)
    (measuredStructs: MeasuredStruct[]) : Result<GeneratedOutput, string> =
    let store = PhgBoundaryStore(max 16 overlay.IncludeFunctions.Length)
    let handleMap = Dictionary<string, string>(StringComparer.Ordinal)
    for (cTy, clefH) in overlay.OpaqueHandles do
        handleMap.[cTy] <- clefH
    for (hid, ver, src) in overlay.Hypotheses do
        store.AddHypothesis(hid, ver, src) |> ignore

    let mutable buildErr : string option = None
    let abi = abiProfileOfTriple overlay.TargetTriple

    // 1. Validate & add measured structs/unions to `PhgBoundaryStore`
    for ms in measuredStructs do
        if buildErr.IsNone then
            match validateMeasuredStruct abi ms with
            | Error e -> buildErr <- Some e
            | Ok () ->
                let fArr =
                    ms.Fields
                    |> Array.map (fun mf ->
                        let struct (cTag, wAux, _, _) = boundaryCarrierOfRepr mf.Repr
                        PhgBoundaryField(mf.ClefName, mf.Offset, mf.Size, mf.Align, cTag, wAux, BoundaryAccessTag.ReadWrite))
                store.AddStruct(ms.ClefName, ms.Size, ms.Align, ms.IsUnion, false, fArr) |> ignore

    // 2. Emit pure 5-primitive `.clef` source while populating `PhgBoundaryStore`
    let sb = StringBuilder(4096)
    sb.Append("// Generated by Farscape (PHG-native, zero quotations, zero reflection, zero sidecar files).\n") |> ignore
    sb.Append($"// Library: {overlay.Library} | Target: {overlay.TargetTriple}\n") |> ignore
    sb.Append($"module {overlay.ModuleName}\n\n") |> ignore
    for om in overlay.OpenModules do
        sb.Append($"open {om}\n") |> ignore
    if overlay.OpenModules.Length > 0 then sb.Append('\n') |> ignore

    if overlay.EmitHandles then
        for (_, clefH) in overlay.OpaqueHandles do
            sb.Append($"type {clefH} = struct end\n") |> ignore
        if overlay.OpaqueHandles.Length > 0 then sb.Append('\n') |> ignore

    for ms in measuredStructs do
        let structAttr = if ms.IsUnion then "AbiUnion" else "AbiStruct"
        sb.Append($"[<{structAttr}(Size = {ms.Size}, Align = {ms.Align})>]\n") |> ignore
        sb.Append($"type {ms.ClefName} = {{\n") |> ignore
        for mf in ms.Fields do
            let struct (_, _, carrier, clefTy) = boundaryCarrierOfRepr mf.Repr
            sb.Append($"    [<AbiField(Offset = {mf.Offset}, Size = {mf.Size}, Align = {mf.Align}, Carrier = {carrier})>] {mf.ClefName}: {clefTy}\n") |> ignore
        sb.Append("}\n\n") |> ignore

    let fnOrder = ResizeArray<string>()
    let fnSeen = HashSet<string>(StringComparer.Ordinal)
    for fn in overlay.IncludeFunctions do
        if fnSeen.Add(fn) then fnOrder.Add(fn)
    for kv in overlay.Functions do
        if fnSeen.Add(kv.Key) then fnOrder.Add(kv.Key)

    let extIdByName = Dictionary<string, int>(StringComparer.Ordinal)
    let paramNameToSlotByExt = Dictionary<int, Dictionary<string, int>>()
    let deferredFns = ResizeArray<int * FunctionOverlay>()

    for cName in fnOrder do
        if buildErr.IsNone then
            match cDecls.TryGetValue(cName) with
            | false, _ ->
                let hdrList = String.Join(", ", overlay.Headers)
                buildErr <- Some $"Function '{cName}' declared in overlay was not found in Clang AST of headers [{hdrList}]"
            | true, decl ->
                let ovOpt =
                    match overlay.Functions.TryGetValue(cName) with
                    | true, ov -> Some ov
                    | false, _ -> None
                let clefName =
                    match ovOpt with
                    | Some { ClefName = Some n } -> n
                    | _ -> cName

                let struct (infRetC, infRetW, infRetAbiName, infRetClefTy) =
                    classifyCType decl.ReturnDesugaredType decl.ReturnQualType handleMap
                let retC, retW, retAbiAttr =
                    match ovOpt with
                    | Some { RetAbiOverride = Some ovAbi } ->
                        match parseAbiName ovAbi with
                        | Ok (struct (c, w, nm)) -> c, w, Some nm
                        | Error e -> buildErr <- Some e; infRetC, infRetW, infRetAbiName
                    | _ -> infRetC, infRetW, infRetAbiName

                let retClefTy =
                    match ovOpt with
                    | Some { RetClefTypeOverride = Some t } -> t
                    | Some { RetNullable = true } when not (infRetClefTy.StartsWith("option<")) -> $"option<{infRetClefTy}>"
                    | _ -> infRetClefTy

                let fixedSlotMap = Dictionary<int, FixedSlotOverlay>()
                match ovOpt with
                | Some ov ->
                    for fs in ov.FixedSlots do fixedSlotMap.[fs.CSlot] <- fs
                | None -> ()

                // Build C ABI parameter array + Clef parameter text
                let pRows = Array.zeroCreate<PhgBoundaryParam> decl.Params.Length
                let nameToSlot = Dictionary<string, int>(StringComparer.Ordinal)
                let clefParamTexts = ResizeArray<string>(decl.Params.Length)
                let mutable clefOrd = 0

                for pi = 0 to decl.Params.Length - 1 do
                    let cp = decl.Params.[pi]
                    let pName = sanitizeClefIdent cp.Name
                    nameToSlot.[pName] <- pi
                    nameToSlot.[cp.Name] <- pi

                    match fixedSlotMap.TryGetValue(pi) with
                    | true, fs ->
                        match parseAbiName fs.Carrier with
                        | Ok (struct (fc, fw, _)) ->
                            pRows.[pi] <- PhgBoundaryParam(fc, fw, BoundaryRoleTag.FixedConst, BoundaryAccessTag.ReadOnly, BoundaryExtentTag.Scalar, -1, BoundaryNullabilityTag.NonNull, -1, fs.Value, -1)
                        | Error e -> buildErr <- Some e
                    | false, _ ->
                        let pOvOpt =
                            match ovOpt with
                            | Some ov ->
                                match ov.Params.TryGetValue(cp.Name) with
                                | true, po -> Some po
                                | false, _ ->
                                    match ov.Params.TryGetValue(pName) with
                                    | true, po -> Some po
                                    | false, _ -> None
                            | None -> None
                        let struct (infPC, infPW, infPAbiName, infPClefTy) = classifyCType cp.DesugaredType cp.QualType handleMap
                        let mutable pC = infPC
                        let mutable pW = infPW
                        let mutable pAbiAttr = infPAbiName
                        let mutable pRole = BoundaryRoleTag.ByValue
                        let mutable pAcc = BoundaryAccessTag.ReadWrite
                        let mutable pExt = if infPClefTy = "string" then BoundaryExtentTag.NulTerminated else BoundaryExtentTag.Scalar
                        let mutable pNull = BoundaryNullabilityTag.NonNull
                        let mutable pClefTy = infPClefTy
                        let pAttrs = ResizeArray<string>()

                        match pOvOpt with
                        | Some po ->
                            match po.AbiOverride with
                            | Some ab ->
                                match parseAbiName ab with
                                | Ok (struct (c, w, nm)) -> pC <- c; pW <- w; pAbiAttr <- Some nm
                                | Error e -> buildErr <- Some e
                            | None -> ()
                            match po.ByRefAccess with
                            | Some acc ->
                                pRole <- BoundaryRoleTag.ByRef
                                pAcc <-
                                    match acc with
                                    | "ReadOnly" -> BoundaryAccessTag.ReadOnly
                                    | "WriteOnly" -> BoundaryAccessTag.WriteOnly
                                    | _ -> BoundaryAccessTag.ReadWrite
                                pAttrs.Add($"ByRef({acc})")
                            | None -> ()
                            if po.NullTerminated then
                                pExt <- BoundaryExtentTag.NulTerminated
                                pAttrs.Add("NullTerminated")
                            match po.CountedBy with
                            | Some cntName ->
                                pAttrs.Add($"CountedBy(\"{cntName}\")")
                            | None -> ()
                            match po.CallbackSpec with
                            | Some cbSpec ->
                                match parseCallbackSpec store cbSpec with
                                | Ok sigId ->
                                    pC <- BoundaryCarrierTag.FnEntry
                                    pW <- sigId
                                    pAbiAttr <- None
                                    pAttrs.Add($"Callback({cbSpec})")
                                | Error e -> buildErr <- Some e
                            | None -> ()
                            if po.Nullable then pNull <- BoundaryNullabilityTag.Nullable
                            match po.ClefTypeOverride with
                            | Some ct ->
                                pClefTy <- ct
                                if ct.StartsWith("option<") then pNull <- BoundaryNullabilityTag.Nullable
                            | None ->
                                if po.Nullable && not (pClefTy.StartsWith("option<")) then
                                    pClefTy <- $"option<{pClefTy}>"
                        | None ->
                            if infPClefTy = "string" then pAttrs.Add("NullTerminated")

                        match pAbiAttr with
                        | Some nm when pC = BoundaryCarrierTag.Sint || pC = BoundaryCarrierTag.Uint || pC = BoundaryCarrierTag.Float ->
                            pAttrs.Add($"Abi({nm})")
                        | _ -> ()

                        pRows.[pi] <- PhgBoundaryParam(pC, pW, pRole, pAcc, pExt, -1, pNull, -1, 0L, clefOrd)
                        clefOrd <- clefOrd + 1
                        let attrPrefix =
                            if pAttrs.Count = 0 then ""
                            else "[<" + String.Join("; ", pAttrs) + ">] "
                        clefParamTexts.Add($"({attrPrefix}{pName}: {pClefTy})")

                // Resolve CountedByParam links in `pRows`
                match ovOpt with
                | Some ov ->
                    for pi = 0 to decl.Params.Length - 1 do
                        let cp = decl.Params.[pi]
                        match ov.Params.TryGetValue(cp.Name) with
                        | true, { CountedBy = Some targetNm } ->
                            match nameToSlot.TryGetValue(targetNm) with
                            | true, tgtSlot ->
                                let p = pRows.[pi]
                                pRows.[pi] <- PhgBoundaryParam(p.CarrierTag, p.WidthOrAux, p.RoleTag, p.AccessTag, BoundaryExtentTag.CountedByParam, tgtSlot, p.NullabilityTag, p.HypothesisId, p.FixedValue, p.ClefParamOrd)
                            | false, _ -> buildErr <- Some $"Function '{cName}' param '{cp.Name}' CountedBy target '{targetNm}' not found"
                        | _ -> ()
                | None -> ()

                let clefParamCount = if clefOrd = 0 then 1 else clefOrd
                let retNullTag = if retClefTy.StartsWith("option<") then BoundaryNullabilityTag.Nullable else BoundaryNullabilityTag.NonNull
                let retExt0 =
                    match ovOpt with
                    | Some { RetNullTerminated = true } -> BoundaryExtentTag.NulTerminated
                    | _ -> BoundaryExtentTag.Scalar
                let extId =
                    store.AddExtern(-1, overlay.Library, cName, pRows, clefParamCount, retC, retW, retExt0, -1, Array.empty, BoundaryLifetimeTag.Undeclared, -1, -1, retNullTag, -1, Array.empty)
                extIdByName.[cName] <- extId
                extIdByName.[clefName] <- extId
                paramNameToSlotByExt.[extId] <- nameToSlot
                match ovOpt with
                | Some ov -> deferredFns.Add(extId, ov)
                | None -> ()

                // Emit clean 3–5 line pure `.clef` declaration!
                match retAbiAttr with
                | Some ra -> sb.Append($"[<FidelityExtern(\"{overlay.Library}\", \"{cName}\", Ret = {ra})>]\n") |> ignore
                | None -> sb.Append($"[<FidelityExtern(\"{overlay.Library}\", \"{cName}\")>]\n") |> ignore

                match ovOpt with
                | Some ov ->
                    for fs in ov.FixedSlots do
                        sb.Append($"[<Fixed({fs.CSlot}, {fs.Carrier}, {fs.Value})>]\n") |> ignore
                    if ov.RetNullTerminated && ov.BorrowedFromOwner.IsNone then
                        sb.Append("[<NullTerminated>]\n") |> ignore
                    match ov.OwnedReturnRelease with
                    | Some relFn -> sb.Append($"[<OwnedReturn(\"{relFn}\")>]\n") |> ignore
                    | None -> ()
                    match ov.BorrowedFromOwner with
                    | Some owner ->
                        let bParts = ResizeArray<string>()
                        bParts.Add($"\"{owner}\"")
                        match ov.CompanionFn with
                        | Some cf ->
                            bParts.Add($"Companion = \"{cf}\"")
                            if ov.CompanionArgs.Length > 0 then
                                let caJoin = String.Join(",", ov.CompanionArgs)
                                bParts.Add($"CompanionArgs = \"{caJoin}\"")
                        | None ->
                            if ov.RetNullTerminated then bParts.Add("Extent = NullTerminated")
                        if ov.InvalidatedBy.Length > 0 then
                            let invJoin = String.Join(";", ov.InvalidatedBy)
                            bParts.Add($"InvalidatedBy = \"{invJoin}\"")
                        let bJoin = String.Join(", ", bParts)
                        sb.Append($"[<BorrowedFrom({bJoin})>]\n") |> ignore
                    | None -> ()
                    if ov.DuringCall then sb.Append("[<DuringCall>]\n") |> ignore
                | None -> ()

                let paramStr = if clefParamTexts.Count = 0 then "()" else String.Join(" ", clefParamTexts)
                sb.Append($"let {clefName} {paramStr} : {retClefTy} = NativeDefault.zeroed ()\n\n") |> ignore

    // 3. Pass 2 cross-extern resolution on `PhgBoundaryStore`
    for (extId, ov) in deferredFns do
        if buildErr.IsNone then
            let nameToSlot = paramNameToSlotByExt.[extId]
            let mutable retExtTag = if ov.RetNullTerminated then BoundaryExtentTag.NulTerminated else BoundaryExtentTag.Scalar
            let mutable retExtAux = -1
            let compOrds = ResizeArray<int>()
            match ov.CompanionFn with
            | Some cf ->
                match extIdByName.TryGetValue(cf) with
                | true, cid ->
                    retExtTag <- BoundaryExtentTag.CompanionFn
                    retExtAux <- cid
                    for aNm in ov.CompanionArgs do
                        match nameToSlot.TryGetValue(aNm) with
                        | true, ord -> compOrds.Add(ord)
                        | false, _ -> buildErr <- Some $"Companion arg '{aNm}' not found in '{ov.CName}'"
                | false, _ -> buildErr <- Some $"Companion extern '{cf}' not found"
            | None -> ()

            let mutable retLifeTag = if ov.DuringCall then BoundaryLifetimeTag.DuringCall else BoundaryLifetimeTag.Undeclared
            let mutable retOwnerOrRel = -1
            let mutable retRelOrd = -1
            let invArr = ResizeArray<PhgBoundaryEdgeTarget>()
            match ov.OwnedReturnRelease with
            | Some rf ->
                match extIdByName.TryGetValue(rf) with
                | true, rid ->
                    retLifeTag <- BoundaryLifetimeTag.OwnedReturn
                    retOwnerOrRel <- rid
                    retRelOrd <- 0
                | false, _ -> buildErr <- Some $"OwnedReturn release extern '{rf}' not found"
            | None -> ()
            match ov.BorrowedFromOwner with
            | Some ownerNm ->
                match nameToSlot.TryGetValue(ownerNm) with
                | true, ord ->
                    retLifeTag <- BoundaryLifetimeTag.BorrowedFrom
                    retOwnerOrRel <- ord
                    for invFn in ov.InvalidatedBy do
                        match extIdByName.TryGetValue(invFn) with
                        | true, iid -> invArr.Add(PhgBoundaryEdgeTarget(iid, 0))
                        | false, _ -> buildErr <- Some $"Invalidator extern '{invFn}' not found"
                | false, _ -> buildErr <- Some $"BorrowedFrom owner '{ownerNm}' not found in '{ov.CName}'"
            | None -> ()
            store.SetExternLifetimeAndCompanion(extId, retExtTag, retExtAux, compOrds.ToArray(), retLifeTag, retOwnerOrRel, retRelOrd, invArr.ToArray())

    match buildErr with
    | Some e -> Error e
    | None ->
        // 4. Rocq-proved `Validate()` + canonical BAREWire wire interchange round-trip + fail-closed surface lint!
        match store.Validate() with
        | Error e -> Error $"PhgBoundaryStore.Validate() failed: {e}"
        | Ok () ->
            let bareBytes = PhgBoundaryBareCodec.encode store
            let rtStore = PhgBoundaryStore()
            match PhgBoundaryBareCodec.decodeInto (ReadOnlySpan<byte>(bareBytes)) rtStore with
            | Error e -> Error $"BAREWire wire interchange verification failed: {e}"
            | Ok () ->
                let clefSource = sb.ToString()
                match lintClefSurface clefSource with
                | Error e -> Error e
                | Ok () ->
                    Ok {
                        ClefSource = clefSource
                        Store = store
                        BareInterchangeBytes = bareBytes
                        FunctionCount = store.ExternCount
                        StructCount = store.StructCount
                    }
