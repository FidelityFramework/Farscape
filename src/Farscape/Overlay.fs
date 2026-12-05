module Farscape.Overlay

open System
open System.Collections.Generic
open System.IO

/// Declarative per-parameter override from `.farscape.toml`.
type ParamOverlay = {
    ParamName: string
    AbiOverride: string option
    ByRefAccess: string option         // "ReadOnly" | "WriteOnly" | "ReadWrite"
    CountedBy: string option           // partner count parameter name
    NullTerminated: bool
    Nullable: bool
    CallbackSpec: string option        // e.g. "OpaqueHandle, Sint32, OpaqueHandle, OpaqueHandle, Ret = Sint32"
    ClefTypeOverride: string option    // e.g. "ReadOnlyView<byte>" or "option<CHandle<SqliteDb>> array"
}

/// Declarative fixed C sentinel slot (`[<Fixed(slot, Carrier, value)>]`).
type FixedSlotOverlay = {
    CSlot: int
    Carrier: string
    Value: int64
}

/// Declarative per-function semantic overlay (ownership, borrowing, invalidators, companion extent, fixed sentinels).
type FunctionOverlay = {
    CName: string
    ClefName: string option
    RetAbiOverride: string option
    RetClefTypeOverride: string option
    RetNullTerminated: bool
    RetNullable: bool
    OwnedReturnRelease: string option
    BorrowedFromOwner: string option
    CompanionFn: string option
    CompanionArgs: string[]
    InvalidatedBy: string[]
    DuringCall: bool
    FixedSlots: ResizeArray<FixedSlotOverlay>
    Params: Dictionary<string, ParamOverlay>
}

/// Declarative struct ABI measurement request (verified via live clang probe + BAREWire.Hardware.Validator).
type StructProbeSpec = {
    CName: string
    ClefName: string
    IsUnion: bool
    Fields: ResizeArray<string * string> // (cFieldName, clefFieldName)
}

/// Complete declarative `.farscape.toml` overlay driving Farscape.
type FarscapeOverlay = {
    ModuleName: string
    Library: string
    TargetTriple: string
    Headers: string[]
    Defines: string[]
    IncludeDirs: string[]
    OpenModules: string[]
    EmitHandles: bool
    IncludeFunctions: string[]
    OpaqueHandles: (string * string)[]     // (cTypeName, clefHandleName)
    Structs: StructProbeSpec[]
    Functions: Dictionary<string, FunctionOverlay>
    Hypotheses: (string * string * string)[] // (id, version, source)
}

let private emptyFnOverlay (cName: string) : FunctionOverlay = {
    CName = cName
    ClefName = None
    RetAbiOverride = None
    RetClefTypeOverride = None
    RetNullTerminated = false
    RetNullable = false
    OwnedReturnRelease = None
    BorrowedFromOwner = None
    CompanionFn = None
    CompanionArgs = Array.empty
    InvalidatedBy = Array.empty
    DuringCall = false
    FixedSlots = ResizeArray()
    Params = Dictionary(StringComparer.Ordinal)
}

let private emptyParamOverlay (pName: string) : ParamOverlay = {
    ParamName = pName
    AbiOverride = None
    ByRefAccess = None
    CountedBy = None
    NullTerminated = false
    Nullable = false
    CallbackSpec = None
    ClefTypeOverride = None
}

let private unquote (s: string) : string =
    let t = s.Trim()
    if t.Length >= 2 && ((t.[0] = '"' && t.[t.Length - 1] = '"') || (t.[0] = '\'' && t.[t.Length - 1] = '\'')) then
        t.Substring(1, t.Length - 2)
    else t

let private parseStringArray (raw: string) : string[] =
    let t = raw.Trim()
    if t.StartsWith("[") && t.EndsWith("]") then
        let inner = t.Substring(1, t.Length - 2)
        inner.Split(',', StringSplitOptions.RemoveEmptyEntries)
        |> Array.map unquote
        |> Array.filter (fun x -> x.Length > 0)
    else
        let u = unquote t
        if String.IsNullOrEmpty u then Array.empty else [| u |]

let private stripComment (line: string) : string =
    let mutable inQuote = false
    let mutable endIdx = line.Length
    let mutable i = 0
    while i < line.Length do
        let c = line.[i]
        if c = '"' then inQuote <- not inQuote
        elif c = '#' && not inQuote then
            endIdx <- i
            i <- line.Length
        i <- i + 1
    line.Substring(0, endIdx).Trim()

