module Farscape.Program

open System
open System.IO
open Farscape.Overlay
open Farscape.HeaderIngest
open Farscape.ContractBuilder

[<EntryPoint>]
let main (argv: string[]) =
    if argv.Length < 3 || argv.[0] <> "generate" then
        eprintfn "Usage: Farscape generate <overlay.farscape.toml> --out <Output.clef>"
        1
    else
        let overlayPath = argv.[1]
        let mutable outPath = ""
        let mutable i = 2
        while i < argv.Length do
            if argv.[i] = "--out" && i + 1 < argv.Length then
                outPath <- argv.[i + 1]
                i <- i + 2
            else i <- i + 1
        if String.IsNullOrWhiteSpace outPath then
            eprintfn "Missing --out <Output.clef>"
            1
        else
            match parseFile overlayPath with
            | Error e -> eprintfn "Overlay error: %s" e; 1
            | Ok ov ->
                match ingestFunctions ov, probeAndValidateStructs ov with
                | Error e, _ | _, Error e -> eprintfn "Header/ABI ingest error: %s" e; 1
                | Ok cDecls, Ok measuredStructs ->
                    match buildAndEmit ov cDecls measuredStructs with
                    | Error e -> eprintfn "Contract build/lint error: %s" e; 1
                    | Ok gen ->
                        let dir = Path.GetDirectoryName(Path.GetFullPath(outPath))
                        if not (String.IsNullOrEmpty dir) then Directory.CreateDirectory(dir) |> ignore
                        File.WriteAllText(outPath, gen.ClefSource)
                        printfn "Farscape OK: %s -> %s (%d externs, %d structs, %d BARE interchange bytes, lint=PASS)"
                            overlayPath outPath gen.FunctionCount gen.StructCount gen.BareInterchangeBytes.Length
                        0
