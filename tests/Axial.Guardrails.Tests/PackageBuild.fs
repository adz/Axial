namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open Xunit

/// Builds a small project as a consumer of the package would. Shared by the Package*Tests modules, which are separate
/// so that xUnit runs them side by side: each builds many projects, and one after the other took 16 minutes.
module PackageBuild =
    let repoRoot () =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))

    let configuration () =
        if AppContext.BaseDirectory.Contains(string Path.DirectorySeparatorChar + "release" + string Path.DirectorySeparatorChar) then
            "release"
        else
            "debug"

    let analyzersPath () = Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Guardrails", configuration ())

    let nuGetRoot () =
        match Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
        | null
        | "" -> Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")
        | root -> root

    let cliDll () =
        Path.Combine(nuGetRoot (), "fsharp-analyzers", "0.37.2", "tools", "net8.0", "any", "FSharp.Analyzers.Cli.dll")

    let policyToolDll () =
        Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Tool", configuration (), "Axial.Tool.dll")

    let dotnetHost () =
        match Environment.GetEnvironmentVariable "DOTNET_ROOT" with
        | null | "" -> "dotnet"
        | root -> Path.Combine(root, "dotnet")

    let runPolicyTool dir arguments =
        let startInfo = ProcessStartInfo(dotnetHost ())
        startInfo.WorkingDirectory <- dir
        startInfo.ArgumentList.Add(policyToolDll ())
        arguments |> List.iter startInfo.ArgumentList.Add
        startInfo.UseShellExecute <- false
        // Simulate a caller that pins net8 when installed; analyzer launches must override this inherited policy.
        startInfo.EnvironmentVariables["DOTNET_ROLL_FORWARD"] <- "Major"
        let code, stdout, stderr = TestProcess.run 180000 startInfo
        let output = stdout + stderr
        Assert.True((code = 0), output)

    let writeFixtureLock dir =
        // Construct a temporary consumer fixture; never invoke a human approval command.
        match Axial.Tool.PolicyLock.inspect dir with
        | Error error -> failwith error
        | Ok snapshot -> File.WriteAllText(Path.Combine(dir, Axial.Tool.PolicyLock.LockName), Axial.Tool.PolicyLock.serialize snapshot)

    let writeV2Policy dir role level =
        runPolicyTool dir [ "init" ]
        File.WriteAllText(
            Path.Combine(dir, "Axial.Guardrails.toml"),
            $"version = 2\nbaseline = \"Axial.Guardrails.baseline\"\n\n[default]\nrole = \"{role}\"\n\n[roles.domain.rules]\n\"effects.ambient\" = \"{level}\"\n")
        writeFixtureLock dir

    let xmlEscape (value: string) =
        value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;")

    let writeConsumerProject (dir: string) (frameworkProperty: string) (source: string) =
        let fsproj =
            $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    {frameworkProperty}
    <OutputType>Library</OutputType>
    <AxialGuardrailsMode Condition="'$(AxialGuardrailsMode)' == ''">Full</AxialGuardrailsMode>
    <_AxialGuardrailsAnalyzersPath>{xmlEscape (analyzersPath ())}</_AxialGuardrailsAnalyzersPath>
    <_AxialGuardrailsTaskAssembly>{xmlEscape (Path.Combine(repoRoot (), "artifacts", "bin", "Axial.Guardrails.Build", configuration (), "Axial.Guardrails.Build.dll"))}</_AxialGuardrailsTaskAssembly>
    <_AxialGuardrailsExe>dotnet &quot;{xmlEscape (cliDll ())}&quot;</_AxialGuardrailsExe>
    <_AxialGuardrailsBootstrapProject>{xmlEscape (Path.Combine(repoRoot (), "src", "Axial.Guardrails", "Axial.Guardrails.fsproj"))}</_AxialGuardrailsBootstrapProject>
    <_AxialGuardrailsPolicyToolAssembly>{xmlEscape (policyToolDll ())}</_AxialGuardrailsPolicyToolAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.fs" />
    <AxialGuardrail Include="Axial" />
    <_AxialGuardrailsConfiguredToolInput Include="{xmlEscape (cliDll ())}" />
  </ItemGroup>
  <Import Project="{xmlEscape (Path.Combine(repoRoot (), "src", "Axial.Guardrails", "build", "Axial.Guardrails.props"))}" />
  <Import Project="{xmlEscape (Path.Combine(repoRoot (), "src", "Axial.Guardrails", "build", "Axial.Guardrails.targets"))}" />
