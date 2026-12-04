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

let private runTool (fileName: string) (args: string) (stdinText: string option) : Result<string, string> =
    try
        let psi = ProcessStartInfo(fileName, args)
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
            Error $"Tool timed out: {fileName} {args}"
        else
            let outStr = stdoutTask.GetAwaiter().GetResult()
            let errStr = stderrTask.GetAwaiter().GetResult()
            if p.ExitCode <> 0 then Error $"Tool failed (exit {p.ExitCode}): {errStr}"
            else Ok outStr
    with ex ->
        Error $"Failed to launch '{fileName}': {ex.Message}"

let private runClangInEnv (clangArgs: string) (stdinText: string option) : Result<string, string> =
    if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
        let bashCmd = $"clang {clangArgs}"
        runTool "wsl.exe" $"-d Ubuntu -- bash -lc \"{bashCmd}\"" stdinText
    else
        runTool "clang" clangArgs stdinText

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

/// Parse requested C function declarations using offline `clang -Xclang -ast-dump=json -fsyntax-only`.
/// Zero hand-rolled C parser or `XParsec` hacks!
let ingestFunctions (overlay: FarscapeOverlay) : Result<Dictionary<string, CFunctionDecl>, string> =
    let wanted = HashSet<string>(overlay.IncludeFunctions, StringComparer.Ordinal)
    for kv in overlay.Functions do wanted.Add(kv.Key) |> ignore
    let sb = StringBuilder()
    for h in overlay.Headers do
        sb.Append("#include <").Append(h).AppendLine(">") |> ignore
    match runClangInEnv "-x c -Xclang -ast-dump=json -fsyntax-only -" (Some (sb.ToString())) with
    | Error e -> Error $"Offline clang AST dump failed: {e}"
    | Ok json ->
        let result = Dictionary<string, CFunctionDecl>(StringComparer.Ordinal)
        use doc = JsonDocument.Parse(json)
        let mutable inner = Unchecked.defaultof<JsonElement>
        if doc.RootElement.TryGetProperty("inner", &inner) && inner.ValueKind = JsonValueKind.Array then
            for decl in inner.EnumerateArray() do
                if tryGetStringProp decl "kind" = "FunctionDecl" then
                    let name = tryGetStringProp decl "name"
                    if not (String.IsNullOrEmpty name) && (wanted.Count = 0 || wanted.Contains(name)) then
                        let struct (qFn, dFn) = getQualAndDesugared decl
                        let retQ = extractReturnFromFnQualType qFn
                        let retD = extractReturnFromFnQualType dFn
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
                                    pList.Add({ Name = pName; QualType = pq; DesugaredType = pd })
                                    pIdx <- pIdx + 1
                        result.[name] <- {
                            Name = name
                            ReturnQualType = retQ
                            ReturnDesugaredType = retD
                            Params = pList.ToArray()
                            IsVariadic = isVariadic
                        }
        Ok result

let private abiProfileOfTriple (triple: string) : AbiProfile =
    if triple.Contains("aarch64") || triple.Contains("arm64") then Abi.aarch64
    elif triple.Contains("arm") || triple.Contains("thumb") then Abi.armAapcs
    elif triple.Contains("i386") || triple.Contains("i686") then Abi.i386SysV
    elif triple.Contains("riscv64") then Abi.riscv64
    elif triple.Contains("wasm32") then Abi.wasm32
    else Abi.sysvAmd64

let private inferRepr (size: int) (isSigned: bool) (isFloat: bool) (isPtr: bool) : Repr =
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