/// Parse a clean, declarative `.farscape.toml` overlay file (zero external TOML library dependencies).
let parseFile (path: string) : Result<FarscapeOverlay, string> =
    if not (File.Exists path) then Error $"Overlay file not found: '{path}'"
    else
        let rawLines = File.ReadAllLines(path)
        let lines = ResizeArray<string>(rawLines.Length)
        let mutable accum = ""
        let mutable inArray = false
        let mutable syntaxErr : string option = None
        for lineIdx = 0 to rawLines.Length - 1 do
            if syntaxErr.IsNone then
                let rl = rawLines.[lineIdx]
                // Detect unterminated double quotes before comment stripping
                let mutable inQ = false
                let mutable i = 0
                let mutable stop = false
                while i < rl.Length && not stop do
                    let c = rl.[i]
                    if c = '"' then inQ <- not inQ
                    elif c = '#' && not inQ then stop <- true
                    i <- i + 1
                if inQ then
                    syntaxErr <- Some $"Malformed TOML in '{path}' at line {lineIdx + 1}: unterminated string literal"
                else
                    let s = stripComment rl
                    if s.Length > 0 then
                        if inArray then
                            accum <- accum + " " + s
                            if s.Contains("]") then
                                lines.Add(accum)
                                accum <- ""
                                inArray <- false
                        elif s.Contains("=") && s.Contains("[") && not (s.Contains("]")) then
                            accum <- s
                            inArray <- true
                        else
                            lines.Add(s)
        if syntaxErr.IsNone && inArray then
            syntaxErr <- Some $"Malformed TOML in '{path}': unclosed array literal"
        let mutable moduleName = ""
        let mutable library = ""
        let mutable targetTriple = "x86_64-unknown-linux-gnu"
        let headers = ResizeArray<string>()
        let defines = ResizeArray<string>()
        let includeDirs = ResizeArray<string>()
        let openModules = ResizeArray<string>()
        let mutable emitHandles = true
        let includeFns = ResizeArray<string>()
        let handles = ResizeArray<string * string>()
        let structs = ResizeArray<StructProbeSpec>()
        let functions = Dictionary<string, FunctionOverlay>(StringComparer.Ordinal)
        let hypotheses = ResizeArray<string * string * string>()

        let getOrAddFn (cName: string) =
            match functions.TryGetValue(cName) with
            | true, f -> f
            | false, _ ->
                let f = emptyFnOverlay cName
                functions.[cName] <- f
                f

        let mutable curSection = ""
        let mutable curStruct : StructProbeSpec option = None

        for rawLine in lines do
            if syntaxErr.IsNone then
                let line = stripComment rawLine
                if line.Length > 0 then
                    if line.StartsWith("[[") then
                        if not (line.EndsWith("]]")) || line.Length <= 4 then
                            syntaxErr <- Some $"Malformed TOML in '{path}': invalid array table header '{line}'"
                        else
                            curSection <- line.Substring(2, line.Length - 4).Trim()
                            if String.IsNullOrWhiteSpace curSection then
                                syntaxErr <- Some $"Malformed TOML in '{path}': empty array table header"
                            elif curSection = "structs" then
                                let sp = { CName = ""; ClefName = ""; IsUnion = false; Fields = ResizeArray() }
                                structs.Add(sp)
                                curStruct <- Some sp
                    elif line.StartsWith("[") then
                        if not (line.EndsWith("]")) || line.Length <= 2 then
                            syntaxErr <- Some $"Malformed TOML in '{path}': invalid section header '{line}'"
                        else
                            curSection <- line.Substring(1, line.Length - 2).Trim()
                            if String.IsNullOrWhiteSpace curSection then
                                syntaxErr <- Some $"Malformed TOML in '{path}': empty section header"
                            curStruct <- None
                    else
                        let eq = line.IndexOf('=')
                        if eq <= 0 then
                            syntaxErr <- Some $"Malformed TOML in '{path}': expected 'key = value', got '{line}'"
                        else
                            let key = line.Substring(0, eq).Trim()
                            let value = line.Substring(eq + 1).Trim()
                            if String.IsNullOrWhiteSpace key || String.IsNullOrWhiteSpace value then
                                syntaxErr <- Some $"Malformed TOML in '{path}': empty key or value in '{line}'"
                            elif curSection = "library" then
                                match key with
                                | "module" -> moduleName <- unquote value
                                | "name" -> library <- unquote value
                                | "target" -> targetTriple <- unquote value
                                | "headers" -> for h in parseStringArray value do headers.Add(h)
                                | "defines" -> for d in parseStringArray value do defines.Add(d)
                                | "include_dirs" -> for inc in parseStringArray value do includeDirs.Add(inc)
                                | "open_modules" -> for m in parseStringArray value do openModules.Add(m)
                                | "emit_handles" -> emitHandles <- value.Equals("true", StringComparison.OrdinalIgnoreCase)
                                | "functions" -> for f in parseStringArray value do includeFns.Add(f)
                                | _ -> ()
                            elif curSection = "handles" then
                                handles.Add(key, unquote value)
                            elif curSection = "hypotheses" then
                                let parts = parseStringArray value
                                if parts.Length >= 2 then
                                    hypotheses.Add(key, parts.[0], parts.[1])
                            elif curSection = "structs" && structs.Count > 0 then
                                let idx = structs.Count - 1
                                let cur = structs.[idx]
                                match key with
                                | "c_name" -> structs.[idx] <- { cur with CName = unquote value }
                                | "clef_name" -> structs.[idx] <- { cur with ClefName = unquote value }
                                | "is_union" -> structs.[idx] <- { cur with IsUnion = (value.Equals("true", StringComparison.OrdinalIgnoreCase)) }
                                | "fields" ->
                                    for fSpec in parseStringArray value do
                                        let parts = fSpec.Split(':')
                                        if parts.Length = 2 then cur.Fields.Add(parts.[0].Trim(), parts.[1].Trim())
                                        else cur.Fields.Add(fSpec.Trim(), fSpec.Trim())
                                | _ -> ()
                            elif curSection.StartsWith("functions.", StringComparison.Ordinal) then
                                let rest = curSection.Substring("functions.".Length)
                                let pMarker = rest.IndexOf(".params.", StringComparison.Ordinal)
                                if pMarker > 0 then
                                    let fnName = rest.Substring(0, pMarker)
                                    let pName = rest.Substring(pMarker + ".params.".Length)
                                    let fn = getOrAddFn fnName
                                    let curP =
                                        match fn.Params.TryGetValue(pName) with
                                        | true, p -> p
                                        | false, _ -> emptyParamOverlay pName
                                    let updatedP =
                                        match key with
                                        | "abi" -> { curP with AbiOverride = Some (unquote value) }
                                        | "by_ref" -> { curP with ByRefAccess = Some (unquote value) }
                                        | "counted_by" -> { curP with CountedBy = Some (unquote value) }
                                        | "null_terminated" -> { curP with NullTerminated = value.Equals("true", StringComparison.OrdinalIgnoreCase) }
                                        | "nullable" -> { curP with Nullable = value.Equals("true", StringComparison.OrdinalIgnoreCase) }
                                        | "callback" -> { curP with CallbackSpec = Some (unquote value) }
                                        | "clef_type" -> { curP with ClefTypeOverride = Some (unquote value) }
                                        | _ -> curP
                                    fn.Params.[pName] <- updatedP
                                else
                                    let fnName = rest
                                    let fn = getOrAddFn fnName
                                    let updated =
                                        match key with
                                        | "clef_name" -> { fn with ClefName = Some (unquote value) }
                                        | "ret_abi" -> { fn with RetAbiOverride = Some (unquote value) }
                                        | "ret_clef_type" -> { fn with RetClefTypeOverride = Some (unquote value) }
                                        | "ret_null_terminated" -> { fn with RetNullTerminated = value.Equals("true", StringComparison.OrdinalIgnoreCase) }
                                        | "ret_nullable" -> { fn with RetNullable = value.Equals("true", StringComparison.OrdinalIgnoreCase) }
                                        | "owned_return" -> { fn with OwnedReturnRelease = Some (unquote value) }
                                        | "borrowed_from" -> { fn with BorrowedFromOwner = Some (unquote value) }
                                        | "companion" -> { fn with CompanionFn = Some (unquote value) }
                                        | "companion_args" -> { fn with CompanionArgs = parseStringArray value }
                                        | "invalidated_by" -> { fn with InvalidatedBy = parseStringArray value }
                                        | "during_call" -> { fn with DuringCall = value.Equals("true", StringComparison.OrdinalIgnoreCase) }
                                        | "fixed" ->
                                            // Format: `fixed = ["4:OpaqueHandle:0"]`
                                            for spec in parseStringArray value do
                                                let parts = spec.Split(':')
                                                if parts.Length = 3 then
                                                    match Int32.TryParse(parts.[0].Trim()), Int64.TryParse(parts.[2].Trim()) with
                                                    | (true, slot), (true, v) when not (String.IsNullOrWhiteSpace (parts.[1].Trim())) ->
                                                        fn.FixedSlots.Add({ CSlot = slot; Carrier = parts.[1].Trim(); Value = v })
                                                    | _ ->
                                                        if syntaxErr.IsNone then
                                                            syntaxErr <- Some $"Malformed TOML in '{path}': invalid fixed slot spec '{spec}' (expected 'slot:Carrier:value')"
                                                else
                                                    if syntaxErr.IsNone then
                                                        syntaxErr <- Some $"Malformed TOML in '{path}': invalid fixed slot spec '{spec}' (expected 'slot:Carrier:value')"
                                            fn
                                        | _ -> fn
                                    functions.[fnName] <- updated

        match syntaxErr with
        | Some e -> Error e
        | None when String.IsNullOrWhiteSpace moduleName || String.IsNullOrWhiteSpace library || headers.Count = 0 ->
            Error $"Overlay '{path}' must specify [library] module, name, and headers"
        | None ->
            Ok {
                ModuleName = moduleName
                Library = library
                TargetTriple = targetTriple
                Headers = headers.ToArray()
                Defines = defines.ToArray()
                IncludeDirs = includeDirs.ToArray()
                OpenModules = openModules.ToArray()
                EmitHandles = emitHandles
                IncludeFunctions = includeFns.ToArray()
                OpaqueHandles = handles.ToArray()
                Structs = structs.ToArray()
                Functions = functions
                Hypotheses = hypotheses.ToArray()
            }
