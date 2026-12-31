namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Text.Json
open Xunit

[<CollectionDefinition("Api", DisableParallelization = true)>]
type ApiCollection() = class end

[<Collection("Api")>]
module ApiTests =
    let private tool () = typeof<Axial.Tool.PolicyLock.Snapshot>.Assembly.Location

    let private runIn environment workingDirectory args =
        let info = ProcessStartInfo("dotnet")
        info.WorkingDirectory <- workingDirectory
        info.UseShellExecute <- false
        info.Environment["DOTNET_ROLL_FORWARD"] <- "Major"
        for key, value in environment do info.Environment[key] <- value
        info.ArgumentList.Add(tool ())
        for arg in args do info.ArgumentList.Add(arg)
        TestProcess.run 120000 info

    let private run workingDirectory args = runIn [] workingDirectory args

    let private packages () =
        let repo = PackageBuild.repoRoot ()
        let root = Path.Combine(Path.GetTempPath(), "Axial.ApiTests.Packages")
        let version = "0.19.0-test.1"
        let feed = Path.Combine(root, "feed")
        let cache = Path.Combine(root, "cache")
        let marker = Path.Combine(root, "complete")
        Directory.CreateDirectory feed |> ignore
        if not (File.Exists marker) then
            for project in [ "src/Axial/Axial.fsproj"; "src/Axial.Network/Axial.Network.fsproj" ] do
                let info = ProcessStartInfo(PackageBuild.dotnetHost ())
                info.WorkingDirectory <- repo
                info.UseShellExecute <- false
                info.Environment["DOTNET_ROLL_FORWARD"] <- "Major"
                for arg in [ "pack"; Path.Combine(repo, project); "-c"; PackageBuild.configuration (); "-o"; feed; "-p:Version=" + version; "--nologo"; "-v:q"; "-nodeReuse:false" ] do
                    info.ArgumentList.Add arg
                let code, out, err = TestProcess.run 300000 info
                if code <> 0 then failwithf "pack %s failed:\n%s\n%s" project out err
            for nupkg in Directory.GetFiles(feed, "*.nupkg") do
                let packageFile = ZipFile.OpenRead nupkg
                try
                    let nuspec = packageFile.Entries |> Seq.find (fun e -> e.FullName.EndsWith ".nuspec")
                    use reader = new StreamReader(nuspec.Open())
                    let text = reader.ReadToEnd()
                    let id =
                        let start = text.IndexOf("<id>", StringComparison.Ordinal) + 4
                        text.Substring(start, text.IndexOf("</id>", start, StringComparison.Ordinal) - start)
                    let folder = Path.Combine(cache, id.ToLowerInvariant(), version.ToLowerInvariant())
                    if Directory.Exists folder then Directory.Delete(folder, true)
                    packageFile.Dispose()
                    ZipFile.ExtractToDirectory(nupkg, folder)
                finally
                    ()
            // A second, older Axial in the same cache so newest-in-cache selection is exercised.
            let old = Path.Combine(cache, "axial", "0.18.0")
            let newer = Path.Combine(cache, "axial", version)
            Directory.CreateDirectory old |> ignore
            for folder in [ "lib/net8.0"; "fable" ] do
                let source = Path.Combine(newer, folder)
                if Directory.Exists source then
                    let destination = Path.Combine(old, folder)
                    Directory.CreateDirectory destination |> ignore
                    for file in Directory.GetFiles source do
                        File.Copy(file, Path.Combine(destination, Path.GetFileName file), true)
            File.WriteAllText(marker, version)
        feed, cache, version

    let private writeProject (root: string) (cache: string) (version: string) =
        let packageEntry id =
            let path = "lib/net8.0/" + id + ".dll"
            $"\"{id}/{version}\": {{\"type\":\"package\",\"compile\":{{\"{path}\":{{}}}},\"runtime\":{{\"{path}\":{{}}}}}}"
        let assets =
            $"""{{"version":3,"targets":{{"net8.0":{{{packageEntry "Axial"},{packageEntry "Axial.Network"}}}}},"libraries":{{"Axial/{version}":{{"type":"package"}},"Axial.Network/{version}":{{"type":"package"}}}},"packageFolders":{{"{cache.Replace("\\", "\\\\")}":{{}}}}}}"""
        let obj = Path.Combine(root, "obj")
        Directory.CreateDirectory obj |> ignore
        File.WriteAllText(Path.Combine(root, "App.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), assets)

    let private tempDir () =
        let dir = Path.Combine(Path.GetTempPath(), "Axial.ApiTests", Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        dir

    let private withProject (test: string -> string -> string -> unit) =
        let (_, cache, version) = packages ()
        let root = tempDir ()
        try
            writeProject root cache version
            test root cache version
        finally TestDirectory.delete root

    [<Fact>]
    let ``api shows a function signature, docs, package version and near twins under 40 lines`` () =
        withProject (fun root _ _ ->
            let code, out, err = runIn [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ] root [ "api"; "Flow.timeout" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains("Axial.Flow.timeout", text)
            Assert.Contains("after: TimeSpan", text)
            Assert.Contains("timeoutError: 'error", text)
            Assert.Contains("Flow<'env, 'error, 'value>", text)
            Assert.Contains("Axial 0.19.0-test.1", text)
            Assert.Contains("Fails with the supplied typed error", text)
            Assert.Contains("timed-out flow is interrupted", text)
            Assert.Contains("timeoutToOk", text)
            Assert.True(text.Split('\n').Length <= 25, text))

    [<Fact>]
    let ``api shows a generic function with constraints from the DLL`` () =
        withProject (fun root _ _ ->
            let code, out, err = runIn [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ] root [ "api"; "Network.connect" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains("when 'env :> IHasNetwork", text)
            Assert.Contains("endpoint: Endpoint", text)
            Assert.Contains("Flow<'env, NetworkError, Connection>", text))

    [<Fact>]
    let ``api lists module and package functions one per line`` () =
        withProject (fun root _ _ ->
            let env = [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ]
            let code, out, err = runIn env root [ "api"; "Flow" ]
            Assert.True((code = 0), out + err)
            Assert.Contains("Flow.timeout", out)
            Assert.Contains("Flow.map", out)
            Assert.True(out.Length < 8192, string out.Length)
            Assert.Contains("timeout:", out)
            let code, out, err = runIn env root [ "api"; "Axial.Network" ]
            Assert.True((code = 0), out + err)
            Assert.Contains("Network.readFrame", out)
            Assert.Contains("Framing.exactly", out)
            Assert.Contains("Network.writeFrame", out))

    [<Fact>]
    let ``api shows a union with its cases and an operator and builder member`` () =
        withProject (fun root _ _ ->
            let env = [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ]
            let code, out, err = runIn env root [ "api"; "Exit" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains("type Exit<'value, 'error>", text)
            Assert.Contains("| Success", text)
            Assert.Contains("| Failure", text)
            Assert.Contains("Represents the final outcome", text)
            let code, out, err = runIn env root [ "api"; "Flow.(>>=)" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains("(>>=)", text)
            Assert.Contains("Sequences a synchronous continuation", text)
            let code, out, err = runIn env root [ "api"; "FlowBuilder.Bind" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains("Bind", text)
            Assert.Contains("binder", text))

    [<Fact>]
    let ``api find returns at most ten ranked hits in names and comments`` () =
        withProject (fun root _ _ ->
            let env = [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ]
            let code, out, err = runIn env root [ "api"; "--find"; "time limit" ]
            let text = out + err
            Assert.True((code = 0), text)
            let hits = text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.filter (fun line -> line.Contains " : ")
            Assert.InRange(hits.Length, 1, 10)
            Assert.Contains("timeout", text.ToLowerInvariant())
            Assert.Contains(hits, fun line -> line.Contains "Flow.timeout")
            Assert.Contains(hits |> Array.truncate 3, fun line -> line.Contains "Flow.timeout"))

    [<Fact>]
    let ``api unknown name exits 1 with nearest names and no project exits 2 with what it looked for`` () =
        withProject (fun root _ _ ->
            let env = [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ]
            let code, out, err = runIn env root [ "api"; "Flow.timeot" ]
            let text = out + err
            Assert.Equal(1, code)
            Assert.Contains("timeout", text)
            let empty = tempDir ()
            try
                let code, out, err = runIn [ "NUGET_PACKAGES", Path.Combine(empty, "missing-packages") ] empty [ "api"; "Flow.timeout" ]
                let text = out + err
                Assert.Equal(2, code)
                Assert.Contains("project", text)
                Assert.Contains("NuGet", text)
            finally TestDirectory.delete empty)

    [<Fact>]
    let ``api without a project uses the newest Axial package in the NuGet cache and says so`` () =
        let (_, cache, version) = packages ()
        let root = tempDir ()
        try
            let code, out, err = runIn [ "NUGET_PACKAGES", cache ] root [ "api"; "Flow.timeout" ]
            let text = out + err
            Assert.True((code = 0), text)
            Assert.Contains(version, text)
            Assert.Contains("newest", text.ToLowerInvariant())
            Assert.Contains("cache", text.ToLowerInvariant())
            Assert.DoesNotContain("Axial 0.18.0", text)
        finally TestDirectory.delete root

    [<Fact>]
    let ``api json has schema status and result fields`` () =
        withProject (fun root _ _ ->
            let code, out, err = runIn [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ] root [ "api"; "Flow.timeout"; "--json" ]
            Assert.True((code = 0), out + err)
            use doc = JsonDocument.Parse(out)
            Assert.Equal("axial.api.v1", doc.RootElement.GetProperty("schema").GetString())
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString())
            Assert.Contains("Flow.timeout", doc.RootElement.GetProperty("message").GetString())
            let code, out, _ = runIn [ "NUGET_PACKAGES", (packages() |> fun (_, c, _) -> c) ] root [ "api"; "Flow.timeot"; "--json" ]
            Assert.Equal(1, code)
            use doc = JsonDocument.Parse(out)
            Assert.Equal("error", doc.RootElement.GetProperty("status").GetString())
            Assert.False(doc.RootElement.GetProperty("errorCode").GetRawText() = "null"))

    [<Fact>]
    let ``init agents writes one marked section, preserves user text and is safe to repeat`` () =
        let root = tempDir ()
        try
            let code, out, err = run root [ "init"; "--agents" ]
            Assert.True((code = 0), out + err)
            let path = Path.Combine(root, "AGENTS.md")
            Assert.True(File.Exists path)
            let first = File.ReadAllText path
            Assert.Contains("dotnet axial api", first)
            Assert.Contains("<!-- axial:api:start -->", first)
            Assert.Contains("<!-- axial:api:end -->", first)
            Assert.True(first.Split('\n').Length <= 12, first)
            // The needs that send people to raw .NET tasks, each with the function to use.
            for name in [ "Flow.timeout"; "Flow.race"; "Flow.ensuring"; "Deferred.await"; "StartAsTask"; "Flow.fork" ] do
                Assert.Contains(name, first)
            let code, out, err = run root [ "init"; "--agents" ]
            Assert.True((code = 0), out + err)
            Assert.Equal(first, File.ReadAllText path)
            Assert.Equal(1, (first.Split('\n') |> Array.filter ((=) "<!-- axial:api:start -->")).Length)
            let other = tempDir ()
            try
                File.WriteAllText(Path.Combine(other, "AGENTS.md"), "# Mine\n\nKeep this text.\n")
                let code, out, err = run other [ "init"; "--agents" ]
                Assert.True((code = 0), out + err)
                let text = File.ReadAllText(Path.Combine(other, "AGENTS.md"))
                Assert.StartsWith("# Mine\n\nKeep this text.\n", text)
                Assert.Contains("dotnet axial api", text)
                let code, out, err = run other [ "init"; "--agents" ]
                Assert.True((code = 0), out + err)
                let again = File.ReadAllText(Path.Combine(other, "AGENTS.md"))
                Assert.Equal(text, again)
                Assert.Equal(1, (again.Split('\n') |> Array.filter ((=) "<!-- axial:api:start -->")).Length)
            finally TestDirectory.delete other
        finally TestDirectory.delete root
