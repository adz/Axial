namespace Axial.Guardrails.Tests

open System
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text
open Xunit

[<CollectionDefinition("ApiProof", DisableParallelization = true)>]
type ApiProofCollection() = class end

[<Collection("ApiProof")>]
module ApiProofTests =
    let private packageProjects () =
        let src = Path.Combine(PackageBuild.repoRoot (), "src")
        Directory.GetDirectories src
        |> Array.map Path.GetFileName
        |> Array.filter (fun name ->
            name.StartsWith("Axial", StringComparison.Ordinal)
            && name <> "Axial.Guardrails" && name <> "Axial.Guardrails.Build" && name <> "Axial.Tool")

    let private outputDir project =
        let config = PackageBuild.configuration ()
        let root = Path.Combine(PackageBuild.repoRoot (), "artifacts", "bin", project)
        let candidates = [ config + "_net8.0"; config; config + "_netstandard2.1"; "release_net8.0"; "debug_net8.0"; "release"; "debug" ]
        candidates
        |> List.map (fun name -> Path.Combine(root, name))
        |> List.tryFind (fun dir -> File.Exists(Path.Combine(dir, project + ".dll")) && File.Exists(Path.Combine(dir, project + ".xml")))

    let private makeCache () =
        let cache = Path.Combine(Path.GetTempPath(), "Axial.ApiProof", Guid.NewGuid().ToString("N"))
        let version = "0.19.0-proof"
        let mutable referenceDirs = []
        for project in packageProjects () do
            match outputDir project with
            | Some dir ->
                let folder = Path.Combine(cache, project.ToLowerInvariant(), version, "lib", "net8.0")
                Directory.CreateDirectory folder |> ignore
                File.Copy(Path.Combine(dir, project + ".dll"), Path.Combine(folder, project + ".dll"), true)
                File.Copy(Path.Combine(dir, project + ".xml"), Path.Combine(folder, project + ".xml"), true)
                referenceDirs <- dir :: referenceDirs
            | None -> ()
        cache, List.distinct referenceDirs

    /// The libraries of the packages a built project depends on, from its own dependency list. The output of another
    /// project must not be used: whether that was built depends on the machine and on the order of the build.
    let private packageLibraries (dir: string) =
        let packages =
            match Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
            | null | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".nuget", "packages")
            | path -> path
        [ for file in Directory.GetFiles(dir, "*.deps.json") do
            use list = JsonDocument.Parse(File.ReadAllText file)
            let libraries = list.RootElement.GetProperty "libraries"
            for target in list.RootElement.GetProperty("targets").EnumerateObject() do
                for package in target.Value.EnumerateObject() do
                    match package.Value.TryGetProperty "runtime", libraries.GetProperty(package.Name).TryGetProperty "path" with
                    | (true, runtime), (true, folder) ->
                        for library in runtime.EnumerateObject() do
                            yield Path.Combine(packages, folder.GetString(), library.Name)
                    | _ -> () ]

    let private references referenceDirs =
        let mutable refs = Map.empty<string, string>
        let add (path: string) =
            let name = Path.GetFileNameWithoutExtension path
            if not (refs.ContainsKey name) then refs <- refs.Add(name, path)
        add (typeof<Microsoft.FSharp.Core.Unit>.Assembly.Location)
        for dir in referenceDirs do
            for dll in Directory.GetFiles(dir, "*.dll") do add dll
        let shared = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof<obj>.Assembly.Location), "..", ".."))
        let asp = Path.Combine(shared, "Microsoft.AspNetCore.App")
        if Directory.Exists asp then
            Directory.GetDirectories asp
            |> Array.sortByDescending Path.GetFileName
            |> Array.tryFind (fun dir -> File.Exists(Path.Combine(dir, "Microsoft.AspNetCore.Http.Abstractions.dll")))
            |> Option.iter (fun dir -> for dll in Directory.GetFiles(dir, "*.dll") do add dll)
        let tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") :?> string
        for dll in tpa.Split(Path.PathSeparator) do
            if dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) then add dll
        referenceDirs
        |> List.collect packageLibraries
        |> List.sortByDescending (fun path -> AssemblyName.GetAssemblyName(path).Version)
        |> List.iter add
        refs |> Map.values |> Seq.map (fun path -> "-r:" + path) |> Seq.toArray

    let rec private formatFSharpType (t: FSharpType) =
        let t = if t.IsAbbreviation then t.AbbreviatedType else t
        let argText (a: FSharpType) =
            let a' = if a.IsAbbreviation then a.AbbreviatedType else a
            if a'.IsFunctionType || a'.IsTupleType then "(" + formatFSharpType a + ")" else formatFSharpType a
        if t.IsGenericParameter then
            let gp = t.GenericParameter
            (if gp.IsSolveAtCompileTime then "^" else "'") + gp.Name
        elif t.IsFunctionType then
            let args = t.GenericArguments
            argText args[0] + " -> " + formatFSharpType args[1]
        elif t.IsTupleType then
            t.GenericArguments |> Seq.map argText |> String.concat " * "
        elif t.HasTypeDefinition then
            let def = t.TypeDefinition
            let full = def.TryFullName |> Option.defaultValue ""
            let args = t.GenericArguments |> Seq.map formatFSharpType |> Seq.toList
            match full, args with
            | _, [] ->
                match full with
                | "System.Boolean" -> "bool" | "System.Char" -> "char" | "System.SByte" -> "sbyte"
                | "System.Byte" -> "byte" | "System.Int16" -> "int16" | "System.UInt16" -> "uint16"
                | "System.Int32" -> "int" | "System.UInt32" -> "uint32" | "System.Int64" -> "int64"
                | "System.UInt64" -> "uint64" | "System.Single" -> "single" | "System.Double" -> "float"
                | "System.String" -> "string" | "System.Object" -> "obj" | "System.IntPtr" -> "nativeint"
                | "System.UIntPtr" -> "unativeint" | "System.Exception" -> "exn"
                | "System.Decimal" -> "decimal" | "Microsoft.FSharp.Core.Unit" -> "unit"
                | _ -> def.DisplayName
            | "Microsoft.FSharp.Core.FSharpOption`1", [ _ ] -> argText t.GenericArguments[0] + " option"
            | "Microsoft.FSharp.Core.FSharpValueOption`1", [ _ ] -> argText t.GenericArguments[0] + " voption"
            | "Microsoft.FSharp.Collections.FSharpList`1", [ _ ] -> argText t.GenericArguments[0] + " list"
            | "Microsoft.FSharp.Core.FSharpResult`2", [ ok; error ] | "Microsoft.FSharp.Core.Result`2", [ ok; error ] -> $"Result<{ok}, {error}>"
            | "Microsoft.FSharp.Control.FSharpAsync`1", [ value ] -> $"Async<{value}>"
            | "System.Collections.Generic.IEnumerable`1", [ value ] -> $"seq<{value}>"
            | "System.Threading.Tasks.Task`1", [ value ] -> $"Task<{value}>"
            | "System.Threading.Tasks.ValueTask`1", [ value ] -> $"ValueTask<{value}>"
            | "Microsoft.FSharp.Collections.FSharpMap`2", [ key; value ] -> $"Map<{key}, {value}>"
            | "Microsoft.FSharp.Collections.FSharpSet`1", [ value ] -> $"Set<{value}>"
            | "", [ _ ] when def.DisplayName = "[]" -> argText t.GenericArguments[0] + " array"
            | "System.Tuple`2", [ a; b ] -> $"{a} * {b}"
            | _ -> def.DisplayName + "<" + String.concat ", " args + ">"
        else t.Format(FSharpDisplayContext.Empty)

    let private normalizeSignature (text: string) =
        let text = text.Replace("^", "'")
        let text = Regex.Replace(text, @"^(val|member)\s+[^:]+:\s*", "")
        let text = Regex.Replace(text, @"\b[A-Za-z_][A-Za-z0-9_']*:\s+", "")
        let text = Regex.Replace(text, @"(?:[A-Za-z_][A-Za-z0-9_]*\.)+([A-Za-z_][A-Za-z0-9_]*)", "$1")
        let text = Regex.Replace(text, @"\s*([,<>()])\s*", "$1")
        let text = Regex.Replace(text, @"\s+", " ").Trim()
        let text = Regex.Replace(text, @"\s*when\s*", " when ")
        let parts = text.Split([| " when " |], StringSplitOptions.RemoveEmptyEntries)
        let main = parts[0].Trim()
        let constraints =
            parts[1..]
            |> Array.collect (fun part -> part.Split([| " and " |], StringSplitOptions.RemoveEmptyEntries))
            |> Array.map (fun c -> Regex.Replace(c.Trim(), @"\s*:>\s*", ":>"))
            |> Array.filter (fun c -> not (c.Contains "static member"))
            |> Array.sort
            |> String.concat " and "
        let text = if constraints = "" then main else main + " when " + constraints
        let rec stripOuter (t: string) =
            if t.StartsWith("(", StringComparison.Ordinal) && t.EndsWith(")", StringComparison.Ordinal) && not (t.Contains " when ") then
                let mutable depth, closesEarly = 0, false
                for i in 0 .. t.Length - 1 do
                    if t[i] = '(' then depth <- depth + 1
                    elif t[i] = ')' then
                        depth <- depth - 1
                        if depth = 0 && i < t.Length - 1 then closesEarly <- true
                if not closesEarly then stripOuter (t.Substring(1, t.Length - 2)) else t
            else t
        let text = stripOuter text
        let names = Collections.Generic.Dictionary<string, string>()
        Regex.Replace(text, @"'([A-Za-z_][A-Za-z0-9_]*)", fun m ->
            let name = m.Groups[1].Value
            if not (names.ContainsKey name) then names[name] <- "T" + string names.Count
            "'" + names[name])

    let private typeProbeName (container: Axial.Tool.Api.ApiContainerInfo) =
        if container.Arity = 0 then container.FullName
        else container.FullName + "<" + String.concat ", " (List.replicate container.Arity "obj") + ">"

    let private expectedFromSymbol (symbol: FSharpSymbol) =
        match symbol with
        | :? FSharpMemberOrFunctionOrValue as m ->
            let full = formatFSharpType m.FullType
            let full = if m.IsPropertyGetterMethod && full.StartsWith("unit -> ", StringComparison.Ordinal) then full.Substring 8 else full
            let constraints =
                m.GenericParameters
                |> Seq.collect (fun g ->
                    g.Constraints |> Seq.choose (fun c ->
                        if c.IsCoercesToConstraint then Some($"'{g.Name} :> {formatFSharpType c.CoercesToTarget}")
                        elif c.IsReferenceTypeConstraint then Some($"'{g.Name} : not struct")
                        elif c.IsNonNullableValueTypeConstraint then Some($"'{g.Name} : struct")
                        elif c.IsRequiresDefaultConstructorConstraint then Some($"'{g.Name} : (new : unit -> '{g.Name})")
                        else None))
                |> Seq.distinct |> Seq.toList
            if constraints.IsEmpty then full else full + " when " + String.concat " and " constraints
        | _ -> ""

    let private writeProbe () =
        let cache, refDirs = makeCache ()
        let entries, containers = Axial.Tool.Api.inventory cache
        let source = StringBuilder()
        source.AppendLine("module Probe") |> ignore
        let namespaceOf (fullName: string) =
            match fullName.LastIndexOf '.' with -1 -> "" | index -> fullName.Substring(0, index)
        let moduleEntries = entries |> List.filter (fun e -> e.Kind = "ModuleFunction" || e.Kind = "ModuleValue")
        let lines = Collections.Generic.Dictionary<int, Choice<Axial.Tool.Api.ApiEntryInfo, Axial.Tool.Api.ApiContainerInfo>>()
        let mutable lineNumber = 2
        let addBlock (block: string list) (lineInBlock: int) value =
            for text in block do source.AppendLine text |> ignore
            lines[lineNumber + lineInBlock] <- value
            lineNumber <- lineNumber + block.Length
        for entry in moduleEntries do
            let container = containers |> List.find (fun c -> c.FullName = entry.ContainerFullName)
            let shortModule = container.FullName.Split('.') |> Array.last
            let ns = namespaceOf entry.ContainerFullName
            let block =
                [ $"module P{lineNumber} ="
                  (if ns = "" then "    open " + shortModule else "    open " + ns)
                  $"    let x () = {shortModule}.{entry.DisplayName}" ]
            // Opening the parent namespace by name is not valid; open the enclosing namespace text.
            addBlock block 2 (Choice1Of2 entry)
        // Type probes give FSharpEntity symbols for type members.
        for container in containers do
            if container.Kind <> "Module" && (container.Members |> List.exists (fun m -> m.Kind <> "Field")) then
                let block = [ $"module T{lineNumber} ="; $"    let x () = typeof<{typeProbeName container}>" ]
                addBlock block 1 (Choice2Of2 container)
        let path = Path.Combine(Path.GetTempPath(), "Axial.ApiProof", Guid.NewGuid().ToString("N") + ".fs")
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, source.ToString())
        let args = Array.concat [ [| "--targetprofile:netcore"; "--noframework" |]; references refDirs; [| path |] ]
        let checker = FSharpChecker.Create()
        let options = checker.GetProjectOptionsFromCommandLineArgs(path, args)
        let results = checker.ParseAndCheckProject(options) |> Async.RunSynchronously
        let uses = results.GetAllUsesOfAllSymbols() |> Array.filter (fun u -> u.Range.FileName = path)
        let byLine = Collections.Generic.Dictionary<int, FSharpSymbol list>()
        for symbolUse in uses do
            let line = symbolUse.Range.StartLine
            let existing = if byLine.ContainsKey line then byLine[line] else []
            byLine[line] <- symbolUse.Symbol :: existing
        let differences = ResizeArray<string>()
        let checkedNames = Collections.Generic.HashSet<string>()
        let compareExpected (entry: Axial.Tool.Api.ApiEntryInfo) (expected: string) =
            if checkedNames.Add (entry.FullName + "|" + defaultArg entry.Signature "") then
                match entry.Signature with
                | None -> ()
                | Some tool ->
                    let toolNorm, expectedNorm = normalizeSignature tool, normalizeSignature expected
                    if toolNorm <> expectedNorm then
                        differences.Add($"{entry.FullName}: tool=`{toolNorm}` compiler=`{expectedNorm}`")
        let compareEntry (entry: Axial.Tool.Api.ApiEntryInfo) (symbol: FSharpSymbol) =
            if checkedNames.Add (entry.FullName + "|" + defaultArg entry.Signature "") then
                match entry.Signature with
                | None -> () // metadata says value vs unit is unknown; tool prints that warning
                | Some tool ->
                    let expected = expectedFromSymbol symbol
                    let toolNorm, expectedNorm = normalizeSignature tool, normalizeSignature expected
                    if toolNorm <> expectedNorm then
                        differences.Add($"{entry.FullName}: tool=`{toolNorm}` compiler=`{expectedNorm}`")
        for kv in lines do
            let symbols = if byLine.ContainsKey kv.Key then byLine[kv.Key] else []
            match kv.Value with
            | Choice1Of2 entry ->
                match symbols |> List.choose (function :? FSharpMemberOrFunctionOrValue as m when m.DisplayName = entry.DisplayName || m.CompiledName = entry.MemberName -> Some m | _ -> None) |> List.tryHead with
                | Some symbol -> compareEntry entry symbol
                | None -> differences.Add($"{entry.FullName}: compiler probe did not resolve")
            | Choice2Of2 container ->
                let shortName = container.FullName.Split('.') |> Array.last
                match symbols |> List.tryFind (function :? FSharpEntity as e -> e.DisplayName = shortName | _ -> false) with
                | Some(:? FSharpEntity as entity) ->
                    let allMembers = entity.MembersFunctionsAndValues |> Seq.filter (fun m -> not m.IsPropertySetterMethod) |> Seq.toArray
                    let used = Collections.Generic.HashSet<int>()
                    for entry in container.Members |> List.filter (fun e -> (e.Kind = "MemberMethod" || e.Kind = "MemberProperty") && e.Signature.IsSome) do
                        let field =
                            if entry.Kind = "MemberProperty" then
                                entity.FSharpFields |> Seq.tryFind (fun f -> f.Name = entry.MemberName || f.Name = entry.DisplayName)
                            else None
                        match field with
                        | Some field -> compareExpected entry (formatFSharpType field.FieldType)
                        | None ->
                            let entityMembers = if entry.Kind = "MemberMethod" then allMembers |> Array.filter (fun m -> not m.IsPropertyGetterMethod) else allMembers
                            let candidates =
                                entityMembers |> Array.indexed
                                |> Array.filter (fun (i, m) -> not (used.Contains i) && (m.DisplayName = entry.DisplayName || m.CompiledName = entry.MemberName))
                                |> Array.map snd
                            match entry.Signature with
                            | None -> ()
                            | Some tool ->
                                let toolNorm = normalizeSignature tool
                                let matching = candidates |> Array.tryFind (fun m -> normalizeSignature (expectedFromSymbol (m :> FSharpSymbol)) = toolNorm)
                                match matching, Array.tryHead candidates with
                                | Some symbol, _ ->
                                    let idx = entityMembers |> Array.findIndex (fun m -> obj.ReferenceEquals(m, symbol))
                                    used.Add idx |> ignore
                                    compareEntry entry (symbol :> FSharpSymbol)
                                | None, Some first ->
                                    let idx = entityMembers |> Array.findIndex (fun m -> obj.ReferenceEquals(m, first))
                                    used.Add idx |> ignore
                                    compareEntry entry (first :> FSharpSymbol)
                                | None, None -> differences.Add($"{entry.FullName}: compiler entity probe did not resolve")
                | _ -> differences.Add($"{container.FullName}: compiler type probe did not resolve")
        let realDiagnostics =
            results.Diagnostics
            |> Array.filter (fun d -> not (d.Message.Contains "Type constraint mismatch when applying the default type"))
        if realDiagnostics.Length > 0 && differences.Count = 0 then
            differences.Add("FCS diagnostics: " + String.concat "; " (realDiagnostics |> Seq.map (fun d -> d.ToString()) |> Seq.truncate 5))
        try Directory.Delete(Path.GetDirectoryName path, true) with _ -> ()
        try Directory.Delete(cache, true) with _ -> ()
        String.concat "\n" differences

    [<Fact>]
    let ``every public function and value signature matches the F# compiler`` () =
        let differences = writeProbe ()
        Assert.True((differences = ""), differences)

    let private runTool (cache: string) (args: string list) =
        let info = System.Diagnostics.ProcessStartInfo("dotnet")
        info.WorkingDirectory <- Path.GetTempPath()
        info.UseShellExecute <- false
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info.Environment["DOTNET_ROLL_FORWARD"] <- "Major"
        info.Environment["NUGET_PACKAGES"] <- cache
        info.ArgumentList.Add(PackageBuild.policyToolDll())
        for arg in args do info.ArgumentList.Add arg
        TestProcess.run 120000 info

    let private withCache test =
        let cache, _ = makeCache ()
        try test cache
        finally try Directory.Delete(cache, true) with _ -> ()

    [<Fact>]
    let ``find ranks synonym queries and collapses Async and With twins`` () =
        withCache (fun cache ->
            for query, expected in [ "write file safely", "Files.writeAtomic"; "deadline", "Flow.timeout"; "time limit", "Flow.timeout" ] do
                let code, out, err = runTool cache [ "api"; "--find"; query ]
                Assert.True((code = 0), out + err)
                let lines = out.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.filter (fun l -> l.Contains " : ")
                Assert.True(lines.Length <= 10, out)
                Assert.Contains(lines |> Array.truncate 3, fun line -> line.Contains expected)
            let code, out, err = runTool cache [ "api"; "--find"; "environment variable" ]
            Assert.True((code = 0), out + err)
            Assert.Contains(out.Split('\n'), fun line -> line.Contains "ConfigSource.environment")
            let code, out, err = runTool cache [ "api"; "--find"; "read all text" ]
            Assert.True((code = 0), out + err)
            Assert.DoesNotContain(out.Split('\n'), fun line -> line.Contains "readAllTextAsync" && line.Contains " : "))
    [<Fact>]
    let ``detail is short with example before remarks and stem twins only`` () =
        withCache (fun cache ->
            let code, flowOut, err = runTool cache [ "api"; "Flow" ]
            Assert.True((code = 0), flowOut + err)
            Assert.True(flowOut.Length < 8192, string flowOut.Length)
            let code, out, err = runTool cache [ "api"; "Flow.map" ]
            Assert.True((code = 0), out + err)
            Assert.True(out.Split('\n').Length <= 25, out)
            Assert.True(out.IndexOf("Example:") < out.IndexOf("If the source"), out)
            let code, out, err = runTool cache [ "api"; "Flow.timeout" ]
            Assert.True((code = 0), out + err)
            Assert.DoesNotContain("timeout<", out)
            Assert.DoesNotContain("ofExit", out)
            for line in out.Split('\n') do Assert.True(line.Length <= 120, line))
    [<Fact>]
    let ``parameterless values and unit functions are not guessed and constraints are clean`` () =
        withCache (fun cache ->
            let code, out, err = runTool cache [ "api"; "Clock.now" ]
            Assert.True((code = 0), out + err)
            // The compiler that built the package may not mark values. Then the tool says so, and never guesses.
            Assert.DoesNotContain("unit -> Flow", out)
            Assert.True(out.Contains "val now : Flow<" || out.Contains "cannot tell", out)
            let code, out, err = runTool cache [ "api"; "Deferred.make" ]
            Assert.True((code = 0), out + err)
            Assert.True(out.Contains "val make : unit -> Flow<" || out.Contains "cannot tell", out)
            let code, out, err = runTool cache [ "api"; "FileSystem.readAllText" ]
            Assert.True((code = 0), out + err)
            Assert.Contains("when 'env :> IHasFileSystem", out)
            Assert.DoesNotContain("and 'env:>", out)
            let code, out, err = runTool cache [ "api"; "Flow.timeot" ]
            Assert.Equal(1, code)
            Assert.Contains("Flow.timeout", out + err)
            Assert.DoesNotContain("Axial.Emit", out + err))
