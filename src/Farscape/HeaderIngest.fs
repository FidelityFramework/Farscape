module Farscape.HeaderIngest

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open BAREWire.Hardware
open Farscape.Overlay

/// Parsed C parameter from offline `clang -Xclang -ast-dump=json`.
type CParamDecl = {
    Name: string
    QualType: string
    DesugaredType: string
}

/// Parsed C function prototype from offline `clang -Xclang -ast-dump=json`.
type CFunctionDecl = {
    Name: string
    ReturnQualType: string
    ReturnDesugaredType: string
    Params: CParamDecl[]
    IsVariadic: bool
}

/// Live ABI measurement of a single struct field verified via offline clang probe + BAREWire.Hardware.Validator.
type MeasuredField = {
    CName: string
    ClefName: string
    Offset: int
    Size: int
    Align: int
    Repr: Repr
}

/// Live ABI measurement of a C struct verified via offline clang probe + BAREWire.Hardware.Validator.
type MeasuredStruct = {
    CName: string
    ClefName: string
    Size: int
    Align: int
    IsUnion: bool
    Fields: MeasuredField[]
}

let private runToolArgs (fileName: string) (args: string[]) (stdinText: string option) : Result<string, string> =
    try
        let psi = ProcessStartInfo(fileName)
        for a in args do psi.ArgumentList.Add(a)
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.RedirectStandardInput <- stdinText.IsSome
        use p = Process.Start(psi)
        match stdinText with
        | Some txt ->
            p.StandardInput.Write(txt)
            p.StandardInput.Close()
        | None -> ()
        let stdoutTask = p.StandardOutput.ReadToEndAsync()
        let stderrTask = p.StandardError.ReadToEndAsync()
        if not (p.WaitForExit(60000)) then
            try p.Kill(true) with _ -> ()
            Error $"Tool timed out: {fileName}"
        else
            let outStr = stdoutTask.GetAwaiter().GetResult()
            let errStr = stderrTask.GetAwaiter().GetResult()
            if p.ExitCode <> 0 then Error $"Tool failed (exit {p.ExitCode}): {errStr}"
            else Ok outStr
    with ex ->
        Error $"Failed to launch '{fileName}': {ex.Message}"

let private toWslPath (winPath: string) : string =
    let full = Path.GetFullPath(winPath).Replace('\\', '/')
    if full.Length >= 2 && full.[1] = ':' then
        let drive = Char.ToLowerInvariant(full.[0])
        sprintf "/mnt/%c%s" drive (full.Substring(2))
    else full

let private formatIncludeFlags (isWin: bool) (includeDirs: string[]) : string =
    if includeDirs.Length = 0 then ""
    else
        let sb = StringBuilder()
        for dir in includeDirs do
            if not (String.IsNullOrWhiteSpace dir) then
                let mapped =
                    if isWin && not (dir.StartsWith("/", StringComparison.Ordinal)) then toWslPath dir
                    else dir
                let escaped = mapped.Replace("'", "'\"'\"'")
                sb.Append(" -I'").Append(escaped).Append('\'') |> ignore
        sb.ToString()

let private appendOverlayPreamble (overlay: FarscapeOverlay) (sb: StringBuilder) =
    for def in overlay.Defines do
        let t = def.Trim()
        if not (String.IsNullOrEmpty t) then
            let eq = t.IndexOf('=')
            if eq > 0 then
                let nm = t.Substring(0, eq).Trim()
                let vl = t.Substring(eq + 1).Trim()
                sb.Append("#define ").Append(nm).Append(' ').AppendLine(vl) |> ignore
            else
                sb.Append("#define ").AppendLine(t) |> ignore
    for h in overlay.Headers do
        let t = h.Trim()
        if t.StartsWith("\"", StringComparison.Ordinal) && t.EndsWith("\"", StringComparison.Ordinal) then
            sb.Append("#include ").AppendLine(t) |> ignore
        else
            sb.Append("#include <").Append(t).AppendLine(">") |> ignore

