namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// Policy levels, baselines and removed settings.
module PackagePolicyTests =
    [<Fact>]
    let ``guide checkpoint switches invalidate cached analysis and retain noted Info`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guide-checkpoint-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            // No policy file: this fixture tests the package's checkpoint, not policy approval.
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet f () = try failwith \"bad\" with _ -> ()\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let normal = runBuild project None
            Assert.True(normal.ExitCode = 0, normal.Output)
            Assert.Contains("warning AXG010", normal.Output)
            let checkpoint = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true" ] project None
            Assert.NotEqual(0, checkpoint.ExitCode)
            Assert.Contains("error AXG010", checkpoint.Output)
            File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\nlet f () = try failwith \"bad\" with _ -> () // axial-note swallowed-exn: best effort observer\n")
            // Acknowledged Info is logged below the minimal console verbosity.
            let noted = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true"; "-v:normal" ] project None
            Assert.True(noted.ExitCode = 0, noted.Output)
            Assert.Contains("info axg010", noted.Output.ToLowerInvariant())
            Assert.Contains("best effort observer", noted.Output)
            Assert.DoesNotContain("AXG002", noted.Output)
            let repeated = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true"; "-v:normal" ] project None
            Assert.True(repeated.ExitCode = 0, repeated.Output)
            Assert.DoesNotContain("Running Axial.Guardrails analysis", repeated.Output)
            Assert.Contains("info axg010", repeated.Output.ToLowerInvariant())
            Assert.Contains("best effort observer", repeated.Output)
            File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\n// axial-note swallowed-exn: stale\nlet value = 1\n")
            let invalid = runBuild project None
            Assert.True(invalid.ExitCode = 0, invalid.Output)
            Assert.Contains("warning AXG002", invalid.Output)
            let invalidCheckpoint = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true" ] project None
            Assert.NotEqual(0, invalidCheckpoint.ExitCode)
            Assert.Contains("error AXG002", invalidCheckpoint.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``test project defaults run note integrity and ignore lock`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guide-test-defaults-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject>" "module Consumer\nlet x = lock (obj()) (fun () -> 1)\n"
            writeV2Policy dir "test" "deny"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let checkpoint = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true" ] project None
            Assert.True(checkpoint.ExitCode = 0, checkpoint.Output)
            Assert.DoesNotContain("AXG009", checkpoint.Output)
            File.AppendAllText(Path.Combine(dir, "Program.fs"), "// axial-note swallowed-exn: stale\n")
            let invalid = runBuild project None
            Assert.True(invalid.ExitCode = 0, invalid.Output)
            Assert.Contains("warning AXG002", invalid.Output)
            let rejected = runBuildWithArgs [ "-p:AxialGuardrailsCheckpoint=true" ] project None
            Assert.NotEqual(0, rejected.ExitCode)
            Assert.Contains("error AXG002", rejected.Output)
        finally
            TestDirectory.delete dir


    [<Fact>]
    let ``policy baseline prepares current rule candidates without approval and is repeatable`` () =
        withConsumerProject "module Consumer\nlet now () = (System.DateTimeOffset.UtcNow, System.DateTimeOffset.UtcNow)\n" (fun dir project ->
            writeV2Policy dir "domain" "deny"
            let baseline = Path.Combine(dir, "Axial.Guardrails.baseline")
            let preserved = "AXG003\tOld.fs\t" + String('a', 64) + "\n"
            File.WriteAllText(baseline, preserved)
            writeFixtureLock dir
            let lockPath = Path.Combine(dir, "Axial.Guardrails.lock")
            let locked = File.ReadAllBytes lockPath
            let toml = File.ReadAllBytes(Path.Combine(dir, "Axial.Guardrails.toml"))
            runPolicyTool dir ["policy"; "baseline"; "--rule"; "effects.ambient"; "--json"]
            let proposed = File.ReadAllText baseline
            Assert.Contains(preserved.Trim(), proposed)
            let entries = File.ReadAllLines baseline |> Array.filter (fun line -> line.StartsWith("AXG001\t"))
            Assert.Single entries |> ignore
            Assert.Matches("^AXG001\\tProgram.fs\\t[0-9a-f]{64} x2$", entries[0])
            Assert.Equal<byte>(locked, File.ReadAllBytes lockPath)
            Assert.Equal<byte>(toml, File.ReadAllBytes(Path.Combine(dir, "Axial.Guardrails.toml")))
            Assert.DoesNotContain("REVIEWED_POINT", File.ReadAllText lockPath)
            runPolicyTool dir ["policy"; "baseline"; "--rule"; "effects.ambient"]
            Assert.Equal(proposed, File.ReadAllText baseline)
            Assert.Equal<byte>(locked, File.ReadAllBytes lockPath)
            // Candidates are consumed by the real analyzer, not just syntactically plausible rows.
            let built = runBuild project None
            Assert.True(built.ExitCode = 0, built.Output))

    [<Fact>]
    let ``policy baseline preserves analyzer crash diagnostics from quiet builds`` () =
        if not (OperatingSystem.IsWindows()) then
            withConsumerProject "module Consumer\nlet value = 1\n" (fun dir project ->
                writeV2Policy dir "domain" "deny"
                let script = Path.Combine(dir, "crash.sh")
                let diagnostic = "Unhandled exception: synthetic analyzer startup failure"
                File.WriteAllText(script, $"printf '%%s\\n' '{diagnostic}'\nexit 22\n")
                let xml = System.Xml.Linq.XDocument.Load project
                let command = xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsExe") |> Seq.exactlyOne
                command.Value <- $"sh \"{script}\""
                xml.Save project
                let failure = Record.Exception(fun () -> runPolicyTool dir ["policy"; "baseline"; "--rule"; "effects.ambient"])
                Assert.NotNull failure
                Assert.Contains("exit code 22", failure.Message)
                Assert.Contains(diagnostic, failure.Message))

    [<Fact>]
    let ``policy baseline uses repository paths for nested baselines and never multiplies framework counts`` () =
        withConsumerProject "module Consumer\nlet now () = (System.DateTimeOffset.UtcNow, System.DateTimeOffset.UtcNow)\n" (fun dir project ->
            writeConsumerProject dir "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>" "module Consumer\nlet now () = (System.DateTimeOffset.UtcNow, System.DateTimeOffset.UtcNow)\n"
            Directory.CreateDirectory(Path.Combine(dir, "policy")) |> ignore
            File.WriteAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "version = 2\nbaseline = \"policy/adoption.baseline\"\n[default]\nrole = \"domain\"\n[roles.domain.rules]\n\"effects.ambient\" = \"deny\"\n")
            File.WriteAllText(Path.Combine(dir, "policy/adoption.baseline"), "")
            writeFixtureLock dir
            let locked = File.ReadAllBytes(Path.Combine(dir, "Axial.Guardrails.lock"))
            runPolicyTool dir ["policy"; "baseline"; "--rule"; "effects.ambient"]
            let entries = File.ReadAllLines(Path.Combine(dir, "policy/adoption.baseline")) |> Array.filter (fun line -> not (line.StartsWith "#"))
            Assert.Single entries |> ignore
            Assert.Matches("^AXG001\\tProgram.fs\\t[0-9a-f]{64} x2$", entries[0])
            Assert.Equal<byte>(locked, File.ReadAllBytes(Path.Combine(dir, "Axial.Guardrails.lock")))
            let built = runBuild project None
            Assert.True(built.ExitCode = 0, built.Output))

    [<Fact>]
    let ``legacy severity property fails every build with an actionable replacement`` () =
        withConsumerProject "module Consumer\nlet value = 1\n" (fun _ project ->
            let warning = runBuildWithArgs [ "-p:AxialGuardrailsSeverity=warning" ] project None
            Assert.NotEqual(0, warning.ExitCode)
            Assert.Equal(1, countSeverityError warning.Output)
            Assert.Contains("policy-roles", warning.Output)
            Assert.Contains("AxialGuardrailsSeverity", warning.Output)
            Assert.Contains("Axial.Guardrails.toml", warning.Output)
            Assert.Contains("AXG009", warning.Output)
            let repeated = runBuildWithArgs [ "-p:AxialGuardrailsSeverity=warning" ] project None
            Assert.NotEqual(0, repeated.ExitCode)
            Assert.Equal(1, countSeverityError repeated.Output)
            let unset = runBuildWithArgs [] project None
            Assert.True(unset.ExitCode = 0, unset.Output)
            Assert.Equal(0, countSeverityError unset.Output))

    [<Fact>]
    let ``legacy severity environment spellings fail and disabled analysis does not hide them`` () =
        withConsumerProject "module Consumer\nlet value = 1\n" (fun _ project ->
            let propertyStyle = runBuildWithEnvironment [ "AxialGuardrailsSeverity", "warning" ] [] project None
            Assert.NotEqual(0, propertyStyle.ExitCode)
            Assert.Equal(1, countSeverityError propertyStyle.Output)
            let underscore = runBuildWithEnvironment [ "AXIAL_GUARDRAILS_SEVERITY", "warning" ] [] project None
            Assert.NotEqual(0, underscore.ExitCode)
            Assert.Equal(1, countSeverityError underscore.Output)
            let disabled = runBuildWithEnvironment [ "AXIAL_GUARDRAILS_SEVERITY", "warning" ] [ "-p:AxialGuardrailsEnabled=false" ] project None
            Assert.NotEqual(0, disabled.ExitCode)
            Assert.Equal(1, countSeverityError disabled.Output))

    [<Theory>]
    [<InlineData("AXIAL_GUARDRAILS_SEVERITY")>]
    [<InlineData("AxialGuardrailsSeverity")>]
    let ``standalone analyzer cli fails for removed severity settings`` (setting: string) =
        withConsumerProject "module Consumer\nlet value = 1\n" (fun dir project ->
            let built = runBuild project None
            Assert.True(built.ExitCode = 0, built.Output)
            let info = ProcessStartInfo(dotnetHost ())
            info.WorkingDirectory <- dir
            info.UseShellExecute <- false
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            info.Environment[setting] <- "warning"
            info.Environment[Axial.Guardrails.GuardrailConfig.EnvironmentVariable] <- ""
            for arg in ["--roll-forward"; "LatestMajor"; cliDll (); "--project"; project; "--analyzers-path"; analyzersPath (); "--include-analyzers"; "EffectBoundary"] do
                info.ArgumentList.Add arg
            let exitCode, output, errors = TestProcess.run 90000 info
            let text = output + errors
            Assert.NotEqual(0, exitCode)
            Assert.Contains("error AXIALGR001", text)
            Assert.Contains("policy-roles", text))

    [<Fact>]
    let ``legacy severity warning never downgrades a block finding`` () =
        withConsumerProject "module Consumer\nopen System.Threading.Tasks\nlet value = TaskCompletionSource<int>()\n" (fun _ project ->
            let result = runBuildWithArgs [ "-p:AxialGuardrailsSeverity=warning"; "-p:AxialGuardrailsInTests=all" ] project None
            Assert.NotEqual(0, result.ExitCode)
            Assert.Contains("AXIALGR001", result.Output)
            Assert.Contains("AXG009", result.Output))

    [<Fact>]
    let ``package build imports expose only v2 policy controls`` () =
        let buildDir = Path.Combine(repoRoot (), "src", "Axial.Guardrails", "build")
        let imports =
            [ "Axial.Guardrails.props"; "Axial.Guardrails.targets" ]
            |> List.map (fun file -> File.ReadAllText(Path.Combine(buildDir, file)))
            |> String.concat "\n"
        for removed in
            [ "AxialGuardrailsUseLegacyPolicy"
              "AxialGuardrailsGenerateBaseline"
              "AxialGuardrailsBoundary" ] do
            Assert.DoesNotContain(removed, imports)
        Assert.Contains("AXIALGR001", imports)

    [<Fact>]
    let ``no-op builds never launch a policy tool to select analyzers`` () =
        let targets = File.ReadAllText(Path.Combine(repoRoot (), "src", "Axial.Guardrails", "build", "Axial.Guardrails.targets"))
        Assert.DoesNotContain("project-role", targets)
        Assert.DoesNotContain("--include-analyzers", targets)
        let document = System.Xml.Linq.XDocument.Parse targets
        let configTarget = document.Descendants() |> Seq.find (fun node -> node.Name.LocalName = "Target" && (node.Attribute(System.Xml.Linq.XName.Get "Name")).Value = "AxialGuardrailsWriteConfig")
        Assert.DoesNotContain(configTarget.Descendants(), fun node -> node.Name.LocalName = "Exec")

    [<Fact>]
    let ``v2 roles and levels remain enforced while lock drift only warns`` () =
        let build role level mutateAfterLock =
            buildConsumerInTemp
                (fun dir ->
                    writeConsumer dir
                    writeV2Policy dir role level
                    if mutateAfterLock then File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "# drift\n"))


        let host = build "host" "deny" false
        Assert.True(host.ExitCode = 0, host.Output)
        Assert.DoesNotContain("AXG001", host.Output)

        // A capabilities-role project grants nothing by itself: only files that claim a capability may call its API.
        let capability = build "capabilities" "deny" false
        Assert.NotEqual(0, capability.ExitCode)
        Assert.Contains("error AXG001", capability.Output)

        let warning = build "domain" "warn" false
        Assert.True(warning.ExitCode = 0, warning.Output)
        Assert.Contains("warning AXG001", warning.Output)

        let drift = build "domain" "deny" true
        Assert.NotEqual(0, drift.ExitCode)
        Assert.Contains("Policy changed since the last review:", drift.Output)
        Assert.Contains("error AXG001", drift.Output)
        let openDrift = build "host" "deny" true
        Assert.True(openDrift.ExitCode = 0, openDrift.Output)
        Assert.Contains("axial policy review", openDrift.Output)

    [<Theory>]
    [<InlineData("test", false, false, false)>]
    [<InlineData("domain", true, false, true)>]
    [<InlineData("test", false, true, false)>]
    let ``AXG001 guidance is retained independently of test SDK and InTests`` role isTest all expectsError =
        let result =
            buildConsumerInTemp (fun dir ->
                writeConsumerProject dir
                    ($"<TargetFramework>net10.0</TargetFramework><IsTestProject>{isTest.ToString().ToLowerInvariant()}</IsTestProject>" +
                     (if all then "<AxialGuardrailsInTests>all</AxialGuardrailsInTests>" else ""))
                    "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n"
                writeV2Policy dir "domain" "deny"
                File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), $"\n[projects]\n{role} = [\"Consumer.fsproj\"]\n")
                writeFixtureLock dir)
        // The test role warns by default; the domain role keeps deny.
        Assert.True((expectsError = (result.ExitCode <> 0)), result.Output)
        Assert.Contains("AXG001", result.Output)

    [<Fact>]
    let ``changing InTests invalidates cached analysis without dropping AXG001`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-selection-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n"
            writeV2Policy dir "test" "deny"
            let project = Path.Combine(dir, "Consumer.fsproj")
            // Test-role AXG001 warns by default, so every build succeeds and still reports it.
            let first = runBuild project None
            Assert.True((first.ExitCode = 0), first.Output)
            Assert.Contains("AXG001", first.Output)
            let all = runBuildWithArgs [ "-p:AxialGuardrailsInTests=all" ] project None
            Assert.True((all.ExitCode = 0), all.Output)
            Assert.Contains("AXG001", all.Output)
            let reduced = runBuild project None
            Assert.True((reduced.ExitCode = 0), reduced.Output)
            Assert.Contains("Running Axial.Guardrails analysis", reduced.Output)
            Assert.Contains("AXG001", reduced.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``test policy can allow ambient effects without disabling guessed wait guidance`` () =
        let allowTestEffects dir =
            writeV2Policy dir "test" "deny"
            File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "\n[roles.test.rules]\n\"effects.ambient\" = \"allow\"\n")
            writeFixtureLock dir
        let build source =
            buildConsumerInTemp (fun dir ->
                writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject>" source
                allowTestEffects dir)

        let ambient = build "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n"
        Assert.True(ambient.ExitCode = 0, ambient.Output)
        Assert.DoesNotContain("AXG001", ambient.Output)

        let guessedWait =
            build "module Consumer\nlet wait () = task { do! System.Threading.Tasks.Task.Delay 10 }\n"
        Assert.True(guessedWait.ExitCode = 0, guessedWait.Output)
        Assert.Contains("warning AXG013", guessedWait.Output)

        let checkpoint =
            buildConsumerInTemp (fun dir ->
                writeConsumerProject dir
                    "<TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject><AxialGuardrailsCheckpoint>true</AxialGuardrailsCheckpoint>"
                    "module Consumer\nlet wait () = task { do! System.Threading.Tasks.Task.Delay 10 }\n"
                allowTestEffects dir)
        Assert.True(checkpoint.ExitCode <> 0, checkpoint.Output)
        Assert.Contains("error AXG013", checkpoint.Output)
