namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// What invalidates a cached analysis, and builds of several projects.
module PackageCacheTests =
    [<Fact>]
    let ``projects under one policy root share one listing and one policy check per build`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-shared-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            let names = [ "First"; "Second" ]
            for name in names do
                let projectDir = Path.Combine(dir, name)
                Directory.CreateDirectory projectDir |> ignore
                writeConsumerProject projectDir "<TargetFramework>net10.0</TargetFramework>" $"module {name}\nlet value = 1\n"
                File.Move(Path.Combine(projectDir, "Consumer.fsproj"), Path.Combine(projectDir, name + ".fsproj"))
            let solution = Path.Combine(dir, "Shared.slnx")
            File.WriteAllText(solution, "<Solution>\n" + String.concat "" [ for name in names -> $"  <Project Path=\"{name}/{name}.fsproj\" />\n" ] + "</Solution>\n")
            writeV2Policy dir "domain" "warn"
            // Detailed verbosity shows the task's low-importance reuse messages and MSBuild's skipped targets.
            let build () =
                let result = runBuildWithArgs [ "-v:detailed" ] solution None
                Assert.True(result.ExitCode = 0, result.Output)
                result.Output
            let reusedListing = "reusing this build's protected-file list"
            let reusedCheck = "reusing this build's result"
            let skippedCheck = "Skipping target \"AxialGuardrailsCheckPolicy\" because all output files are up-to-date"
            let analysis = "Running Axial.Guardrails analysis"

            let first = build ()
            Assert.Equal(names.Length - 1, occurrences first reusedListing)
            Assert.Equal(names.Length - 1, occurrences first reusedCheck)
            Assert.Equal(names.Length, occurrences first analysis)

            // Unchanged: the listing is still shared, no project runs the policy tool or the analysis.
            let unchanged = build ()
            Assert.Equal(names.Length - 1, occurrences unchanged reusedListing)
            Assert.Equal(names.Length, occurrences unchanged skippedCheck)
            Assert.Equal(0, occurrences unchanged reusedCheck)
            Assert.Equal(0, occurrences unchanged analysis)

            // A policy edit invalidates every project: the tool runs once and the drift warning shows once.
            File.AppendAllText(Path.Combine(dir, "Axial.Guardrails.toml"), "# drift\n")
            let drift = build ()
            Assert.Equal(0, occurrences drift skippedCheck)
            Assert.Equal(names.Length - 1, occurrences drift reusedCheck)
            Assert.Contains("Policy changed since the last review:", drift)
            Assert.Equal(names.Length, occurrences drift analysis)

            // A lock change is a policy input too, even when it clears the drift.
            writeFixtureLock dir
            let relocked = build ()
            Assert.Equal(0, occurrences relocked skippedCheck)
            Assert.DoesNotContain("Policy changed since the last review:", relocked)

            // A protected file added anywhere under the policy root reaches the next build's listing, even when no
            // project imports it (so no project's MSBuildAllProjects changes).
            let unused = Path.Combine(dir, "Second", "Unused.props")
            File.WriteAllText(unused, "<Project />\n")
            let added = build ()
            Assert.Equal(0, occurrences added skippedCheck)
            File.Delete unused
            let removed = build ()
            Assert.Equal(0, occurrences removed skippedCheck)

            // A source edit reruns only the project that owns the source.
            File.WriteAllText(Path.Combine(dir, "Second", "Program.fs"), "module Second\nlet value = System.DateTimeOffset.UtcNow\n")
            let source = build ()
            Assert.Equal(names.Length, occurrences source skippedCheck)
            Assert.Equal(1, occurrences source analysis)
            Assert.Contains("AXG001", source)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``cache keys generated sources compiler properties references and overridden tool inputs`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-cache-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let reference = Path.Combine(dir, "Dependency.dll")
            File.Copy(cliDll (), reference)
            let toolMarker = Path.Combine(dir, "tool.marker")
            File.WriteAllText(toolMarker, "v1")
            let generated = Path.Combine(dir, "obj", "Generated.fs")
            Directory.CreateDirectory(Path.GetDirectoryName generated) |> ignore
            File.WriteAllText(generated, "module Generated\nlet value = \"one\"\n")
            let xml = File.ReadAllText project
            let additions =
                $"""    <Reference Include="CacheDependency"><HintPath>{xmlEscape reference}</HintPath></Reference>
    <_AxialGuardrailsConfiguredToolInput Include="{xmlEscape toolMarker}" />
    <Compile Include="{xmlEscape generated}" />
  </ItemGroup>
  <ItemGroup>"""
            File.WriteAllText(project, xml.Replace("  </ItemGroup>\n  <Import Project=", additions + "\n  </ItemGroup>\n  <Import Project="))

            let build args = runBuildWithArgs args project None
            assertAnalysisRan true (build [])
            assertAnalysisRan false (build [])
            assertAnalysisRan true (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
            let sourceTimestamp = File.GetLastWriteTimeUtc generated
            File.WriteAllText(generated, "module Generated\nlet value = \"two\"\n")
            File.SetLastWriteTimeUtc(generated, sourceTimestamp)
            assertAnalysisRan true (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
            assertAnalysisRan false (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])

            File.SetLastWriteTimeUtc(reference, DateTime.UtcNow.AddSeconds(2.0))
            assertAnalysisRan false (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
            File.Copy(Path.Combine(analyzersPath (), "Axial.Guardrails.Analyzers.dll"), reference, true)
            assertAnalysisRan true (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
            assertAnalysisRan false (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])

            let toolTimestamp = File.GetLastWriteTimeUtc toolMarker
            File.WriteAllText(toolMarker, "v2")
            File.SetLastWriteTimeUtc(toolMarker, toolTimestamp)
            assertAnalysisRan true (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
            assertAnalysisRan false (build [ "-p:DefineConstants=CACHE_KEY_TEST" ])
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``project reference content invalidates analysis without volatile timestamp invalidation`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-project-reference-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            let dependencyDir = Path.Combine(dir, "Dependency")
            let consumerDir = Path.Combine(dir, "Consumer")
            Directory.CreateDirectory dependencyDir |> ignore
            Directory.CreateDirectory consumerDir |> ignore
            File.WriteAllText(
                Path.Combine(dependencyDir, "Dependency.fsproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n  <ItemGroup><Compile Include=\"Dependency.fs\" /></ItemGroup>\n  <!-- Model project outputs whose build rewrites their timestamp despite identical deterministic bytes. -->\n  <Target Name=\"RewriteOutputTimestamp\" AfterTargets=\"Build\"><Touch Files=\"$(TargetPath)\" /></Target>\n</Project>\n")
            let dependencySource = Path.Combine(dependencyDir, "Dependency.fs")
            File.WriteAllText(dependencySource, "namespace Dependency\nmodule Values =\n    let answer () = 1\n")
            writeConsumerProject consumerDir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = Dependency.Values.answer ()\n"
            let consumerProject = Path.Combine(consumerDir, "Consumer.fsproj")
            let xml = File.ReadAllText consumerProject
            let dependencyProject = Path.Combine(dependencyDir, "Dependency.fsproj") |> xmlEscape
            let projectReference =
                $"    <ProjectReference Include=\"{dependencyProject}\" />\n"
            File.WriteAllText(consumerProject, xml.Replace("    <Compile Include=\"Program.fs\" />", "    <Compile Include=\"Program.fs\" />\n" + projectReference))

            let build () = runBuild consumerProject None
            assertAnalysisRan true (build ())
            // Dependency.dll is rewritten by the project-reference build, but identical deterministic bytes keep the cache stable.
            assertAnalysisRan false (build ())

            File.WriteAllText(dependencySource, "namespace Dependency\nmodule Values =\n    let answer () = 1\n    let publicValue = 2\n")
            assertAnalysisRan true (build ())
            assertAnalysisRan false (build ())

            // A body-only edit also changes the implementation assembly hash. Reanalysis is intentionally conservative:
            // inline/member bodies and other implementation metadata can affect F# type checking and analyzer behaviour.
            File.WriteAllText(dependencySource, "namespace Dependency\nmodule Values =\n    let answer () = 2\n    let publicValue = 2\n")
            assertAnalysisRan true (build ())
            assertAnalysisRan false (build ())
        finally
            TestDirectory.delete dir

    [<Theory>]
    [<InlineData("Fast")>]
    [<InlineData("Full")>]
    let ``sources generated under the intermediate output directory are excluded and count as complete coverage`` mode =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-generated-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet value = 1\n"
            let project = Path.Combine(dir, "Consumer.fsproj")
            addGeneratedSource project
            writeV2Policy dir "domain" "deny"
            let report () =
                Directory.GetFiles(dir, "axial-guardrails.net10.0.result.xml", SearchOption.AllDirectories)
                |> Array.exactlyOne
            let attr name (element: System.Xml.Linq.XElement) = element.Attribute(System.Xml.Linq.XName.Get name).Value
            for cached in [ false; true ] do
                let result = runBuildWithArgs [ "-p:AxialGuardrailsMode=" + mode ] project None
                Assert.True((result.ExitCode = 0), result.Output)
                assertAnalysisRan (not cached) result
                Assert.DoesNotContain("AXG001", result.Output)
                Assert.DoesNotContain("AXGINF", result.Output)
                let document = System.Xml.Linq.XDocument.Load(report ())
                Assert.Equal("true", attr "complete" document.Root)
                let entries = document.Root.Elements(System.Xml.Linq.XName.Get "coverage") |> Seq.toList
                // Everything under obj/ is generated: the ambient source and the SDK's AssemblyInfo files.
                let authored, generated = entries |> List.partition (fun entry -> attr "file" entry = Path.Combine(dir, "Program.fs"))
                Assert.Contains(generated, fun entry -> (attr "file" entry).EndsWith("GeneratedAmbient.fs", StringComparison.Ordinal))
                Assert.NotEmpty authored
                Assert.All(generated, fun entry -> Assert.Equal("excluded (generated)", attr "status" entry))
                Assert.All(generated, fun entry -> Assert.Empty(entry.Elements(System.Xml.Linq.XName.Get "finding")))
                Assert.Empty(document.Descendants(System.Xml.Linq.XName.Get "skip"))
                Assert.All(authored, fun entry -> Assert.Contains(attr "status" entry, [ "ran"; "deferred to full" ]))
                if mode = "Full" then Assert.True(Axial.Tool.Coverage.complete (Some "Full") (report ()))
            // The exclusion is by location: the same call in an authored file is still reported.
            File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n")
            let authored = runBuildWithArgs [ "-p:AxialGuardrailsMode=" + mode ] project None
            Assert.Contains("AXG001", authored.Output)
            Assert.DoesNotContain("GeneratedAmbient.fs", authored.Output)
        finally
            TestDirectory.delete dir

    /// Lib is referenced by two projects with different global properties, so one build builds it twice.
    let private writeRepeatedReferenceFixture (dir: string) (libSource: string) =
        let project name (source: string) (references: string) =
            let projectDir = Path.Combine(dir, name)
            Directory.CreateDirectory projectDir |> ignore
            writeConsumerProject projectDir "<TargetFramework>net10.0</TargetFramework>" source
            let path = Path.Combine(projectDir, name + ".fsproj")
            File.Move(Path.Combine(projectDir, "Consumer.fsproj"), path)
            File.WriteAllText(path, File.ReadAllText(path).Replace("    <Compile Include=\"Program.fs\" />", "    <Compile Include=\"Program.fs\" />\n" + references))
        project "Lib" libSource ""
        project "App1" "module App1\nlet value = 1\n" "    <ProjectReference Include=\"../Lib/Lib.fsproj\" />\n"
        project "App2" "module App2\nlet value = 2\n" "    <ProjectReference Include=\"../Lib/Lib.fsproj\" AdditionalProperties=\"AxialRepeatedReference=true\" />\n"
        File.WriteAllText(Path.Combine(dir, "Repeated.slnx"), "<Solution><Project Path=\"App1/App1.fsproj\" /><Project Path=\"App2/App2.fsproj\" /></Solution>")
        writeV2Policy dir "domain" "warn"
        Path.Combine(dir, "Repeated.slnx")

    [<Fact>]
    let ``a project built repeatedly in one build shows each warning once and a cached rebuild still shows it`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-repeated-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            let solution = writeRepeatedReferenceFixture dir "module Lib\nlet now () = System.DateTimeOffset.UtcNow\n"
            for cached in [ false; true ] do
                let result = runBuild solution None
                Assert.True((result.ExitCode = 0), result.Output)
                if cached then Assert.DoesNotContain("Running Axial.Guardrails analysis", result.Output)
                // The build summary repeats each logged warning once and counts it: one logged AXG001 is two lines.
                Assert.True(result.Output.Contains " 1 Warning(s)", result.Output)
                Assert.True((countOccurrences "warning AXG001" result.Output = 2), result.Output)
        finally
            TestDirectory.delete dir

    [<Fact>]
    let ``cached Info findings replay below minimal verbosity while fresh ones stay visible`` () =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-cached-info-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet run () : System.Threading.Tasks.Task<int> = System.Threading.Tasks.Task.FromResult 1\n"
            writeV2Policy dir "domain" "warn"
            let project = Path.Combine(dir, "Consumer.fsproj")
            let fresh = runBuild project None
            assertAnalysisRan true fresh
            Assert.True((countOccurrences "Info AXG014" fresh.Output = 1), fresh.Output)
            let cached = runBuild project None
            assertAnalysisRan false cached
            Assert.DoesNotContain("AXG014", cached.Output)
            let detailed = runBuildWithArgs [ "-v:n" ] project None
            assertAnalysisRan false detailed
            Assert.Contains("Info AXG014", detailed.Output)
        finally
            TestDirectory.delete dir
