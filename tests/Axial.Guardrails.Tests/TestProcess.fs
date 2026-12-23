namespace Axial.Guardrails.Tests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading

/// Bounded child-process collection for tests. A started process may leave a descendant (a reused MSBuild node, a
/// backgrounded shell job) holding the inherited stdout/stderr pipes after it exits; reading to end-of-file then
/// never finishes and a CI test step hangs for hours. Every wait here is bounded and a timeout is a failure with output.
module TestProcess =
    /// The other processes that have the child's output open, by command line. Known on Linux only.
    let private holders (child: Process) =
        let pipes (id: string) =
            try
                Directory.GetFiles($"/proc/{id}/fd")
                |> Array.choose (fun file ->
                    match File.ResolveLinkTarget(file, false) with
                    | null -> None
                    | target when target.Name.StartsWith "pipe:" -> Some target.Name
                    | _ -> None)
            with :? IOException | :? UnauthorizedAccessException -> [||]
        if not (OperatingSystem.IsLinux()) then "unknown"
        else
            let descriptor (reader: StreamReader) =
                match reader.BaseStream with
                | :? Pipes.AnonymousPipeClientStream as pipe -> Some(pipe.SafePipeHandle.DangerousGetHandle())
                | _ -> None
            let ours =
                [ child.StandardOutput; child.StandardError ]
                |> List.choose descriptor
                |> List.choose (fun handle ->
                    match File.ResolveLinkTarget($"/proc/self/fd/{handle}", false) with
                    | null -> None
                    | target -> Some target.Name)
            Directory.GetDirectories "/proc"
            |> Array.map Path.GetFileName
            |> Array.filter (fun name -> Char.IsDigit name[0] && name <> string Environment.ProcessId)
            |> Array.filter (fun id -> pipes id |> Array.exists (fun pipe -> List.contains pipe ours))
            |> Array.map (fun id ->
                try File.ReadAllText($"/proc/{id}/cmdline").Replace('\000', ' ') with :? IOException -> id)
            |> function
                | [||] -> "nobody"
                | found -> String.Join("; ", found)

    /// Starts `info` with redirected output and returns (exit code, stdout, stderr). Kills the tree on timeout.
    /// Output is buffered as it arrives, as Axial.Tool's Command.run does, so a failure always carries what was read.
    let run (timeoutMilliseconds: int) (info: ProcessStartInfo) =
        info.UseShellExecute <- false
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        use child = Process.Start info
        // Its own thread for each stream: on a busy machine the thread pool can be blocked for longer than the wait below,
        // and output that nobody has read yet would look like output that is held open.
        let pump (reader: StreamReader) =
            let buffer = StringBuilder()
            let read () =
                try
                    let chars = Array.zeroCreate<char> 4096
                    let mutable count = reader.Read(chars, 0, chars.Length)
                    while count > 0 do
                        lock buffer (fun () -> buffer.Append(chars, 0, count) |> ignore)
                        count <- reader.Read(chars, 0, chars.Length)
                with :? ObjectDisposedException | :? IOException -> ()
            let thread = Thread(read, IsBackground = true)
            thread.Start()
            buffer, thread
        let stdout, readingOut = pump child.StandardOutput
        let stderr, readingErr = pump child.StandardError
        let exited = child.WaitForExit(timeoutMilliseconds)
        if not exited then
            try child.Kill(true) with :? InvalidOperationException -> ()
            child.WaitForExit(10_000) |> ignore
        // After exit, give inherited pipes a bounded grace period instead of waiting for end-of-file forever.
        let grace = Stopwatch.StartNew()
        let ends (thread: Thread) = thread.Join(max 0 (10_000 - int grace.ElapsedMilliseconds))
        let drained = ends readingOut && ends readingErr
        let text (buffer: StringBuilder) = lock buffer (fun () -> buffer.ToString())
        let out, err = text stdout, text stderr
        let command = $"{info.FileName} {String.Join(' ', info.ArgumentList)}"
        if not exited then failwith $"{command} timed out after {timeoutMilliseconds} ms:\n{out}\n{err}"
        if not drained then failwith $"{command} exited but its output stayed open (held by: {holders child}):\n{out}\n{err}"
        child.ExitCode, out, err

module TestDirectory =
    /// Deletes a test directory tree. git writes read-only object files, which Directory.Delete refuses on Windows.
    let delete (path: string) =
        if Directory.Exists path then
            for file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories) do
                File.SetAttributes(file, FileAttributes.Normal)
            Directory.Delete(path, true)
