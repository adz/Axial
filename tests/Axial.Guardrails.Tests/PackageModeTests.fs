namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// Verifies the consumer-facing behaviour of `build/Axial.Guardrails.props`, which a `dotnet add
/// package Axial.Guardrails` import exercises. A real consumer gets the analyzer pre-built inside the
/// restored nupkg; this test imports the same props/targets files and points `_AxialGuardrailsAnalyzersPath`
/// at this repository's own build output, so it checks the props mapping without packing.
module PackageModeTests =
    [<Fact>]
    let ``slice2 modes separate stamps without changing role selection or environment defaults`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-modes-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            writeV2Policy dir "domain" "warn"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let report () =
                Directory.GetFiles(dir, "*.result.xml", SearchOption.AllDirectories)
                |> Array.exactlyOne |> System.Xml.Linq.XDocument.Load
            let attribute name = (report ()).Root.Attribute(System.Xml.Linq.XName.Get name).Value
            // Normal verbosity: a cached Fast AXG001 is Info, which replays below the minimal console.
            let build mode environment extra =
                let args = "-v:normal" :: extra @ (mode |> Option.map (fun value -> ["-p:AxialGuardrailsMode=" + value]) |> Option.defaultValue [])
                let result = runBuildWithEnvironment environment args project None
                Assert.True(result.ExitCode = 0, result.Output)
                Assert.Contains("AXG001", result.Output)
                result.Output
            build None [] [] |> ignore
            Assert.Equal("Full", attribute "mode")
            let original = attribute "fingerprint"
            for mode in ["Fast"; "Full"; "Fast"] do
                let output = build (Some mode) [] []
                Assert.Contains("Running Axial.Guardrails analysis", output)
                Assert.Equal(mode, attribute "mode")
                Assert.All((report ()).Root.Elements(System.Xml.Linq.XName.Get "coverage"), fun entry ->
                    Assert.Equal(mode, entry.Attribute(System.Xml.Linq.XName.Get "mode").Value))
                let cached = build (Some mode) [] []
                Assert.DoesNotContain("Running Axial.Guardrails analysis", cached)
            build (Some "Fast") ["CI", "true"] ["-p:Configuration=Release"] |> ignore
            Assert.Equal("Fast", attribute "mode")
            build None ["CI", "true"] ["-p:Configuration=Release"] |> ignore
            Assert.Equal("Full", attribute "mode")
            build None ["CI", "false"] [] |> ignore
            Assert.Equal(original, attribute "fingerprint")
            let invalid = runBuildWithArgs ["-p:AxialGuardrailsMode=Auto"] project None
            Assert.NotEqual(0, invalid.ExitCode)
            Assert.Contains("AxialGuardrailsMode must be Fast or Full", invalid.Output)
        finally TestDirectory.delete dir

    [<Theory>]
    [<InlineData("Fast")>]
    [<InlineData("Full")>]
    let ``a file that claims a defined capability may call its API and nothing else`` mode =
        let dir = Path.Combine(Path.GetTempPath(), "axial-file-effects-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet increment x = x + 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            File.WriteAllText(Path.Combine(dir, "dns.capability.toml"), "name = \"dns\"\nservice = \"IDns\"\nreplaces = [ \"any:System.Net.Dns\" ]\n")
            let definition = "<ItemGroup><AxialCapabilityDefinition Include=\"dns.capability.toml\" /></ItemGroup>"
            File.WriteAllText(project, File.ReadAllText(project).Replace("<Compile Include=\"Program.fs\" />", "<Compile Include=\"Program.fs\" /><Compile Include=\"Effects.fs\" AxialCapability=\"dns\" />").Replace("</Project>", definition + "</Project>"))
            File.WriteAllText(Path.Combine(dir, "Effects.fs"), "module Effects\nlet host () = System.Net.Dns.GetHostName()\n")
            writeV2Policy dir "domain" "deny"
            writeFixtureLock dir
            let args = ["-p:AxialGuardrailsMode=" + mode]
            let owned = runBuildWithArgs args project None
            Assert.True(owned.ExitCode = 0, owned.Output)
            Assert.DoesNotContain("AXG001", owned.Output)
            // The implementation owns the Dns API, not every effect: the clock is reported there like anywhere else.
            File.AppendAllText(Path.Combine(dir, "Effects.fs"), "let now () = System.DateTime.UtcNow\n")
            let foreign = runBuildWithArgs args project None
            Assert.Equal((mode = "Fast"), (foreign.ExitCode = 0))
            Assert.Contains("This file claims the dns capability", foreign.Output)
            File.WriteAllText(Path.Combine(dir, "Effects.fs"), "module Effects\nlet host () = System.Net.Dns.GetHostName()\n")
            File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\nlet host () = System.Net.Dns.GetHostName()\n")
            let misplaced = runBuildWithArgs args project None
            Assert.Equal((mode = "Fast"), (misplaced.ExitCode = 0))
            Assert.Contains("Replace it with IDns", misplaced.Output)
        finally TestDirectory.delete dir

    [<Theory>]
    [<InlineData("Auto")>]
    [<InlineData("fast")>]
    [<InlineData("FULL")>]
    let ``slice2 invalid mode fails even when analysis is disabled`` mode =
        let result = buildConsumerInTemp (fun dir ->
            writeConsumerProject dir ($"<TargetFramework>net10.0</TargetFramework><AxialGuardrailsMode>{mode}</AxialGuardrailsMode><AxialGuardrailsEnabled>false</AxialGuardrailsEnabled>") "module Consumer\n")
        Assert.NotEqual(0, result.ExitCode)
        Assert.Contains("AxialGuardrailsMode must be Fast or Full", result.Output)

    [<Theory>]
    [<InlineData("Fast")>]
    [<InlineData("Full")>]
    let ``test role retains AXG001 guidance with mode appropriate certainty`` mode =
        let build optIn = buildConsumerInTemp (fun dir ->
            writeConsumerProject dir ($"<TargetFramework>net10.0</TargetFramework><AxialGuardrailsMode>{mode}</AxialGuardrailsMode>") "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n"
            writeV2Policy dir "test" "deny"
            if optIn then
                File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "\n[roles.test.rules]\n\"effects.ambient\" = \"deny\"\n")
                writeFixtureLock dir)
        // The test role warns by default in both modes; deny is an explicit opt-in that only Full can enforce.
        let warned = build false
        Assert.True((warned.ExitCode = 0), warned.Output)
        Assert.Contains("AXG001", warned.Output)
        if mode = "Full" then Assert.Contains("warning AXG001", warned.Output)
        let denied = build true
        Assert.Equal((mode = "Fast"), (denied.ExitCode = 0))
        Assert.Contains("AXG001", denied.Output)

    [<Fact>]
    let ``slice2 command timeout kills tree and inherited pipes cannot hang`` () =
        if not (OperatingSystem.IsWindows()) then
            let watch = Stopwatch.StartNew()
            let error = Assert.ThrowsAny<Exception>(fun () -> Axial.Tool.Command.run (Path.GetTempPath()) "/bin/sh" ["-c"; "sleep 30 & wait"] 100 false |> ignore)
            Assert.Contains("timed out", error.Message)
            Assert.True(watch.Elapsed.TotalSeconds < 10.)
            let code, output, _ = Axial.Tool.Command.run (Path.GetTempPath()) "/bin/sh" ["-c"; "sleep 4 & echo parent-exited"] 1000 false
            Assert.Equal(0, code)
            Assert.Contains("parent-exited", output)
            Assert.True(watch.Elapsed.TotalSeconds < 4.)
