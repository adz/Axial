namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// Target frameworks, and when an unchanged build may skip the analysis.
module PackageStampTests =
    [<Fact>]
    let ``missing analyzer folder fails instead of silently skipping`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-consumer-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            let project = Path.Combine(dir, "Consumer.fsproj")
            let xml = File.ReadAllText project
            let missing = Path.Combine(dir, "missing-analyzers")
            let bootstrapProject = Path.Combine(repoRoot (), "src", "Axial.Guardrails", "Axial.Guardrails.fsproj") |> xmlEscape
            let bootstrapElement = $"<_AxialGuardrailsBootstrapProject>{bootstrapProject}</_AxialGuardrailsBootstrapProject>"
            File.WriteAllText(project, xml.Replace(analyzersPath (), missing).Replace(bootstrapElement, "<_AxialGuardrailsBootstrapProject />"))
            let result = runBuild project None
            Assert.NotEqual(0, result.ExitCode)
            Assert.Contains("analyzer folder is missing", result.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``analyzes code selected by every target framework`` () =
        let write dir =
            writeConsumerProject
                dir
                "<TargetFrameworks>netstandard2.1;net10.0</TargetFrameworks>"
                "module Consumer\ntype Conditional = Value of int\n#if NET10_0\nlet render value = sprintf \"%A\" value\n#endif\n"

        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-consumer-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            write dir
            let project = Path.Combine(dir, "Consumer.fsproj")
            let netstandard = runBuild project (Some "netstandard2.1")
            let net10 = runBuild project (Some "net10.0")

            Assert.Equal(0, netstandard.ExitCode)
            Assert.DoesNotContain("AXG006", netstandard.Output)
            Assert.True(net10.ExitCode <> 0, net10.Output)
            Assert.Contains("error AXG006", net10.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``a designated target framework is the only analyzed target`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-designated-tfm-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject
                dir
                "<TargetFrameworks>netstandard2.1;net10.0</TargetFrameworks><_AxialGuardrailsDesignatedTargetFramework>net10.0</_AxialGuardrailsDesignatedTargetFramework>"
                "module Consumer\nlet value = System.DateTimeOffset.UtcNow\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let netstandard = runBuild project (Some "netstandard2.1")
            Assert.Equal(0, netstandard.ExitCode)
            Assert.DoesNotContain("Running Axial.Guardrails analysis", netstandard.Output)

            let net10 = runBuild project (Some "net10.0")
            Assert.NotEqual(0, net10.ExitCode)
            Assert.Contains("error AXG001", net10.Output)
            Assert.Contains("Running Axial.Guardrails analysis", net10.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``a build shows one drift warning across target frameworks and a later drift shows again`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-drift-once-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>" "module Consumer\nlet value = 1\n"
            writeV2Policy dir "domain" "warn"
            let policy = Path.Combine(dir, "Axial.Guardrails.toml")
            let project = Path.Combine(dir, "Consumer.fsproj")
            for drift in [ "# drift\n"; "# more drift\n" ] do
                File.AppendAllText(policy, drift)
                let result = runBuildWithArgs [ "-p:AxialGuardrailsMode=Fast" ] project None
                Assert.True(result.ExitCode = 0, result.Output)
                // The build summary repeats each warning once and counts it: the only warning is the one drift line.
                Assert.Contains("Policy changed since the last review:", result.Output)
                Assert.True(result.Output.Contains " 1 Warning(s)", result.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``a corrupt policy cache cannot hide policy drift`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-policy-cache-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            writeV2Policy dir "host" "deny"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let initial = runBuild project None
            Assert.True(initial.ExitCode = 0, initial.Output)

            let stamp = Directory.GetFiles(dir, "axial-guardrails-policy.*.stamp", SearchOption.AllDirectories) |> Array.exactlyOne
            File.WriteAllText(stamp, "corrupt cache")
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddDays(1.0))
            File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "# drift\n")
            let drift = runBuild project None
            Assert.True(drift.ExitCode = 0, drift.Output)
            Assert.Contains("Policy changed since the last review:", drift.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``future dated stamp cannot hide policy or analyzer config changes`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-content-cache-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            writeV2Policy dir "domain" "allow"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let build () = runBuild project None
            assertAnalysisRan true (build ())
            let stamp = Directory.GetFiles(dir, "axial-guardrails.net10.0.stamp", SearchOption.AllDirectories) |> Array.exactlyOne
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddDays(1.0))

            let policy = Path.Combine(dir, "Axial.Guardrails.toml")
            File.WriteAllText(policy, File.ReadAllText(policy).Replace("\"effects.ambient\" = \"allow\"", "\"effects.ambient\" = \"deny\""))
            writeFixtureLock dir
            let denied = build ()
            Assert.NotEqual(0, denied.ExitCode)
            Assert.Contains("error AXG001", denied.Output)

            File.WriteAllText(policy, File.ReadAllText(policy).Replace("\"effects.ambient\" = \"deny\"", "\"effects.ambient\" = \"allow\""))
            writeFixtureLock dir
            Assert.Equal(0, (build ()).ExitCode)
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddDays(1.0))
            File.WriteAllText(Path.Combine(dir, ".editorconfig"), "root = true\n[*.fs]\ndotnet_diagnostic.AXG001.severity = error\n")
            writeFixtureLock dir
            assertAnalysisRan true (build ())
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``incremental builds skip unchanged analysis but never skip a new finding`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-incremental-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let build () = runBuild project None

            assertAnalysisRan true (build ())
            assertAnalysisRan false (build ())

            let stamp = Directory.GetFiles(dir, "axial-guardrails.net10.0.stamp", SearchOption.AllDirectories) |> Array.exactlyOne
            File.WriteAllText(stamp, "corrupt cache")
            File.SetLastWriteTimeUtc(stamp, DateTime.UtcNow.AddDays(1.0))
            File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\nlet value = System.DateTimeOffset.UtcNow\n")
            let finding = build ()
            Assert.NotEqual(0, finding.ExitCode)
            Assert.Contains("error AXG001", finding.Output)
            Assert.Contains("Running Axial.Guardrails analysis", finding.Output)
        finally
            TestDirectory.delete dir