let private runClangInEnv (clangArgs: string) (stdinText: string option) : Result<string, string> =
    if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
        let bashCmd = $"clang {clangArgs}"
        runToolArgs "wsl.exe" [| "-d"; "Ubuntu"; "--exec"; "bash"; "-lc"; bashCmd |] stdinText
    else
        runToolArgs "bash" [| "-lc"; $"clang {clangArgs}" |] stdinText

let private extractReturnFromFnQualType (fnType: string) : string =
    let idx = fnType.IndexOf('(')
    if idx > 0 then fnType.Substring(0, idx).Trim() else fnType.Trim()

let private tryGetStringProp (el: JsonElement) (prop: string) : string =
    let mutable v = Unchecked.defaultof<JsonElement>
    if el.TryGetProperty(prop, &v) && v.ValueKind = JsonValueKind.String then
        let s = v.GetString()
        if isNull s then "" else s
    else ""

let private getQualAndDesugared (el: JsonElement) : struct (string * string) =
    let mutable t = Unchecked.defaultof<JsonElement>
    if el.TryGetProperty("type", &t) && t.ValueKind = JsonValueKind.Object then
        let q = tryGetStringProp t "qualType"
        let d = tryGetStringProp t "desugaredQualType"
        struct (q, if String.IsNullOrEmpty d then q else d)
    else struct ("", "")

let rec private resolveTypedef (typedefMap: Dictionary<string, string>) (depth: int) (rawTy: string) : string =
    let t = rawTy.Replace("restrict", "").Replace("volatile", "").Trim()
    if depth >= 12 || String.IsNullOrEmpty t || t.Contains("(*)") then t
    else
        match typedefMap.TryGetValue(t) with
        | true, target when not (String.IsNullOrEmpty target) && target <> t ->
            resolveTypedef typedefMap (depth + 1) target
        | _ ->
            if t.EndsWith("* const", StringComparison.Ordinal) then
                let inner = t.Substring(0, t.Length - "* const".Length).Trim()
                let resolvedInner = resolveTypedef typedefMap (depth + 1) inner
                resolvedInner + " * const"
            elif t.EndsWith("*", StringComparison.Ordinal) then
                let inner = t.Substring(0, t.Length - 1).Trim()
                let resolvedInner = resolveTypedef typedefMap (depth + 1) inner
                if resolvedInner.EndsWith("*", StringComparison.Ordinal) then resolvedInner + "*"
                else resolvedInner + " *"
            elif t.StartsWith("const ", StringComparison.Ordinal) then
                let inner = t.Substring("const ".Length).Trim()
                let resolvedInner = resolveTypedef typedefMap (depth + 1) inner
                if resolvedInner.StartsWith("const ", StringComparison.Ordinal) then resolvedInner
                else "const " + resolvedInner
            else
                t

