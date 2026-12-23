namespace Axial.Tests

open System
open System.Diagnostics
open System.IO
open Xunit

module SignalTests =
    let private exampleDll () =
        let configuration = if AppContext.BaseDirectory.Contains "/release/" then "release" else "debug"
        let name = "Axial.Hosting.DotNet.Example"
        let path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../..", name, configuration, name + ".dll"))
        Assert.True(File.Exists path, $"Example missing: {path}")
        path

    /// Starts the standalone example, sends it one signal while it works, and returns its exit code and later output.
    let private stopWith (signal: string) =
        let start = ProcessStartInfo("dotnet", RedirectStandardOutput = true, UseShellExecute = false)
        start.ArgumentList.Add(exampleDll ())
        start.ArgumentList.Add "30"
        use child = Process.Start start

        try
            let working = child.StandardOutput.ReadLineAsync()
            Assert.True(working.Wait 20000, "The example never started its work")
            use kill = Process.Start("kill", [ signal; string child.Id ])
            kill.WaitForExit()
            let rest = child.StandardOutput.ReadToEndAsync()
            Assert.True(child.WaitForExit 20000, "The example did not stop")
            child.ExitCode, rest.Result.Trim()
        finally
            if not child.HasExited then child.Kill(entireProcessTree = true)

    [<Theory>]
    [<InlineData("-INT", 130)>]
    [<InlineData("-TERM", 143)>]
    let ``a standalone program cleans up when it is told to stop`` (signal: string, expected: int) =
        if OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() then
            Assert.Equal((expected, "Root-scope cleanup finished."), stopWith signal)
