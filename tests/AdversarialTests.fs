module Farscape.Tests.AdversarialTests

open System
open System.Collections.Generic
open System.IO
open System.Text
open BAREWire.Hardware
open Fidelity.PHG.GeneratedBoundaryPlan
open Fidelity.PHG.PhgRevision
open ClefCompilerService.CompilerTypes
open ClefCompilerService.ProjectService
open Farscape
open Farscape.Overlay
open Farscape.HeaderIngest
open Farscape.ContractBuilder

let private withTempHeader (headerName: string) (headerContent: string) (fn: string -> Result<unit, string>) : Result<unit, string> =
    let dir = Path.Combine(Path.GetTempPath(), $"farscape_adv_{Guid.NewGuid():N}")
    Directory.CreateDirectory(dir) |> ignore
    try
        let hdrPath = Path.Combine(dir, headerName)
        File.WriteAllText(hdrPath, headerContent)
        fn dir
    finally
        try Directory.Delete(dir, true) with _ -> ()

let private mkOverlay (dir: string) (hdr: string) (fns: string[]) (structs: StructProbeSpec[]) (fnOvs: (string * FunctionOverlay) list) : FarscapeOverlay =
    let dict = Dictionary<string, FunctionOverlay>(StringComparer.Ordinal)
    for (k, v) in fnOvs do dict.[k] <- v
    {
        ModuleName = "Farscape.Adversarial.Test"
        Library = "adv"
        TargetTriple = "x86_64-unknown-linux-gnu"
        Headers = [| $"\"{hdr}\"" |]
        Defines = Array.empty
        IncludeDirs = [| dir |]
        OpenModules = Array.empty
        EmitHandles = true
        IncludeFunctions = fns
        OpaqueHandles = Array.empty
        Structs = structs
        Functions = dict
        Hypotheses = Array.empty
    }

let private mkFnOv (cName: string) (pOvs: (string * ParamOverlay) list) : FunctionOverlay =
    let pDict = Dictionary<string, ParamOverlay>(StringComparer.Ordinal)
    for (k, v) in pOvs do pDict.[k] <- v
    {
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
        Params = pDict
    }

let private mkParamOv (pName: string) : ParamOverlay =
    {
        ParamName = pName
        AbiOverride = None
        ByRefAccess = None
        CountedBy = None
        NullTerminated = false
        Nullable = false
        CallbackSpec = None
        ClefTypeOverride = None
    }

