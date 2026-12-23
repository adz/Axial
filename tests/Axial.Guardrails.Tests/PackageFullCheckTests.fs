namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open PackageBuild
open Xunit

/// `axial check --full` over every target framework.
module PackageFullCheckTests =
    [<Theory>]
    [<InlineData("complete")>]
    [<InlineData("cached")>]
    [<InlineData("incomplete")>]
    [<InlineData("record")>]
    [<InlineData("finding")>]
    [<InlineData("warning")>]
    [<InlineData("hint")>]
    [<InlineData("baselined")>]
    [<InlineData("missing")>]
    [<InlineData("multiple")>]
    [<InlineData("json")>]
    [<InlineData("review")>]
    [<InlineData("json-review")>]
    [<InlineData("skip")>]
    [<InlineData("chained")>]
    [<InlineData("generated")>]
    [<InlineData("unguarded")>]
    [<InlineData("optedout")>]
    [<InlineData("propsmissing")>]
    let ``slice2 full check covers all TFMs fails closed and never writes policy`` scenario =
        let dir = Path.Combine(Path.GetTempPath(), "axial-full-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            let source = if List.contains scenario ["finding"; "warning"; "hint"; "baselined"] then "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n" else "module Consumer\nlet value = 42\n"
            writeConsumerProject dir "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>" source
            writeV2Policy dir "domain" (if List.contains scenario ["finding"; "baselined"; "generated"] then "deny" else "warn")
            let other = Path.Combine(dir, "Other")
            Directory.CreateDirectory other |> ignore
            writeConsumerProject other "<TargetFramework>net10.0</TargetFramework>" "module Other\nlet value = 1\n"
            // A plain F# project without Axial.Guardrails fails the check unless it explicitly opts out; so does one that
            // uses the package's targets but whose props were not imported.
            let plainProject =
                if scenario = "unguarded" || scenario = "optedout" then
                    let plain = Path.Combine(dir, "Plain")
                    Directory.CreateDirectory plain |> ignore
                    let optOut = if scenario = "optedout" then "<AxialGuardrailsEnabled>false</AxialGuardrailsEnabled>" else ""
                    File.WriteAllText(Path.Combine(plain, "Plain.fsproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>{optOut}</PropertyGroup><ItemGroup><Compile Include="Plain.fs" /></ItemGroup></Project>""")
                    File.WriteAllText(Path.Combine(plain, "Plain.fs"), "module Plain\nlet value = 2\n")
                    "<Folder Name=\"/Plain/\"><Project Path=\"Plain/Plain.fsproj\" /></Folder>"
                elif scenario = "propsmissing" then
                    let plain = Path.Combine(dir, "Plain")
                    Directory.CreateDirectory plain |> ignore
                    writeConsumerProject plain "<TargetFramework>net10.0</TargetFramework>" "module Plain\nlet value = 2\n"
                    let path = Path.Combine(plain, "Consumer.fsproj")
                    File.WriteAllLines(path, File.ReadAllLines path |> Array.filter (fun line -> not (line.Contains "Axial.Guardrails.props")))
                    "<Folder Name=\"/Plain/\"><Project Path=\"Plain/Consumer.fsproj\" /></Folder>"
                else ""
            File.WriteAllText(Path.Combine(dir, "Consumer.slnx"), "<Solution><Project Path=\"Consumer.fsproj\" /><Folder Name=\"/Other/\"><Project Path=\"Other/Consumer.fsproj\" /></Folder>" + plainProject + "</Solution>")
            // Full checks must override the ordinary designated-framework optimization.
            let consumer = Path.Combine(dir, "Consumer.fsproj")
            File.WriteAllText(consumer, (File.ReadAllText consumer).Replace("</Project>", "<PropertyGroup><_AxialGuardrailsDesignatedTargetFramework>net8.0</_AxialGuardrailsDesignatedTargetFramework></PropertyGroup></Project>"))
            if scenario = "incomplete" then
                let path = Path.Combine(dir, "Consumer.fsproj")
                File.WriteAllText(path, (File.ReadAllText path).Replace("</Project>", "<PropertyGroup><_AxialGuardrailsExe>echo incomplete</_AxialGuardrailsExe></PropertyGroup></Project>"))
            if scenario = "record" then
                let path = Path.Combine(dir, "Consumer.fsproj")
                let corrupt = "<Target Name=\"CorruptExportedCoverage\" AfterTargets=\"AxialGuardrailsEffectBoundaryCheck\"><ItemGroup><Export Include=\"$(_AxialGuardrailsFullCheckDirectory)/**/*.xml\" /></ItemGroup><WriteLinesToFile File=\"%(Export.Identity)\" Lines=\"&lt;result mode=&quot;Full&quot; complete=&quot;false&quot; /&gt;\" Overwrite=\"true\" /></Target>"
                File.WriteAllText(path, (File.ReadAllText path).Replace("</Project>", corrupt + "</Project>"))
            if scenario = "hint" then
                let hint = """<Target Name="ExportHint" AfterTargets="AxialGuardrailsEffectBoundaryCheck" Condition="'$(_AxialGuardrailsFullCheckProject)' != ''"><XmlPoke XmlInputPath="$(_AxialGuardrailsFullCheckDirectory)/$(_AxialGuardrailsFullCheckProject)/$(TargetFramework).xml" Query="//finding/@severity" Value="Hint" /></Target>"""
                File.WriteAllText(consumer, (File.ReadAllText consumer).Replace("</Project>", hint + "</Project>"))
            if scenario = "skip" then
                // An AXGINF002 record warns in ordinary builds; the checkpoint must reject it.
                let skip = """<Target Name="ExportSkip" AfterTargets="AxialGuardrailsEffectBoundaryCheck" Condition="'$(_AxialGuardrailsFullCheckProject)' != ''"><PropertyGroup><_Export>$(_AxialGuardrailsFullCheckDirectory)/$(_AxialGuardrailsFullCheckProject)/$(TargetFramework).xml</_Export></PropertyGroup><WriteLinesToFile File="$(_Export)" Lines="$([MSBuild]::Escape($([System.IO.File]::ReadAllText('$(_Export)').Replace('&lt;/result&gt;', '&lt;skip file=&quot;Skipped.fs&quot; reason=&quot;source path is unusable&quot; /&gt;&lt;/result&gt;'))))" Overwrite="true" /></Target>"""
                File.WriteAllText(consumer, (File.ReadAllText consumer).Replace("</Project>", skip + "</Project>"))
            if scenario = "missing" then
                let path = Path.Combine(other, "Consumer.fsproj")
                File.WriteAllText(path, (File.ReadAllText path).Replace("</Project>", "<Target Name=\"AxialGuardrailsEffectBoundaryCheck\" /></Project>"))
            // An ambient call in a generated source under obj/ would be a denied Error if it were analyzed.
            if scenario = "generated" then addGeneratedSource consumer
            if scenario = "multiple" then File.Copy(Path.Combine(dir, "Consumer.slnx"), Path.Combine(dir, "Duplicate.slnx"))
            if scenario = "baselined" then
                File.WriteAllText(Path.Combine(dir, "Program.fs"), "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n")
                // A real baseline entry downgrades the finding; check must preserve that severity.
                let proposal = Path.Combine(dir, "candidates")
                let generated = runBuildWithArgs ["-p:_AxialGuardrailsBaselineProposalDirectory=" + proposal; "-p:_AxialGuardrailsBaselineRuleCode=AXG001"] consumer None
                Assert.True(generated.ExitCode = 0, generated.Output)
                let entries = Directory.GetFiles(proposal, "*.baseline", SearchOption.AllDirectories) |> Array.collect File.ReadAllLines |> Array.distinct
                Assert.NotEmpty entries
                File.AppendAllLines(Path.Combine(dir, "Axial.Guardrails.baseline"), entries)
            for project in [consumer; Path.Combine(other, "Consumer.fsproj")] do
                let capture = """<Target Name="CaptureExport" AfterTargets="AxialGuardrailsEffectBoundaryCheck" Condition="'$(_AxialGuardrailsFullCheckProject)' != ''"><MakeDir Directories="$(MSBuildProjectDirectory)/exported" /><Copy SourceFiles="$(_AxialGuardrailsFullCheckDirectory)/$(_AxialGuardrailsFullCheckProject)/$(TargetFramework).xml" DestinationFiles="$(MSBuildProjectDirectory)/exported/$(TargetFramework).xml" /></Target>"""
                File.WriteAllText(project, (File.ReadAllText project).Replace("</Project>", capture + "</Project>"))
            let git arguments =
                let info = ProcessStartInfo("git")
                info.WorkingDirectory <- dir
                for argument in arguments do info.ArgumentList.Add argument
                let code, _, errors = TestProcess.run 30000 info
                Assert.True((code = 0), errors)
            git ["init"; "-q"]
            git ["config"; "user.email"; "tests@example.invalid"]
            git ["config"; "user.name"; "Test"]
            git ["add"; "."]
            git ["commit"; "-qm"; "fixture"]
            let lockPath = Path.Combine(dir, "Axial.Guardrails.lock")
            let snapshot = Axial.Tool.PolicyLock.inspect dir |> function Ok value -> value | Error error -> failwith error
            File.WriteAllText(lockPath, Axial.Tool.PolicyReview.prepareReviewedLock dir snapshot)
            if scenario = "review" || scenario = "json-review" then File.AppendAllText(Path.Combine(dir, "Program.fs"), "// axial-allow-raw-effect: new boundary\n")
            let baselinePath = Path.Combine(dir, "Axial.Guardrails.baseline")
            let lockBytes = File.ReadAllBytes lockPath
            let baselineBytes = File.ReadAllBytes baselinePath
            let start = ProcessStartInfo(dotnetHost ())
            start.WorkingDirectory <- dir
            start.ArgumentList.Add(policyToolDll ())
            start.ArgumentList.Add "check"
            start.ArgumentList.Add "--full"
            if scenario <> "json" then
                start.ArgumentList.Add "--configuration"
                start.ArgumentList.Add "Release"
            if scenario = "json" || scenario = "json-review" then start.ArgumentList.Add "--json"
            let chainedMarker = Path.Combine(dir, "chained.marker")
            if scenario = "chained" then
                let chained = Path.Combine(dir, "Consumer.After.targets")
                File.WriteAllText(chained, $"""<Project><Target Name="ConsumerAfter" BeforeTargets="Build"><Touch Files="{xmlEscape chainedMarker}" AlwaysCreate="true" /></Target></Project>""")
                start.EnvironmentVariables["CustomAfterMicrosoftCommonTargets"] <- chained
            start.RedirectStandardOutput <- true
            start.RedirectStandardError <- true
            let exitCode, stdout, stderr = TestProcess.run 180000 start
            let output = stdout + stderr
            if List.contains scenario ["complete"; "cached"; "warning"; "hint"; "baselined"; "json"; "chained"; "generated"; "optedout"] then Assert.True((exitCode = 0), output)
            else Assert.NotEqual(0, exitCode)
            if scenario = "incomplete" then Assert.Contains("AXGINF001", output)
            elif scenario = "record" then Assert.Contains("Full analysis coverage is incomplete:", output)
            elif scenario = "finding" then Assert.Contains("AXG001", output)
            elif scenario = "missing" then
                Assert.Contains("Full analysis coverage is incomplete:", output)
                let exported = Directory.GetDirectories(dir, "exported", SearchOption.AllDirectories) |> Array.collect (fun path -> Directory.GetFiles(path, "*.xml"))
                Assert.Equal(2, exported.Length)
            elif scenario = "multiple" then Assert.Contains("exactly one solution", output)
            elif scenario = "unguarded" || scenario = "propsmissing" then
                Assert.Contains("Full analysis did not check 1 F# project(s) in the solution because Axial.Guardrails is not active in them:", output)
                let listed = if scenario = "propsmissing" then "Consumer.fsproj" else "Plain.fsproj"
                Assert.Contains("  " + Path.Combine("Plain", listed), output)
                Assert.Contains("or opt the project out explicitly with <AxialGuardrailsEnabled>false</AxialGuardrailsEnabled>", output)
                Assert.DoesNotContain("Full analysis coverage is incomplete", output)
            elif scenario = "skip" then
                Assert.Contains("Full analysis skipped sources (AXGINF002)", output)
                Assert.Contains("Skipped.fs: source path is unusable", output)
            elif scenario = "review" || scenario = "json-review" then
                Assert.Contains("policy review --check failed:", output)
                if scenario = "json-review" then
                    use json = System.Text.Json.JsonDocument.Parse(stdout)
                    Assert.Equal("error", json.RootElement.GetProperty("status").GetString())
                Assert.Empty(Directory.GetFiles(dir, "*.result.xml", SearchOption.AllDirectories))
            else
                if scenario = "json" then
                    use json = System.Text.Json.JsonDocument.Parse(stdout)
                    Assert.Equal("ok", json.RootElement.GetProperty("status").GetString())
                Assert.Contains("3 project/TFM records", output)
                if scenario = "cached" then
                    let repeatedCode, repeatedOut, repeatedErr = TestProcess.run 180000 start
                    let replay = repeatedOut + repeatedErr
                    Assert.True((repeatedCode = 0), replay)
                    Assert.Contains("3 project/TFM records", replay)
                    Assert.DoesNotContain("Running Axial.Guardrails analysis", replay)
                for projectDirectory, framework in [dir, "net8.0"; dir, "net10.0"; other, "net10.0"] do
                    let release = Path.Combine(projectDirectory, "obj", "Release", framework, "axial-guardrails." + framework + ".result.xml")
                    Assert.True(File.Exists release, release)
                let reports = Directory.GetDirectories(dir, "exported", SearchOption.AllDirectories) |> Array.collect (fun path -> Directory.GetFiles(path, "*.xml"))
                Assert.Equal(3, reports.Length)
                let identities = reports |> Array.map Axial.Tool.Coverage.identity |> Set.ofArray
                Assert.Equal(3, identities.Count)
                for report in reports do Assert.True(Axial.Tool.Coverage.complete (Some "Full") report)
                if scenario = "baselined" then
                    Assert.Contains("severity=\"Warning\"", File.ReadAllText(Path.Combine(dir, "exported", "net10.0.xml")))
                if scenario = "generated" then
                    Assert.DoesNotContain("AXG001", output)
                    for framework in ["net8.0"; "net10.0"] do
                        Assert.Contains("status=\"excluded (generated)\"", File.ReadAllText(Path.Combine(dir, "exported", framework + ".xml")))
                if scenario = "chained" then Assert.True(File.Exists chainedMarker, "consumer CustomAfterMicrosoftCommonTargets was not imported")
                Assert.DoesNotContain("Axial.Guardrails is not active", output)
            Assert.Equal<byte>(lockBytes, File.ReadAllBytes lockPath)
            Assert.Equal<byte>(baselineBytes, File.ReadAllBytes baselinePath)
        finally TestDirectory.delete dir