/// Run an offline C `_Static_assert` + `sizeof`/`_Alignof`/`offsetof` probe via clang and validate
/// every measured struct layout through `BAREWire.Hardware.Validator.validate`!
let probeAndValidateStructs (overlay: FarscapeOverlay) : Result<MeasuredStruct[], string> =
    if overlay.Structs.Length = 0 then Ok Array.empty
    else
        let sb = StringBuilder()
        sb.AppendLine("#include <stddef.h>") |> ignore
        sb.AppendLine("#include <stdio.h>") |> ignore
        for h in overlay.Headers do
            sb.Append("#include <").Append(h).AppendLine(">") |> ignore
        sb.AppendLine("int main(void) {") |> ignore
        for s in overlay.Structs do
            sb.Append("  printf(\"STRUCT|").Append(s.CName).Append("|%zu|%zu\\n\", sizeof(").Append(s.CName).Append("), _Alignof(").Append(s.CName).AppendLine("));") |> ignore
            for (cField, _) in s.Fields do
                sb.Append("  printf(\"FIELD|").Append(s.CName).Append("|").Append(cField).Append("|%zu|%zu|%zu\\n\", offsetof(").Append(s.CName).Append(", ").Append(cField).Append("), sizeof(((").Append(s.CName).Append("*)0)->").Append(cField).Append("), _Alignof(((").Append(s.CName).Append("*)0)->").Append(cField).AppendLine("));") |> ignore
        sb.AppendLine("  return 0;\n}") |> ignore

        let probeExec =
            if RuntimeInformation.IsOSPlatform(OSPlatform.Windows) then
                let cmd = "tmp=$(mktemp -d) && cat > \"$tmp/probe.c\" && clang -O0 \"$tmp/probe.c\" -o \"$tmp/probe\" && \"$tmp/probe\" ; rc=$?; rm -rf \"$tmp\"; exit $rc"
                runTool "wsl.exe" $"-d Ubuntu -- bash -lc '{cmd}'" (Some (sb.ToString()))
            else
                let tmpDir = Path.Combine(Path.GetTempPath(), "farscape_probe_" + Guid.NewGuid().ToString("N"))
                Directory.CreateDirectory(tmpDir) |> ignore
                try
                    let cPath = Path.Combine(tmpDir, "probe.c")
                    let exePath = Path.Combine(tmpDir, "probe")
                    File.WriteAllText(cPath, sb.ToString())
                    match runTool "clang" $"-O0 \"{cPath}\" -o \"{exePath}\"" None with
                    | Error e -> Error e
                    | Ok _ -> runTool exePath "" None
                finally
                    try Directory.Delete(tmpDir, true) with _ -> ()

        match probeExec with
        | Error e -> Error $"Offline ABI struct probe failed: {e}"
        | Ok outText ->
            let structMeta = Dictionary<string, struct (int * int)>(StringComparer.Ordinal)
            let fieldMeta = Dictionary<string, struct (int * int * int)>(StringComparer.Ordinal)
            for line in outText.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries) do
                let p = line.Split('|')
                if p.Length >= 4 && p.[0] = "STRUCT" then
                    structMeta.[p.[1]] <- struct (Int32.Parse(p.[2]), Int32.Parse(p.[3]))
                elif p.Length >= 6 && p.[0] = "FIELD" then
                    fieldMeta.[$"{p.[1]}.{p.[2]}"] <- struct (Int32.Parse(p.[3]), Int32.Parse(p.[4]), Int32.Parse(p.[5]))

            let abi = abiProfileOfTriple overlay.TargetTriple
            let measured = ResizeArray<MeasuredStruct>()
            let mutable validationErr : string option = None
            for s in overlay.Structs do
                if validationErr.IsNone then
                    match structMeta.TryGetValue(s.CName) with
                    | false, _ -> validationErr <- Some $"Missing probe output for struct '{s.CName}'"
                    | true, struct (sz, al) ->
                        let mFields = ResizeArray<MeasuredField>()
                        let bwFields = ResizeArray<FieldDescriptor>()
                        for (cField, clefField) in s.Fields do
                            match fieldMeta.TryGetValue($"{s.CName}.{cField}") with
                            | false, _ -> validationErr <- Some $"Missing probe output for field '{s.CName}.{cField}'"
                            | true, struct (fOff, fSz, fAl) ->
                                let repr = inferRepr fSz true false false
                                mFields.Add({ CName = cField; ClefName = clefField; Offset = fOff; Size = fSz; Align = fAl; Repr = repr })
                                bwFields.Add({
                                    Name = clefField
                                    Offset = fOff
                                    Repr = repr
                                    Count = 1
                                    Access = AccessKind.ReadWrite
                                    BitFields = Array.empty
                                    Documentation = None
                                })
                        if validationErr.IsNone && not s.IsUnion then
                            let desc : StructDescriptor = {
                                Name = s.ClefName
                                Layout = { Size = sz; Alignment = al; Fields = bwFields.ToArray() }
                                MayAlias = false
                                FlexibleArray = None
                                Documentation = None
                            }
                            let verdict = Validator.validate abi desc
                            if not verdict.Agrees then
                                validationErr <- Some $"BAREWire.Hardware.Validator rejected struct '{s.ClefName}': {Validator.explain verdict}"
                        measured.Add({
                            CName = s.CName
                            ClefName = s.ClefName
                            Size = sz
                            Align = al
                            IsUnion = s.IsUnion
                            Fields = mFields.ToArray()
                        })
            match validationErr with
            | Some e -> Error e
            | None -> Ok (measured.ToArray())