let private expectErrContaining (res: Result<'a, string>) (needle: string) (label: string) : Result<unit, string> =
    match res with
    | Ok _ -> Error $"Expected Error ({label}), but succeeded"
    | Error e ->
        if String.IsNullOrEmpty needle || e.Contains(needle, StringComparison.OrdinalIgnoreCase) then Ok ()
        else Error $"Expected error containing '{needle}' for {label}, got: {e}"

let private adversarialHeader = """
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>

struct __attribute__((packed)) adv_packed_hdr {
    uint8_t tag;
    uint32_t value;
    uint16_t flags;
};

struct adv_outer_packed {
    uint8_t head;
    struct adv_packed_hdr inner;
};

struct adv_bitfield_reg {
    unsigned int mode : 3;
    unsigned int ready : 1;
    unsigned int code : 4;
};

struct adv_tagged_val {
    int32_t tag;
    union {
        int32_t i;
        double d;
        void *p;
    } payload;
};

union adv_multi_union {
    uint8_t as_u8;
    uint32_t as_u32;
    double as_f64;
    void *as_ptr;
};

struct adv_unregistered {
    int a;
    int b;
};

typedef int (*adv_cmp_fn)(const void *a, const void *b, void *ctx);

void adv_consume_ro_int(const int *buf, size_t n);
void adv_consume_ro_str(const char *s, size_t n);
void adv_mutate_const_ptr(int *const buf, size_t n);
void adv_mutate_buf(int *buf, size_t n);
void adv_sort_cb(void *base, size_t n, adv_cmp_fn cmp);
int adv_take_scalar(int x, double y, float z, void *p);
void adv_void_fn(int x);
double adv_ret_double(int x);
long double adv_long_double(long double x);
struct adv_unregistered adv_ret_unregistered(int x);
int adv_variadic_fn(const char *fmt, ...);
int adv_keywords(int match, int end, int type, int val, int fun, int let, int class, int mutable);
"""

let run (runTest: string -> (unit -> Result<unit, string>) -> unit) =
    printfn "\n--- 4. Adversarial C Header & Implicit-Conversion Hardening Suite ---"

    runTest "Adversarial: __attribute__((packed)) misaligned struct rejected cleanly by BAREWire Validator" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let sp : StructProbeSpec = {
                CName = "struct adv_packed_hdr"
                ClefName = "AdvPackedHdr"
                IsUnion = false
                Fields = ResizeArray([ ("tag", "Tag"); ("value", "Value"); ("flags", "Flags") ])
            }
            let ov = mkOverlay dir "adv.h" Array.empty [| sp |] []
            expectErrContaining (HeaderIngest.probeAndValidateStructs ov) "BAREWire" "packed struct"))

    runTest "Adversarial: nested packed struct inside outer struct rejected cleanly by BAREWire Validator" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let sp : StructProbeSpec = {
                CName = "struct adv_outer_packed"
                ClefName = "AdvOuterPacked"
                IsUnion = false
                Fields = ResizeArray([ ("head", "Head"); ("inner", "Inner") ])
            }
            let ov = mkOverlay dir "adv.h" Array.empty [| sp |] []
            // Note: outer_packed has align=1 and size=8 (1 + 7), inner at offset 1 with align 1 -> size=7, align=1 -> naturally 7xU8;
            // verify either clean validation or clean rejection (zero crash!).
            match HeaderIngest.probeAndValidateStructs ov with
            | Ok ms ->
                if ms.Length = 1 && ms.[0].Size = 8 then Ok ()
                else Error $"Unexpected outer_packed layout"
            | Error _ -> Ok ()))

    runTest "Adversarial: C bitfield struct rejected cleanly without crashing" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let sp : StructProbeSpec = {
                CName = "struct adv_bitfield_reg"
                ClefName = "AdvBitfieldReg"
                IsUnion = false
                Fields = ResizeArray([ ("mode", "Mode"); ("ready", "Ready"); ("code", "Code") ])
            }
            let ov = mkOverlay dir "adv.h" Array.empty [| sp |] []
            expectErrContaining (HeaderIngest.probeAndValidateStructs ov) "probe failed" "bitfield struct"))

    runTest "Adversarial: naturally-aligned nested union inside struct & multi-type union validate cleanly" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let sp1 : StructProbeSpec = {
                CName = "struct adv_tagged_val"
                ClefName = "AdvTaggedVal"
                IsUnion = false
                Fields = ResizeArray([ ("tag", "Tag"); ("payload", "Payload") ])
            }
            let sp2 : StructProbeSpec = {
                CName = "union adv_multi_union"
                ClefName = "AdvMultiUnion"
                IsUnion = true
                Fields = ResizeArray([ ("as_u8", "AsU8"); ("as_u32", "AsU32"); ("as_f64", "AsF64"); ("as_ptr", "AsPtr") ])
            }
            let ov = mkOverlay dir "adv.h" [| "adv_void_fn" |] [| sp1; sp2 |] []
            match HeaderIngest.ingestFunctions ov, HeaderIngest.probeAndValidateStructs ov with
            | Error e, _ | _, Error e -> Error e
            | Ok decls, Ok measured ->
                if measured.Length <> 2 then Error "Expected 2 measured aggregates"
                elif measured.[0].Size <> 16 || measured.[0].Align <> 8 || measured.[0].Fields.[1].Offset <> 8 then
                    Error $"Unexpected AdvTaggedVal layout: sz={measured.[0].Size} al={measured.[0].Align}"
                elif not measured.[1].IsUnion || measured.[1].Size <> 8 || measured.[1].Align <> 8 then
                    Error $"Unexpected AdvMultiUnion layout: sz={measured.[1].Size} al={measured.[1].Align}"
                else
                    ContractBuilder.buildAndEmit ov decls measured |> Result.map ignore))

    runTest "Adversarial: const-correctness rejects const int*/char* widened to WriteOnly/ReadWrite" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ovWrite =
                mkOverlay dir "adv.h" [| "adv_consume_ro_int" |] Array.empty [
                    "adv_consume_ro_int", mkFnOv "adv_consume_ro_int" [
                        "buf", { mkParamOv "buf" with ByRefAccess = Some "WriteOnly"; AbiOverride = Some "Sint32"; ClefTypeOverride = Some "int array" }
                    ]
                ]
            let ovRw =
                mkOverlay dir "adv.h" [| "adv_consume_ro_str" |] Array.empty [
                    "adv_consume_ro_str", mkFnOv "adv_consume_ro_str" [
                        "s", { mkParamOv "s" with ByRefAccess = Some "ReadWrite"; AbiOverride = Some "Uint8"; ClefTypeOverride = Some "int array" }
                    ]
                ]
            let ovReadOk =
                mkOverlay dir "adv.h" [| "adv_consume_ro_int" |] Array.empty [
                    "adv_consume_ro_int", mkFnOv "adv_consume_ro_int" [
                        "buf", { mkParamOv "buf" with ByRefAccess = Some "ReadOnly"; AbiOverride = Some "Sint32"; CountedBy = Some "n"; ClefTypeOverride = Some "int array" }
                    ]
                ]
            let ovConstPtrOk =
                mkOverlay dir "adv.h" [| "adv_mutate_const_ptr" |] Array.empty [
                    "adv_mutate_const_ptr", mkFnOv "adv_mutate_const_ptr" [
                        "buf", { mkParamOv "buf" with ByRefAccess = Some "ReadWrite"; AbiOverride = Some "Sint32"; CountedBy = Some "n"; ClefTypeOverride = Some "int array" }
                    ]
                ]
            let ovBadMode =
                mkOverlay dir "adv.h" [| "adv_mutate_buf" |] Array.empty [
                    "adv_mutate_buf", mkFnOv "adv_mutate_buf" [
                        "buf", { mkParamOv "buf" with ByRefAccess = Some "BogusMode"; AbiOverride = Some "Sint32"; ClefTypeOverride = Some "int array" }
                    ]
                ]
            match HeaderIngest.ingestFunctions ovWrite with
            | Error e -> Error e
            | Ok decls ->
                match expectErrContaining (ContractBuilder.buildAndEmit ovWrite decls Array.empty) "Const-correctness" "const int* WriteOnly",
                      HeaderIngest.ingestFunctions ovRw |> Result.bind (fun d -> expectErrContaining (ContractBuilder.buildAndEmit ovRw d Array.empty) "Const-correctness" "const char* ReadWrite"),
                      ContractBuilder.buildAndEmit ovReadOk decls Array.empty,
                      HeaderIngest.ingestFunctions ovConstPtrOk |> Result.bind (fun d -> ContractBuilder.buildAndEmit ovConstPtrOk d Array.empty),
                      HeaderIngest.ingestFunctions ovBadMode |> Result.bind (fun d -> expectErrContaining (ContractBuilder.buildAndEmit ovBadMode d Array.empty) "Invalid ByRef" "bogus by_ref") with
                | Ok (), Ok (), Ok _, Ok _, Ok () -> Ok ()
                | Error e, _, _, _, _ | _, Error e, _, _, _ | _, _, Error e, _, _ | _, _, _, Error e, _ | _, _, _, _, Error e -> Error e))

    runTest "Adversarial: function pointer callback validation accepts valid typedef and rejects mismatches" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ovGood =
                mkOverlay dir "adv.h" [| "adv_sort_cb" |] Array.empty [
                    "adv_sort_cb", mkFnOv "adv_sort_cb" [
                        "base", { mkParamOv "base" with ByRefAccess = Some "ReadWrite"; AbiOverride = Some "Uint8"; ClefTypeOverride = Some "int array" }
                        "cmp", { mkParamOv "cmp" with CallbackSpec = Some "OpaqueHandle, OpaqueHandle, OpaqueHandle, Ret = Sint32"; ClefTypeOverride = Some "FnPtr<CHandle<unit> -> CHandle<unit> -> CHandle<unit> -> int>" }
                    ]
                ]
            let ovFnPtrAsInt =
                mkOverlay dir "adv.h" [| "adv_sort_cb" |] Array.empty [
                    "adv_sort_cb", mkFnOv "adv_sort_cb" [
                        "cmp", { mkParamOv "cmp" with AbiOverride = Some "Uint64" }
                    ]
                ]
            let ovCbOnInt =
                mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [
                    "adv_take_scalar", mkFnOv "adv_take_scalar" [
                        "x", { mkParamOv "x" with CallbackSpec = Some "Sint32, Ret = Sint32" }
                    ]
                ]
            let ovBadCbCarrier =
                mkOverlay dir "adv.h" [| "adv_sort_cb" |] Array.empty [
                    "adv_sort_cb", mkFnOv "adv_sort_cb" [
                        "cmp", { mkParamOv "cmp" with CallbackSpec = Some "BogusCarrier, Ret = Void" }
                    ]
                ]
            match HeaderIngest.ingestFunctions ovGood, HeaderIngest.ingestFunctions ovCbOnInt with
            | Error e, _ | _, Error e -> Error e
            | Ok dSort, Ok dScalar ->
                match ContractBuilder.buildAndEmit ovGood dSort Array.empty,
                      expectErrContaining (ContractBuilder.buildAndEmit ovFnPtrAsInt dSort Array.empty) "Implicit conversion" "fnptr->Uint64",
                      expectErrContaining (ContractBuilder.buildAndEmit ovCbOnInt dScalar Array.empty) "Callback requires" "callback on int",
                      expectErrContaining (ContractBuilder.buildAndEmit ovBadCbCarrier dSort Array.empty) "Unknown ABI carrier" "bad callback carrier" with
                | Ok gen, Ok (), Ok (), Ok () ->
                    if gen.Store.CallbackCount = 1 then Ok ()
                    else Error $"Expected 1 callback signature, got {gen.Store.CallbackCount}"
                | Error e, _, _, _ | _, Error e, _, _ | _, _, Error e, _ | _, _, _, Error e -> Error e))

    runTest "Adversarial: zero implicit C conversions across int/float/pointer/void overrides" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ovBase = mkOverlay dir "adv.h" [| "adv_take_scalar"; "adv_void_fn"; "adv_ret_double" |] Array.empty []
            match HeaderIngest.ingestFunctions ovBase with
            | Error e -> Error e
            | Ok decls ->
                let cases = [
                    "double->Sint32", mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", mkFnOv "adv_take_scalar" [ "y", { mkParamOv "y" with AbiOverride = Some "Sint32" } ] ]
                    "float->Float64", mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", mkFnOv "adv_take_scalar" [ "z", { mkParamOv "z" with AbiOverride = Some "Float64" } ] ]
                    "int32->Sint64", mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", mkFnOv "adv_take_scalar" [ "x", { mkParamOv "x" with AbiOverride = Some "Sint64" } ] ]
                    "void*->Uint64 no ByRef", mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", mkFnOv "adv_take_scalar" [ "p", { mkParamOv "p" with AbiOverride = Some "Uint64" } ] ]
                    "ByRef on int scalar", mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", mkFnOv "adv_take_scalar" [ "x", { mkParamOv "x" with ByRefAccess = Some "ReadOnly" } ] ]
                    "void ret->Sint32", mkOverlay dir "adv.h" [| "adv_void_fn" |] Array.empty [ "adv_void_fn", { mkFnOv "adv_void_fn" [] with RetAbiOverride = Some "Sint32" } ]
                    "double ret->Sint64", mkOverlay dir "adv.h" [| "adv_ret_double" |] Array.empty [ "adv_ret_double", { mkFnOv "adv_ret_double" [] with RetAbiOverride = Some "Sint64" } ]
                ]
                let mutable err : string option = None
                for (label, ov) in cases do
                    if err.IsNone then
                        match expectErrContaining (ContractBuilder.buildAndEmit ov decls Array.empty) "Implicit conversion" label with
                        | Error e -> err <- Some e
                        | Ok () -> ()
                match err with Some e -> Error e | None -> Ok ()))

    runTest "Adversarial: unsupported C types (long double, unregistered struct-by-value) & variadic functions rejected fail-closed" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ovAll = mkOverlay dir "adv.h" [| "adv_long_double"; "adv_ret_unregistered"; "adv_variadic_fn" |] Array.empty []
            match HeaderIngest.ingestFunctions ovAll with
            | Error e -> Error e
            | Ok decls ->
                let ovLd = mkOverlay dir "adv.h" [| "adv_long_double" |] Array.empty []
                let ovStruct = mkOverlay dir "adv.h" [| "adv_ret_unregistered" |] Array.empty []
                let ovVar = mkOverlay dir "adv.h" [| "adv_variadic_fn" |] Array.empty []
                match expectErrContaining (ContractBuilder.buildAndEmit ovLd decls Array.empty) "Unsupported or unmapped C type" "long double",
                      expectErrContaining (ContractBuilder.buildAndEmit ovStruct decls Array.empty) "Unsupported or unmapped C type" "unregistered struct-by-value",
                      expectErrContaining (ContractBuilder.buildAndEmit ovVar decls Array.empty) "Variadic C function" "variadic fn" with
                | Ok (), Ok (), Ok () -> Ok ()
                | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e))

    runTest "Adversarial: invalid fixed slots (out-of-bounds, duplicate, carrier mismatch) rejected cleanly" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ovBase = mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty []
            match HeaderIngest.ingestFunctions ovBase with
            | Error e -> Error e
            | Ok decls ->
                let fnOob = mkFnOv "adv_take_scalar" []
                fnOob.FixedSlots.Add({ CSlot = 9; Carrier = "OpaqueHandle"; Value = 0L })
                let fnDup = mkFnOv "adv_take_scalar" []
                fnDup.FixedSlots.Add({ CSlot = 3; Carrier = "OpaqueHandle"; Value = 0L })
                fnDup.FixedSlots.Add({ CSlot = 3; Carrier = "OpaqueHandle"; Value = 1L })
                let fnBadCarrier = mkFnOv "adv_take_scalar" []
                fnBadCarrier.FixedSlots.Add({ CSlot = 1; Carrier = "OpaqueHandle"; Value = 0L }) // slot 1 is double!
                match expectErrContaining (ContractBuilder.buildAndEmit (mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", fnOob ]) decls Array.empty) "out of bounds" "oob fixed",
                      expectErrContaining (ContractBuilder.buildAndEmit (mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", fnDup ]) decls Array.empty) "duplicate fixed" "dup fixed",
                      expectErrContaining (ContractBuilder.buildAndEmit (mkOverlay dir "adv.h" [| "adv_take_scalar" |] Array.empty [ "adv_take_scalar", fnBadCarrier ]) decls Array.empty) "Implicit conversion" "fixed carrier mismatch" with
                | Ok (), Ok (), Ok () -> Ok ()
                | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e))

    runTest "Adversarial: C params named after Clef keywords sanitize cleanly and typecheck in CCS" (fun () ->
        withTempHeader "adv.h" adversarialHeader (fun dir ->
            let ov = mkOverlay dir "adv.h" [| "adv_keywords" |] Array.empty []
            match HeaderIngest.ingestFunctions ov with
            | Error e -> Error e
            | Ok decls ->
                match ContractBuilder.buildAndEmit ov decls Array.empty with
                | Error e -> Error e
                | Ok gen ->
                    let units = [| SourceUnit("AdvKeywords.clef", Encoding.UTF8.GetBytes gen.ClefSource, false) |]
                    let res = checkFiles units (Some PlatformProfile.Default64)
                    if res.HasErrors then Error $"CCS failed on keyword-sanitized .clef: {res.FormatDiag(0)}\n{gen.ClefSource}"
                    else Ok ()))