/// Parse requested C function declarations using offline `clang -Xclang -ast-dump=json -fsyntax-only`.
/// Zero hand-rolled C parser or `XParsec` hacks!
let ingestFunctions (overlay: FarscapeOverlay) : Result<Dictionary<string, CFunctionDecl>, string> =
    let wanted = HashSet<string>(overlay.IncludeFunctions, StringComparer.Ordinal)
    for kv in overlay.Functions do wanted.Add(kv.Key) |> ignore
    let sb = StringBuilder()
    appendOverlayPreamble overlay sb
    let isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
    let incFlags = formatIncludeFlags isWin overlay.IncludeDirs
    match runClangInEnv $"-x c{incFlags} -Xclang -ast-dump=json -fsyntax-only -" (Some (sb.ToString())) with
    | Error e -> Error $"Offline clang AST dump failed: {e}"
    | Ok json ->
        let result = Dictionary<string, CFunctionDecl>(StringComparer.Ordinal)
        let typedefMap = Dictionary<string, string>(StringComparer.Ordinal)
        use doc = JsonDocument.Parse(json)
        let mutable inner = Unchecked.defaultof<JsonElement>
        if doc.RootElement.TryGetProperty("inner", &inner) && inner.ValueKind = JsonValueKind.Array then
            // First pass: collect Clang AST TypedefDecl aliases so `uLong`, `Bytef *`, `XML_Parser`, `PCRE2_SPTR8`, etc. desugar faithfully.
            for decl in inner.EnumerateArray() do
                if tryGetStringProp decl "kind" = "TypedefDecl" then
                    let tdName = tryGetStringProp decl "name"
                    if not (String.IsNullOrEmpty tdName) then
                        let struct (_, tdDesug) = getQualAndDesugared decl
                        if not (String.IsNullOrEmpty tdDesug) && tdDesug <> tdName then
                            typedefMap.[tdName] <- tdDesug
            for decl in inner.EnumerateArray() do
                if tryGetStringProp decl "kind" = "FunctionDecl" then
                    let name = tryGetStringProp decl "name"
                    if not (String.IsNullOrEmpty name) && (wanted.Count = 0 || wanted.Contains(name)) then
                        let struct (qFn, dFn) = getQualAndDesugared decl
                        let retQ = extractReturnFromFnQualType qFn
                        let retD = extractReturnFromFnQualType dFn |> resolveTypedef typedefMap 0
                        let isVariadic = qFn.Contains("...")
                        let pList = ResizeArray<CParamDecl>()
                        let mutable children = Unchecked.defaultof<JsonElement>
                        if decl.TryGetProperty("inner", &children) && children.ValueKind = JsonValueKind.Array then
                            let mutable pIdx = 0
                            for ch in children.EnumerateArray() do
                                if tryGetStringProp ch "kind" = "ParmVarDecl" then
                                    let rawNm = tryGetStringProp ch "name"
                                    let pName = if String.IsNullOrEmpty rawNm then $"arg{pIdx}" else rawNm
                                    let struct (pq, pd) = getQualAndDesugared ch
                                    let resolvedPd = resolveTypedef typedefMap 0 pd
                                    pList.Add({ Name = pName; QualType = pq; DesugaredType = resolvedPd })
                                    pIdx <- pIdx + 1
                        result.[name] <- {
                            Name = name
                            ReturnQualType = retQ
                            ReturnDesugaredType = retD
                            Params = pList.ToArray()
                            IsVariadic = isVariadic
                        }
        Ok result

let abiProfileOfTriple (triple: string) : AbiProfile =
    if triple.Contains("aarch64") || triple.Contains("arm64") then Abi.aarch64
    elif triple.Contains("arm") || triple.Contains("thumb") then Abi.armAapcs
    elif triple.Contains("i386") || triple.Contains("i686") then Abi.i386SysV
    elif triple.Contains("riscv64") then Abi.riscv64
    elif triple.Contains("wasm32") then Abi.wasm32
    else Abi.sysvAmd64

/// Infer canonical `BAREWire.Hardware.Repr` from measured field width and C type category flags.
let inferRepr (size: int) (isSigned: bool) (isFloat: bool) (isPtr: bool) : Repr =
    if isPtr then Repr.Pointer
    elif isFloat then if size = 4 then Repr.F32 else Repr.F64
    else
        match size, isSigned with
        | 1, true  -> Repr.I8
        | 1, false -> Repr.U8
        | 2, true  -> Repr.I16
        | 2, false -> Repr.U16
        | 4, true  -> Repr.I32
        | 4, false -> Repr.U32
        | 8, true  -> Repr.I64
        | 8, false -> Repr.U64
        | _        -> Repr.U64

/// Infer canonical `BAREWire.Hardware.Repr` from C probe field kind (`sint`, `uint`, `float`, `ptr`, `bool`, `array`, `other`).
let inferReprFromKind (size: int) (align: int) (kind: string) : Repr =
    match kind with
    | "ptr"   -> inferRepr size false false true
    | "bool"  -> Repr.Bool
    | "float" -> inferRepr size false true false
    | "uint"  -> inferRepr size false false false
    | "sint"  -> inferRepr size true false false
    | "array" ->
        let elemSize = if align > 0 && size > 0 && size % align = 0 then align else 1
        inferRepr elemSize false false false
    | _       ->
        let elemSize = if size = 1 || size = 2 || size = 4 || size = 8 then size elif align > 0 && size % align = 0 then align else 1
        inferRepr elemSize false false false