</Project>
"""
        File.WriteAllText(Path.Combine(dir, "Consumer.fsproj"), fsproj)
        File.WriteAllText(Path.Combine(dir, "Program.fs"), source)

    let writeConsumer (dir: string) =
        writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" "module Consumer\nlet now () = System.DateTimeOffset.UtcNow\n"

    type BuildResult = { ExitCode: int; Output: string }

    let runBuildWithEnvironment (environment: (string * string) list) (extraArguments: string list) (project: string) (framework: string option) =
        let startInfo = ProcessStartInfo(dotnetHost ())
        startInfo.ArgumentList.Add "build"
        startInfo.ArgumentList.Add project
        startInfo.ArgumentList.Add "-c"
        startInfo.ArgumentList.Add (configuration ())
        startInfo.ArgumentList.Add "-v"
        startInfo.ArgumentList.Add "minimal"
        startInfo.ArgumentList.Add "--nologo"
        startInfo.ArgumentList.Add "-nodeReuse:false"
        startInfo.ArgumentList.Add "-m:1"
        extraArguments |> List.iter startInfo.ArgumentList.Add
        match framework with
        | Some value ->
            startInfo.ArgumentList.Add "-f"
            startInfo.ArgumentList.Add value
        | None -> ()
        startInfo.UseShellExecute <- false
        startInfo.RedirectStandardOutput <- true
        startInfo.RedirectStandardError <- true
        startInfo.EnvironmentVariables["MSBUILDDISABLENODEREUSE"] <- "1"
        for key, value in environment do startInfo.EnvironmentVariables[key] <- value
        let code, stdout, stderr = TestProcess.run 90000 startInfo
        { ExitCode = code; Output = stdout + "\n" + stderr }

    let runBuildWithArgs (extraArguments: string list) (project: string) (framework: string option) =
        runBuildWithEnvironment [] extraArguments project framework

    let runBuild project framework =
        runBuildWithArgs [] project framework

    let buildConsumerInTemp write =
        let dir = Path.Combine(Path.GetTempPath(), "axial-guardrails-consumer-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            write dir
            runBuild (Path.Combine(dir, "Consumer.fsproj")) None
        finally
            TestDirectory.delete dir

    /// A target that writes an F# source into the intermediate output directory and compiles it, as xunit.v3 does
    /// with `XunitAutoGeneratedEntryPoint.fs`. The consumer cannot edit it, so it must never produce a finding.
    let generatedSourceTarget =
        """<Target Name="GenerateAmbientSource" BeforeTargets="CoreCompile"><PropertyGroup><_GeneratedAmbient>$(IntermediateOutputPath)GeneratedAmbient.fs</_GeneratedAmbient></PropertyGroup><WriteLinesToFile File="$(_GeneratedAmbient)" Lines="module GeneratedAmbient;let now () = System.DateTimeOffset.UtcNow" Overwrite="true" WriteOnlyWhenDifferent="true" /><ItemGroup><Compile Include="$(_GeneratedAmbient)" /></ItemGroup></Target>"""

    let addGeneratedSource (project: string) =
        File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>", generatedSourceTarget + "</Project>"))

    let countOccurrences (needle: string) (text: string) =
        let mutable count = 0
        let mutable index = text.IndexOf(needle, StringComparison.Ordinal)
        while index >= 0 do
            count <- count + 1
            index <- text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal)
        count

    let withConsumerProject source build =
        let dir = Path.Combine(Path.GetTempPath(), "axial-severity-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory dir |> ignore
        try
            writeConsumerProject dir "<TargetFramework>net10.0</TargetFramework>" source
            build dir (Path.Combine(dir, "Consumer.fsproj"))
        finally TestDirectory.delete dir

    let countSeverityError (text: string) =
        text.Split('\n')
        |> Array.map (fun line -> line.Trim())
        |> Array.filter (fun line -> line.Contains("error AXIALGR001"))
        |> Array.distinct
        |> Array.length

    let assertAnalysisRan expected (result: BuildResult) =
        Assert.Equal(0, result.ExitCode)
        if expected then Assert.Contains("Running Axial.Guardrails analysis", result.Output)
        else Assert.DoesNotContain("Running Axial.Guardrails analysis", result.Output)

    let occurrences (text: string) (fragment: string) =
        let rec count (start: int) total =
            match text.IndexOf(fragment, start, StringComparison.Ordinal) with
            | -1 -> total
            | index -> count (index + fragment.Length) (total + 1)
        count 0 0
