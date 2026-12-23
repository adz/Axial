namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// Crashes, interrupted runs and the processes that a build starts.
module PackageFailureTests =
    [<Fact>]
    let ``slice1 cache report corruption reruns and cache hits replay findings with opt in timings`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-slice1-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            writeV2Policy dir "domain" "warn"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let first = runBuild project None
            Assert.True(first.ExitCode = 0, first.Output)
            Assert.Contains("AXG001", first.Output)
            let report = Directory.GetFiles(dir, "axial-guardrails.*.result.xml", SearchOption.AllDirectories) |> Array.exactlyOne
            let document = System.Xml.Linq.XDocument.Load report
            Assert.Equal("true", document.Root.Attribute(System.Xml.Linq.XName.Get "complete").Value)
            Assert.NotEmpty(document.Descendants(System.Xml.Linq.XName.Get "coverage"))
            Assert.Empty(Directory.GetFiles(dir, "axial-guardrails.*.timings.xml", SearchOption.AllDirectories))
            let memo = Directory.GetFiles(dir, "*.digests.xml", SearchOption.AllDirectories) |> Array.exactlyOne
            let memoTime = DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            File.SetLastWriteTimeUtc(memo, memoTime)
            let cached = runBuild project None
            Assert.Equal(memoTime, File.GetLastWriteTimeUtc memo)
            Assert.Equal(0, cached.ExitCode)
            Assert.DoesNotContain("Running Axial.Guardrails analysis", cached.Output)
            Assert.Contains("AXG001", cached.Output)
            File.WriteAllText(report, "<truncated")
            let rerun = runBuildWithArgs [ "-p:AxialGuardrailsTimings=true" ] project None
            Assert.Equal(0, rerun.ExitCode)
            Assert.Contains("Running Axial.Guardrails analysis", rerun.Output)
            let timings = Directory.GetFiles(dir, "axial-guardrails.*.timings.xml", SearchOption.AllDirectories) |> Array.exactlyOne
            let text = File.ReadAllText timings
            for phase in [ "startup"; "project-load"; "fcs-check"; "output"; "fingerprint"; "rule" ] do
                Assert.Contains(phase, text)
        finally TestDirectory.delete dir

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let ``slice1 analyzer exception fails closed with rule file and cause while retaining findings`` recordFailure =
        let dir = Path.Combine(Path.GetTempPath(), "axial-slice1-plugin-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            let plugin = Path.Combine(dir, "plugin")
            Directory.CreateDirectory plugin |> ignore
            let reference name =
                let path = Path.Combine(analyzersPath (), name + ".dll") |> xmlEscape
                $"<Reference Include=\"{name}\"><HintPath>{path}</HintPath></Reference>"
            let references = [ "Axial.Guardrails.Analyzers"; "FSharp.Analyzers.SDK"; "FSharp.Compiler.Service" ] |> List.map reference |> String.concat ""
            File.WriteAllText(Path.Combine(plugin, "Plugin.fsproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Plugin.Analyzers</AssemblyName></PropertyGroup><ItemGroup><Compile Include=\"Plugin.fs\" />{references}</ItemGroup></Project>")
            File.WriteAllText(Path.Combine(plugin, "Plugin.fs"), """module Plugin
open FSharp.Analyzers.SDK
[<CliAnalyzer("InjectedFailure", "Test failure", "https://example.com")>]
let analyzer: Analyzer<CliContext> = Axial.Guardrails.Execution.track "InjectedFailure" (fun _ -> async { return failwith ("injected rule failure" + string (char 1)) })
[<CliAnalyzer("InjectedFinding", "Test finding", "https://example.com")>]
let finding: Analyzer<CliContext> = Axial.Guardrails.Execution.track "InjectedFinding" (fun _ -> async {
    return [{ Type = "test"; Code = "TEST001"; Severity = Severity.Warning
              Message = "retained finding" + string (char 1) + " emoji: 😀"
              Range = FSharp.Compiler.Text.Range.range0; Fixes = [] }] })
            """)
            if recordFailure then
                let file = Path.Combine(plugin, "Plugin.fs")
                let text = File.ReadAllText file
                // The rule's own record cannot be serialized (U+0001 in an analyzer-supplied element), so only its
                // publication fails; the shared run directory and the other rules' records are untouched.
                let injected = "let analyzer: Analyzer<CliContext> = Axial.Guardrails.Execution.track \"InjectedFailure\" (fun _ -> async { return failwith (\"injected rule failure\" + string (char 1)) })"
                let unrecordable = "let analyzer: Analyzer<CliContext> = Axial.Guardrails.Execution.trackWith (fun _ -> [ System.Xml.Linq.XElement(System.Xml.Linq.XName.Get \"unrecordable\", \"bad\" + string (char 1)) ]) \"InjectedFailure\" (fun _ -> async { return [] })"
                Assert.Contains(injected, text)
                File.WriteAllText(file, text.Replace(injected, unrecordable))
            let compiled = runBuild (Path.Combine(plugin, "Plugin.fsproj")) None
            Assert.True(compiled.ExitCode = 0, compiled.Output)
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework><TreatWarningsAsErrors>true</TreatWarningsAsErrors>" "module Consumer\nlet value = 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let xml = System.Xml.Linq.XDocument.Load project
            let path = xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsAnalyzersPath") |> Seq.exactlyOne
            path.Value <- Path.Combine(plugin, "bin", configuration (), "net10.0")
            xml.Save project
            let result = runBuild project None
            Assert.True(result.ExitCode <> 0, result.Output)
            Assert.True(result.Output.Contains("error AXGINF001"), result.Output)
            Assert.DoesNotContain("warning AXGINF001", result.Output)
            if recordFailure then
                Assert.True(result.Output.Contains "InjectedFailure could not record", result.Output)
                Assert.Contains("Program.fs", result.Output)
                Assert.Contains("invalid character", result.Output)
                Assert.Contains("retained finding", result.Output)
                Assert.Empty(Directory.GetFiles(dir, "axial-guardrails.net10.0.stamp", SearchOption.AllDirectories))
                let report = Directory.GetFiles(dir, "axial-guardrails.*.result.xml", SearchOption.AllDirectories) |> Array.exactlyOne
                let document = System.Xml.Linq.XDocument.Load report
                Assert.Equal("false", document.Root.Attribute(System.Xml.Linq.XName.Get "complete").Value)
                let coverage = document.Root.Elements(System.Xml.Linq.XName.Get "coverage") |> Seq.toArray
                let attr (name: string) (entry: System.Xml.Linq.XElement) = match entry.Attribute(System.Xml.Linq.XName.Get name) with null -> "" | value -> value.Value
                let program (entry: System.Xml.Linq.XElement) = (attr "file" entry).EndsWith("Program.fs")
                // Only the injected rule's own record is missing; every other rule's record was published.
                Assert.DoesNotContain(coverage, fun entry -> attr "rule" entry = "InjectedFailure" && program entry)
                Assert.DoesNotContain(coverage, fun entry -> attr "status" entry = "skipped")
                let retained = coverage |> Array.filter (fun entry -> attr "rule" entry = "InjectedFinding" && program entry) |> Array.exactlyOne
                Assert.Equal("ran", attr "status" retained)
                Assert.Contains("retained finding", retained.ToString())
                Assert.Contains(coverage, fun entry -> attr "rule" entry = "EffectBoundary" && program entry && attr "status" entry = "ran")
                Assert.Empty(Directory.GetDirectories(dir, "*.run", SearchOption.AllDirectories))
            else
                Assert.Contains("retained finding", result.Output)
                Assert.Contains("InjectedFailure skipped", result.Output)
                Assert.Contains("Program.fs", result.Output)
                Assert.Contains("injected rule failure", result.Output)
                Assert.Empty(Directory.GetFiles(dir, "axial-guardrails.net10.0.stamp", SearchOption.AllDirectories))
                let report = Directory.GetFiles(dir, "axial-guardrails.*.result.xml", SearchOption.AllDirectories) |> Array.exactlyOne
                let text = File.ReadAllText report
                Assert.Contains("complete=\"false\"", text)
                Assert.Contains("retained finding", text)
                Assert.Contains("😀", text)
                Assert.Contains("injected rule failure", text)
                Assert.Contains("rule=\"EffectBoundary\"", text)
                Assert.Contains("status=\"ran\"", text)
        finally TestDirectory.delete dir

    [<Fact>]
    let ``slice1 process crash fails closed once under warnings as errors without stamping`` () =
        if not (OperatingSystem.IsWindows()) then
            let dir = Path.Combine(Path.GetTempPath(), "axial-slice1-crash-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory dir |> ignore
            try
                writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework><TreatWarningsAsErrors>true</TreatWarningsAsErrors>" "module Consumer\nlet value = 1\n"
                let project = Path.Combine(dir, "Consumer.fsproj")
                let xml = System.Xml.Linq.XDocument.Load project
                let command = xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsExe") |> Seq.exactlyOne
                command.Value <- "sh -c 'exit 17' --"
                xml.Save project
                let result = runBuildWithArgs [ "-warnaserror" ] project None
                Assert.True(result.ExitCode <> 0, result.Output)
                Assert.Contains("error AXGINF001", result.Output)
                let diagnostics = result.Output.Split('\n') |> Array.takeWhile (fun line -> not (line.StartsWith("Build "))) |> Array.filter (fun line -> line.Contains("AXGINF001"))
                Assert.True(diagnostics.Length = 1, result.Output)
                Assert.Contains("exit code 17", result.Output)
                Assert.Empty(Directory.GetFiles(dir, "axial-guardrails.net10.0.stamp", SearchOption.AllDirectories))
                let report = Directory.GetFiles(dir, "axial-guardrails.*.result.xml", SearchOption.AllDirectories) |> Array.exactlyOne
                Assert.Contains("complete=\"false\"", File.ReadAllText report)
            finally TestDirectory.delete dir

    [<Fact>]
    let ``slice1 signature files reach complete coverage and reuse the cache`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-signature-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            File.WriteAllText(Path.Combine(dir, "Program.fsi"), "module Consumer\nval value: int\n")
            File.WriteAllText(project, (File.ReadAllText project).Replace("<Compile Include=\"Program.fs\" />", "<Compile Include=\"Program.fsi\" /><Compile Include=\"Program.fs\" />"))
            let first = runBuild project None
            Assert.True(first.ExitCode = 0, first.Output)
            let report = Directory.GetFiles(dir, "*.result.xml", SearchOption.AllDirectories) |> Array.exactlyOne
            Assert.Contains("complete=\"true\"", File.ReadAllText report)
            let second = runBuild project None
            Assert.True(second.ExitCode = 0, second.Output)
            Assert.DoesNotContain("Running Axial.Guardrails analysis", second.Output)
        finally TestDirectory.delete dir

    [<Fact>]
    let ``slice1 cached error findings still fail the build`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-error-cache-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumer dir
            writeV2Policy dir "domain" "deny"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let first = runBuild project None
            Assert.True(first.ExitCode <> 0, first.Output)
            Assert.Contains("error AXG001", first.Output)
            let second = runBuild project None
            Assert.DoesNotContain("Running Axial.Guardrails analysis", second.Output)
            Assert.True(second.ExitCode <> 0, second.Output)
            Assert.Contains("error AXG001", second.Output)
        finally TestDirectory.delete dir

    [<Fact>]
    let ``the policy tool references no analyzer or compiler service, so its packages stay lean`` () =
        // The raw-Task trend is read from build results; the tool never parses F# itself.
        let references = typeof<Axial.Tool.PolicyLock.Snapshot>.Assembly.GetReferencedAssemblies() |> Array.map _.Name
        Assert.DoesNotContain("FSharp.Compiler.Service", references)
        Assert.DoesNotContain("FSharp.Analyzers.SDK", references)
        Assert.DoesNotContain("Axial.Guardrails.Analyzers", references)

    [<Fact>]
    let ``slice1 every CLI entry point is tracked and included in the coverage contract`` () =
        let root = Path.Combine(repoRoot (), "src", "Axial.Guardrails")
        let matches pattern text =
            System.Text.RegularExpressions.Regex.Matches(text, pattern)
            |> Seq.cast<System.Text.RegularExpressions.Match>
            |> Seq.map (fun m -> m.Groups[1].Value)
            |> Seq.toList
        let mutable entries = []
        let mutable tracked = []
        for file in Directory.GetFiles(root, "*.fs") do
            let text = File.ReadAllText file
            entries <- entries @ matches "CliAnalyzer\\(\"([^\"]+)\"" text
            tracked <- tracked @ matches "Execution.track(?:With \\w+)? \"([^\"]+)\"" text
            // Check each entry's body, not merely the aggregate set.
            for block in System.Text.RegularExpressions.Regex.Split(text, "\\[<CliAnalyzer") |> Array.skip 1 do
                let name = matches "^\\(\"([^\"]+)\"" block |> List.exactlyOne
                Assert.Matches($"Execution.track(?:With \\w+)? \"{name}\"", block)
        let xml = System.Xml.Linq.XDocument.Load(Path.Combine(root, "build", "Axial.Guardrails.targets"))
        let rules = (xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsRules") |> Seq.exactlyOne).Value.Split(';') |> Array.toList
        Assert.NotEmpty entries
        Assert.Equal<string list>(List.sort entries, List.sort tracked)
        Assert.Equal<string list>(List.sort entries, List.sort rules)

    [<Fact>]
    let ``slice1 Windows shell arguments preserve nested command quotes`` () =
        let assembly = System.Reflection.Assembly.LoadFrom(Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Guardrails.Build", configuration (), "Axial.Guardrails.Build.dll"))
        let task = assembly.GetType("AxialGuardrailsTask")
        let factory = task.GetMethod("CreateStartInfo")
        Assert.NotNull factory
        let command = "dotnet \"C:\\Program Files\\tool.dll\" --project \"C:\\my & app\\App.fsproj\""
        let start = factory.Invoke(null, [| box command; box true |]) :?> ProcessStartInfo
        Assert.Equal("cmd.exe", start.FileName)
        Assert.Equal("/d /s /c \"" + command + "\"", start.Arguments)
        Assert.Empty start.ArgumentList

    [<Fact>]
    let ``fix2 Unix shell overrides retain expansion quoting and backslashes`` () =
        if not (OperatingSystem.IsWindows()) then
            let assembly = System.Reflection.Assembly.LoadFrom(Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Guardrails.Build", configuration (), "Axial.Guardrails.Build.dll"))
            let factory = assembly.GetType("AxialGuardrailsTask").GetMethod("CreateStartInfo")
            let command = "printf '%s|%s|%s' \"$AXIAL_QUOTE_TEST\" \"$(printf substitution)\" 'a\\b'; printf '|tail'"
            let start = factory.Invoke(null, [| box command; box false |]) :?> ProcessStartInfo
            start.EnvironmentVariables["AXIAL_QUOTE_TEST"] <- "expanded value"
            let exitCode, output, _ = TestProcess.run 30000 start
            Assert.Equal(0, exitCode)
            Assert.Equal("expanded value|substitution|a\\b|tail", output)

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let ``fix2 cleanup failures are diagnostic only`` unauthorized =
        let assembly = System.Reflection.Assembly.LoadFrom(Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Guardrails.Build", configuration (), "Axial.Guardrails.Build.dll"))
        let cleanup = assembly.GetType("AxialGuardrailsTask").GetMethod("CleanupRunDirectory", System.Reflection.BindingFlags.Static ||| System.Reflection.BindingFlags.NonPublic)
        Assert.NotNull cleanup
        let messages = ResizeArray<string>()
        let remove = Action<string>(fun _ -> if unauthorized then raise (UnauthorizedAccessException("denied")) else raise (IOException("locked")))
        cleanup.Invoke(null, [| box "run"; box remove; box (Action<string>(messages.Add)) |]) |> ignore
        Assert.Single messages |> ignore
        Assert.Contains((if unauthorized then "denied" else "locked"), messages[0])

    [<Fact>]
    let ``fix2 record failure cause reaches the single infrastructure error`` () =
        if not (OperatingSystem.IsWindows()) then
            let dir = Path.Combine(Path.GetTempPath(), "axial-record-failure-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory dir |> ignore
            try
                writeConsumer dir
                let project = Path.Combine(dir, "Consumer.fsproj")
                let xml = System.Xml.Linq.XDocument.Load project
                (xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsExe") |> Seq.exactlyOne).Value <- "printf '%s\\n' 'Axial.Guardrails infrastructure: InjectedRule could not record Program.fs: injected recording failure'"
                xml.Save project
                let result = runBuild project None
                Assert.NotEqual(0, result.ExitCode)
                Assert.Contains("injected recording failure", result.Output)
                Assert.DoesNotContain("warning AXGINF001", result.Output)
            finally TestDirectory.delete dir

    [<Fact>]
    let ``policy tool child receives LatestMajor despite inherited Major`` () =
        if not (OperatingSystem.IsWindows()) then
            let dir = Path.Combine(Path.GetTempPath(), "axial-policy-runtime-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory dir |> ignore
            try
                writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
                writeV2Policy dir "domain" "warn"
                let script = Path.Combine(dir, "policy.sh")
                File.WriteAllText(script, "printf '%s' \"$DOTNET_ROLL_FORWARD\" > policy-runtime.txt\necho 'Axial policy check passed.'\n")
                let project = Path.Combine(dir, "Consumer.fsproj")
                let result = runBuildWithEnvironment [ "DOTNET_ROLL_FORWARD", "Major" ] [ "-p:AxialGuardrailsMode=Fast"; $"-p:_AxialGuardrailsPolicyExe=sh {script}" ] project None
                Assert.True(result.ExitCode = 0, result.Output)
                Assert.Equal("LatestMajor", File.ReadAllText(Path.Combine(dir, "policy-runtime.txt")))
            finally TestDirectory.delete dir

    [<Fact>]
    let ``analyzer child receives LatestMajor despite inherited Major`` () =
        if not (OperatingSystem.IsWindows()) then
            let dir = Path.Combine(Path.GetTempPath(), "axial-runtime-policy-" + Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory dir |> ignore
            try
                writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
                let script = Path.Combine(dir, "runtime.sh")
                File.WriteAllText(script, "printf '%s' \"$DOTNET_ROLL_FORWARD\" > runtime.txt\n")
                let project = Path.Combine(dir, "Consumer.fsproj")
                let xml = System.Xml.Linq.XDocument.Load project
                let command = xml.Descendants(System.Xml.Linq.XName.Get "_AxialGuardrailsExe") |> Seq.exactlyOne
                command.Value <- $"sh \"{script}\""
                xml.Save project
                let result = runBuildWithEnvironment [ "DOTNET_ROLL_FORWARD", "Major" ] [] project None
                Assert.True(result.ExitCode <> 0, result.Output)
                Assert.Contains("error AXGINF001", result.Output)
                Assert.Equal("LatestMajor", File.ReadAllText(Path.Combine(dir, "runtime.txt")))
            finally TestDirectory.delete dir

    [<Fact>]
    let ``measurement project explicitly disables guardrails and consumer emits no AXG diagnostics`` () =
        let project = System.Xml.Linq.XDocument.Load(Path.Combine(repoRoot (), "benchmarks", "Axial.Benchmarks", "Axial.Benchmarks.fsproj"))
        let setting = project.Descendants(System.Xml.Linq.XName.Get "AxialGuardrailsEnabled") |> Seq.tryHead
        Assert.True(setting.IsSome, "Measurement projects must explicitly disable guardrails")
        let value = setting.Value.Value
        Assert.Equal("false", value)
        let result =
            buildConsumerInTemp (fun dir ->
                writeConsumerProject dir
                    ($"<TargetFramework>net10.0</TargetFramework><AxialGuardrailsEnabled>{value}</AxialGuardrailsEnabled>")
                    "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\nlet run () = System.Threading.Tasks.Task.Delay(1).Wait()\n")
        Assert.True(result.ExitCode = 0, result.Output)
        Assert.DoesNotContain("AXG", result.Output)