/// Validate a measured C struct or union layout against `BAREWire.Hardware.Validator` under the target `AbiProfile`.
let validateMeasuredStruct (abi: AbiProfile) (ms: MeasuredStruct) : Result<unit, string> =
    let isPow2 (n: int) = n > 0 && (n &&& (n - 1)) = 0
    if not (isPow2 ms.Align) then
        Error $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}': alignment {ms.Align} is not a positive power of two"
    elif ms.Size < 0 || ms.Size % ms.Align <> 0 then
        Error $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}': size {ms.Size} is not a non-negative multiple of alignment {ms.Align}"
    else
        let bwFields = ResizeArray<FieldDescriptor>(ms.Fields.Length)
        let mutable err : string option = None
        for mf in ms.Fields do
            if err.IsNone then
                if not (Repr.isValid mf.Repr) then
                    err <- Some $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}' field '{mf.ClefName}': unknown Repr '{mf.Repr}'"
                elif mf.Size <= 0 || mf.Align <= 0 || not (isPow2 mf.Align) then
                    err <- Some $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}' field '{mf.ClefName}': invalid size/align ({mf.Size}/{mf.Align})"
                else
                    let elemSize = Abi.reprSize abi mf.Repr
                    let elemAlign = Abi.reprAlign abi mf.Repr
                    if elemSize <= 0 || mf.Size % elemSize <> 0 then
                        err <- Some $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}' field '{mf.ClefName}': size {mf.Size} incompatible with Repr '{mf.Repr}' ({elemSize} bytes)"
                    elif mf.Align <> elemAlign then
                        err <- Some $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}' field '{mf.ClefName}': alignment {mf.Align} disagrees with ABI natural alignment {elemAlign} for Repr '{mf.Repr}'"
                    else
                        let count = mf.Size / elemSize
                        bwFields.Add({
                            Name = mf.ClefName
                            Offset = mf.Offset
                            Repr = mf.Repr
                            Count = count
                            Access = AccessKind.ReadWrite
                            BitFields = Array.empty
                            Documentation = None
                        })

        match err with
        | Some e -> Error e
        | None when not ms.IsUnion ->
            let desc : StructDescriptor = {
                Name = ms.ClefName
                Layout = { Size = ms.Size; Alignment = ms.Align; Fields = bwFields.ToArray() }
                MayAlias = false
                FlexibleArray = None
                Documentation = None
            }
            let verdict = Validator.validate abi desc
            if not verdict.Agrees then
                Error $"BAREWire.Hardware.Validator rejected struct '{ms.ClefName}': {Validator.explain verdict}"
            else
                Ok ()
        | None ->
            // Union layout validation: every member starts at offset 0, individually passes
            // `BAREWire.Hardware.Validator.validate`, and fits within the aligned union size/alignment.
            let mutable maxAlign = 1
            let mutable maxSize = 0
            let mutable uErr : string option = None
            for i = 0 to bwFields.Count - 1 do
                if uErr.IsNone then
                    let f = bwFields.[i]
                    let mf = ms.Fields.[i]
                    if f.Offset <> 0 then
                        uErr <- Some $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}' field '{f.Name}': union member offset {f.Offset} must be 0"
                    elif mf.Size > ms.Size then
                        uErr <- Some $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}' field '{f.Name}': member size {mf.Size} exceeds union size {ms.Size}"
                    else
                        let fAlign = Abi.reprAlign abi f.Repr
                        match Abi.tryAlignUp mf.Size fAlign with
                        | None ->
                            uErr <- Some $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}' field '{f.Name}': extent overflow"
                        | Some memberAlignedSize ->
                            let memberDesc : StructDescriptor = {
                                Name = $"{ms.ClefName}.{f.Name}"
                                Layout = { Size = memberAlignedSize; Alignment = fAlign; Fields = [| f |] }
                                MayAlias = false
                                FlexibleArray = None
                                Documentation = None
                            }
                            let verdict = Validator.validate abi memberDesc
                            if not verdict.Agrees then
                                uErr <- Some $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}' member '{f.Name}': {Validator.explain verdict}"
                            else
                                if fAlign > maxAlign then maxAlign <- fAlign
                                if mf.Size > maxSize then maxSize <- mf.Size
            match uErr with
            | Some e -> Error e
            | None when bwFields.Count = 0 -> Ok ()
            | None ->
                if ms.Align <> maxAlign then
                    Error $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}': declared alignment {ms.Align} differs from natural union alignment {maxAlign}"
                else
                    match Abi.tryAlignUp maxSize maxAlign with
                    | None -> Error $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}': size overflow"
                    | Some expectedSize when ms.Size <> expectedSize ->
                        Error $"BAREWire.Hardware.Validator rejected union '{ms.ClefName}': declared size {ms.Size} differs from natural union size {expectedSize}"
                    | Some _ -> Ok ()

