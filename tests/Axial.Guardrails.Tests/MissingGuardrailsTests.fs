namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open Xunit

/// What a project that references Axial is told when it does not reference Axial.Guardrails.
module MissingGuardrailsTests =
    let private build (properties: string) =
        let root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."))
        let targets = Path.Combine(root, "src", "Axial", "buildTransitive", "Axial.targets")
        let dir = Directory.CreateTempSubdirectory "axial-missing-guardrails-"

        try
            File.WriteAllText(Path.Combine(dir.FullName, "Program.fs"), "module Consumer\nlet one = 1\n")
            let project = Path.Combine(dir.FullName, "Consumer.fsproj")
            File.WriteAllText(
                project,
                $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework><TreatWarningsAsErrors>true</TreatWarningsAsErrors>{properties}</PropertyGroup>
  <ItemGroup><Compile Include="Program.fs" /></ItemGroup>
  <Import Project="{targets}" />
</Project>"""
            )
            let start = ProcessStartInfo("dotnet", UseShellExecute = false)
            for argument in [ "build"; project; "--nologo"; "-nodeReuse:false"; "-m:1" ] do start.ArgumentList.Add argument
            let code, output, errors = TestProcess.run 90000 start
            code, output + errors
        finally
            TestDirectory.delete dir.FullName

    [<Fact>]
    let ``a project without the guardrails is told so, and still builds`` () =
        let code, output = build ""
        Assert.True((code = 0), output)
        Assert.Contains("warning AXIALGR002", output)

    [<Theory; InlineData "true"; InlineData "false">]
    let ``a project that has the guardrails, or turned them off, is told nothing`` enabled =
        let code, output = build $"<AxialGuardrailsEnabled>{enabled}</AxialGuardrailsEnabled>"
        Assert.True((code = 0), output)
        Assert.DoesNotContain("AXIALGR002", output)