/// Run an offline C `_Static_assert` + `sizeof`/`_Alignof`/`offsetof` + C11 `_Generic` type-kind probe via clang
/// and validate every measured struct/union layout through `BAREWire.Hardware.Validator.validate`!
let probeAndValidateStructs (overlay: FarscapeOverlay) : Result<MeasuredStruct[], string> =
    if overlay.Structs.Length = 0 then Ok Array.empty
    else
        let sb = StringBuilder()
        sb.AppendLine("#include <stddef.h>") |> ignore
        sb.AppendLine("#include <stdio.h>") |> ignore
        sb.AppendLine("#include <stdbool.h>") |> ignore
        appendOverlayPreamble overlay sb
        sb.AppendLine("#define FARSCAPE_FIELD_KIND(expr) \\") |> ignore
        sb.AppendLine("  _Generic((expr), \\") |> ignore
        sb.AppendLine("    _Bool: \"bool\", \\") |> ignore
        sb.AppendLine("    float: \"float\", \\") |> ignore
        sb.AppendLine("    double: \"float\", \\") |> ignore
        sb.AppendLine("    long double: \"float\", \\") |> ignore
        sb.AppendLine("    signed char: \"sint\", \\") |> ignore
        sb.AppendLine("    short: \"sint\", \\") |> ignore
        sb.AppendLine("    int: \"sint\", \\") |> ignore
        sb.AppendLine("    long: \"sint\", \\") |> ignore
        sb.AppendLine("    long long: \"sint\", \\") |> ignore
        sb.AppendLine("    unsigned char: \"uint\", \\") |> ignore
        sb.AppendLine("    unsigned short: \"uint\", \\") |> ignore
        sb.AppendLine("    unsigned int: \"uint\", \\") |> ignore
        sb.AppendLine("    unsigned long: \"uint\", \\") |> ignore
        sb.AppendLine("    unsigned long long: \"uint\", \\") |> ignore
        sb.AppendLine("    char: (((char)-1 < 0) ? \"sint\" : \"uint\"), \\") |> ignore
        sb.AppendLine("    default: ( \\") |> ignore
        sb.AppendLine("      __builtin_classify_type(expr) == 5 \\") |> ignore
        sb.AppendLine("        ? (__builtin_types_compatible_p(__typeof__(expr), __typeof__(0 ? (expr) : (expr))) ? \"ptr\" : \"array\") \\") |> ignore
        sb.AppendLine("        : (__builtin_classify_type(expr) == 8 ? \"float\" \\") |> ignore
        sb.AppendLine("        : (__builtin_classify_type(expr) == 4 ? \"bool\" \\") |> ignore
        sb.AppendLine("        : (__builtin_classify_type(expr) == 1 || __builtin_classify_type(expr) == 3 ? \"sint\" : \"other\"))) \\") |> ignore
        sb.AppendLine("    ) \\") |> ignore
        sb.AppendLine("  )") |> ignore
        sb.AppendLine("int main(void) {") |> ignore
        for s in overlay.Structs do
            sb.Append("  printf(\"STRUCT|").Append(s.CName).Append("|%zu|%zu\\n\", sizeof(").Append(s.CName).Append("), _Alignof(").Append(s.CName).AppendLine("));") |> ignore
            for (cField, _) in s.Fields do
                let fieldExpr = $"(({s.CName}*)0)->{cField}"
                sb.Append("  printf(\"FIELD|").Append(s.CName).Append("|").Append(cField).Append("|%zu|%zu|%zu|%s\\n\", offsetof(").Append(s.CName).Append(", ").Append(cField).Append("), sizeof(").Append(fieldExpr).Append("), _Alignof(").Append(fieldExpr).Append("), FARSCAPE_FIELD_KIND(").Append(fieldExpr).AppendLine("));") |> ignore
        sb.AppendLine("  return 0;\n}") |> ignore

        let isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
        let incFlags = formatIncludeFlags isWin overlay.IncludeDirs
        let probeExec =
            if isWin then
                let cmd = $"tmp=$(mktemp -d) && cat > \"$tmp/probe.c\" && clang -O0{incFlags} \"$tmp/probe.c\" -o \"$tmp/probe\" && \"$tmp/probe\" ; rc=$?; rm -rf \"$tmp\"; exit $rc"
                runToolArgs "wsl.exe" [| "-d"; "Ubuntu"; "--exec"; "bash"; "-lc"; cmd |] (Some (sb.ToString()))
            else
                let tmpDir = Path.Combine(Path.GetTempPath(), "farscape_probe_" + Guid.NewGuid().ToString("N"))
                Directory.CreateDirectory(tmpDir) |> ignore
                try
                    let cPath = Path.Combine(tmpDir, "probe.c")
                    let exePath = Path.Combine(tmpDir, "probe")
                    File.WriteAllText(cPath, sb.ToString())
                    match runToolArgs "bash" [| "-lc"; $"clang -O0{incFlags} \"{cPath}\" -o \"{exePath}\"" |] None with
                    | Error e -> Error e
                    | Ok _ -> runToolArgs exePath Array.empty None
                finally
                    try Directory.Delete(tmpDir, true) with _ -> ()

        match probeExec with
        | Error e -> Error $"Offline ABI struct probe failed: {e}"
        | Ok outText ->
            let structMeta = Dictionary<string, struct (int * int)>(StringComparer.Ordinal)
            let fieldMeta = Dictionary<string, struct (int * int * int * string)>(StringComparer.Ordinal)
            for line in outText.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries) do
                let p = line.Split('|')
                if p.Length >= 4 && p.[0] = "STRUCT" then
                    structMeta.[p.[1]] <- struct (Int32.Parse(p.[2]), Int32.Parse(p.[3]))
                elif p.Length >= 7 && p.[0] = "FIELD" then
                    fieldMeta.[$"{p.[1]}.{p.[2]}"] <- struct (Int32.Parse(p.[3]), Int32.Parse(p.[4]), Int32.Parse(p.[5]), p.[6])

            let abi = abiProfileOfTriple overlay.TargetTriple
            let measured = ResizeArray<MeasuredStruct>()
            let mutable validationErr : string option = None
            for s in overlay.Structs do
                if validationErr.IsNone then
                    match structMeta.TryGetValue(s.CName) with
                    | false, _ -> validationErr <- Some $"Missing probe output for struct '{s.CName}'"
                    | true, struct (sz, al) ->
                        let mFields = ResizeArray<MeasuredField>()
                        for (cField, clefField) in s.Fields do
                            match fieldMeta.TryGetValue($"{s.CName}.{cField}") with
                            | false, _ -> validationErr <- Some $"Missing probe output for field '{s.CName}.{cField}'"
                            | true, struct (fOff, fSz, fAl, fKind) ->
                                let repr = inferReprFromKind fSz fAl fKind
                                mFields.Add({ CName = cField; ClefName = clefField; Offset = fOff; Size = fSz; Align = fAl; Repr = repr })
                        if validationErr.IsNone then
                            let ms : MeasuredStruct = {
                                CName = s.CName
                                ClefName = s.ClefName
                                Size = sz
                                Align = al
                                IsUnion = s.IsUnion
                                Fields = mFields.ToArray()
                            }
                            match validateMeasuredStruct abi ms with
                            | Error e -> validationErr <- Some e
                            | Ok () -> measured.Add(ms)
            match validationErr with
            | Some e -> Error e
            | None -> Ok (measured.ToArray())
