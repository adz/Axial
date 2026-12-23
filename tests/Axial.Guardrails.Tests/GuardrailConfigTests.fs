namespace Axial.Guardrails.Tests

open FSharp.Analyzers.SDK
open FSharp.Analyzers.SDK.Testing
open Axial.Guardrails
open Axial.Guardrails.EffectCatalog
open Swensen.Unquote
open Xunit

module GuardrailConfigTests =
    let private findings (source: string) =
        task {
            let prelude =
                "module M\n"
                + "type FlowBuilder() =\n"
                + "    member _.Return x = x\n"
                + "    member _.Zero() = ()\n"
                + "    member _.Delay f = f ()\n"
                + "let flow = FlowBuilder()\n"

            let! ctx = AnalyzerTestContext.create (prelude + source)
            let! messages = EffectBoundaryAnalyzer.effectBoundaryAnalyzer ctx |> Async.StartAsTask
            return messages |> List.map (fun message -> message.Range.StartLine - 6) |> List.sort
        }

    [<Fact>]
    let ``severityCap Fast turns Error findings into warnings and rejects unknown caps`` () =
        let capped = GuardrailConfig.parse [ "setting\tseverityCap\tFast" ]
        test <@ capped.FastSeverityCap && not (GuardrailConfig.parse []).FastSeverityCap @>
        let message severity =
            { Type = "t"; Message = "m"; Code = "AXG001"; Severity = severity; Range = FSharp.Compiler.Text.Range.range0; Fixes = [] }
        test <@ GuardrailConfig.capSeverity capped [ message Severity.Error; message Severity.Info ] |> List.map _.Severity = [ Severity.Warning; Severity.Info ] @>
        test <@ GuardrailConfig.capSeverity GuardrailConfig.defaults [ message Severity.Error ] |> List.map _.Severity = [ Severity.Error ] @>
        raises<System.ArgumentException> <@ GuardrailConfig.parse [ "setting\tseverityCap\tfast" ] @>

    [<Fact>]
    let ``parse reads enabled guardrails, severities, and contributed rules`` () =
        let config =
            GuardrailConfig.parse
                [ "guardrail\tAxial\terror"
                  "guardrail\tAxial.HttpClient\twarning"
                  "setting\tnativeAot\ttrue"
                  "rule\tacme.clock\tAcme\tmember:Acme.Clock::Now,Today\tinsideFlow\treads the Acme clock\tAcme.IClock" ]

        test <@ config.EnabledGuardrails = set [ "Axial"; "Axial.HttpClient" ] @>
        test <@ config.NativeAot @>
        test <@ config.Rules |> List.forall (fun rule -> rule.Guardrail = "Axial" || rule.Guardrail = "Axial.HttpClient") @>
        test <@ config.Rules |> List.exists (fun rule -> rule.Id = "http.new-client") @>
        test <@ not (config.Rules |> List.exists (fun rule -> rule.Guardrail = "Axial.Console")) @>

        let contributed = config.AllRules |> List.find (fun rule -> rule.Id = "acme.clock")
        test <@ contributed.Match = MembersOf("Acme.Clock", [ "Now"; "Today" ]) && contributed.Scope = InsideFlow && contributed.Capability = None @>

    [<Theory>]
    [<InlineData("test", "domain", "", false)>]
    [<InlineData("domain", "test", "", true)>]
    [<InlineData("test", "test", "all", true)>]
    [<InlineData("test", "test", "invalid", false)>]
    let ``analyzer gate uses project role not file overrides and retains test diagnostics`` projectRole fileRole inTests expectsFull =
        task {
            let! ctx = AnalyzerTestContext.create "module M\nlet now () = System.DateTimeOffset.UtcNow\n"
            let root = System.IO.Path.GetDirectoryName ctx.FileName
            System.IO.Directory.CreateDirectory root |> ignore
            System.IO.File.WriteAllText(ctx.FileName, ctx.SourceText.ToString())
            let policyPath = System.IO.Path.Combine(root, "Axial.Guardrails.toml")
            System.IO.File.WriteAllText(policyPath, $"version = 2\n[default]\nrole = \"{projectRole}\"\n[files]\n{fileRole} = [\"{System.IO.Path.GetFileName ctx.FileName}\"]\n")
            try
                let project = System.IO.Path.ChangeExtension(ctx.FileName, ".fsproj")
                let config = GuardrailConfig.parse [
                    "guardrail\tAxial"
                    $"setting\tpolicyRoot\t{root}"
                    $"setting\tpolicyFile\t{policyPath}"
                    $"setting\tprojectPath\t{project}"
                    $"setting\tinTests\t{inTests}" ]
                let diagnostic =
                    { Type = "test"; Message = "finding"; Code = "AXG001"; Severity = Severity.Error
                      Range = EffectBoundaryAnalyzer.rawFindings ctx |> List.head |> snd; Fixes = [] }
                for code in [ "AXG001"; "AXG003"; "AXG004"; "AXG005"; "AXG006"; "AXG007"; "AXG008"; "AXG009"; "AXG010"; "AXG011"; "AXG012"; "AXG013" ] do
                    let message = { diagnostic with Code = code }
                    let actual = GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx [ message ]
                    Assert.Equal(expectsFull || List.contains code [ "AXG001"; "AXG004"; "AXG009"; "AXG013" ], not actual.IsEmpty)
            finally
                TestDirectory.delete root
        }

    [<Fact>]
    let ``parseMatch reads constructor, member, and wildcard forms`` () =
        test <@ parseMatch "ctor:System.Net.Http.HttpClient" = Some(ConstructorOf "System.Net.Http.HttpClient") @>
        test <@ parseMatch "any:System.Console" = Some(AnyMemberOf "System.Console") @>
        test <@ parseMatch "member:System.Guid::NewGuid" = Some(MembersOf("System.Guid", [ "NewGuid" ])) @>
        test <@ parseMatch "nonsense" = None @>

    [<Fact>]
    let ``blocking task waits are flagged inside and outside flow once`` () =
        task {
            let! found =
                findings (
                    "let outside (t: System.Threading.Tasks.Task<int>) = t.GetAwaiter().GetResult()\n"
                    + "let inside (t: System.Threading.Tasks.Task<int>) =\n"
                    + "    flow {\n"
                    + "        return t.GetAwaiter().GetResult() + t.Result\n"
                    + "    }\n")

            test <@ found = [ 1; 4; 4 ] @>
        }

    [<Fact>]
    let ``completed task guards exempt only the guarded value and branch`` () =
        task {
            let! found = findings (
                "let guarded (t: System.Threading.Tasks.Task<int>) = if t.IsCompletedSuccessfully then t.Result else 0\n"
                + "let unguarded (t: System.Threading.Tasks.Task<int>) = t.Result\n"
                + "let different (t: System.Threading.Tasks.Task<int>) (other: System.Threading.Tasks.Task<int>) = if other.IsCompleted then t.Result else 0\n"
                + "let wrongBranch (t: System.Threading.Tasks.Task<int>) = if t.IsCompleted then 0 else t.Result\n"
                + "let valueTask (t: System.Threading.Tasks.ValueTask<int>) = if t.IsCompleted then t.Result else 0\n"
                + "let awaiter (t: System.Threading.Tasks.Task<int>) = if t.IsCompletedSuccessfully then t.GetAwaiter().GetResult() else 0\n"
                + "let matchGuard (t: System.Threading.Tasks.Task<int>) = match 1 with | _ when t.IsCompletedSuccessfully -> t.Result | _ -> 0\n"
                + "let differentGuard (t: System.Threading.Tasks.Task<int>) (other: System.Threading.Tasks.Task<int>) = match 1 with | _ when other.IsCompletedSuccessfully -> t.Result | _ -> 0\n")
            test <@ found = [ 2; 3; 4; 8 ] @>
        }

    [<Fact>]
    let ``continuation parameter result is complete`` () =
        task {
            let! found = findings (
                "let continued (t: System.Threading.Tasks.Task<int>) =\n"
                + "    t.ContinueWith(fun (doneTask: System.Threading.Tasks.Task<int>) -> doneTask.Result)\n")
            test <@ found = [] @>
        }

    [<Fact>]
    let ``outside waits are typed and suppressible`` () =
        task {
            let! found =
                findings (
                    "let a (t: System.Threading.Tasks.Task<int>) = t.Result\n"
                    + "let b (t: System.Threading.Tasks.Task) = t.Wait(10)\n"
                    + "let c (v: System.Threading.Tasks.ValueTask<int>) = v.Result\n"
                    + "let d (a: Async<int>) = Async.RunSynchronously a\n"
                    + "let e (t: System.Threading.Tasks.Task) = t.GetAwaiter().GetResult()\n"
                    + "let f (t: System.Threading.Tasks.Task<int>) = t.Result // axial-allow-raw-effect: synchronous host edge (gap: sync-host)\n"
                    + "let g (x: int) = x\n")
            test <@ found = [ 1; 2; 3; 4; 5 ] @>
        }

    [<Fact>]
    let ``unrelated Result fields are not task waits, and synchronization waits are their own blocking waits`` () =
        task {
            let! found =
                findings (
                    "type Record = { Result: int }\n"
                    + "let a (r: Result<int, string>) = r.IsOk\n"
                    + "let b (r: Record) = r.Result\n"
                    + "let c (s: System.Threading.SemaphoreSlim) = s.Wait()\n"
                    + "let d (e: System.Threading.ManualResetEventSlim) = e.Wait()\n")
            test <@ found = [ 4; 5 ] @>
        }

    [<Fact>]
    let ``cryptographic random static and instance generation is flagged`` () =
        task {
            let! found =
                findings (
                    "let create () = System.Security.Cryptography.RandomNumberGenerator.Create()\n"
                    + "let bytes (rng: System.Security.Cryptography.RandomNumberGenerator) (buffer: byte array) = rng.GetBytes buffer\n"
                    + "let nonzero (rng: System.Security.Cryptography.RandomNumberGenerator) (buffer: byte array) = rng.GetNonZeroBytes buffer\n"
                    + "let integer () = System.Security.Cryptography.RandomNumberGenerator.GetInt32(10)\n")
            test <@ found = [ 1; 2; 3; 4 ] @>
        }

    [<Fact>]
    let ``an ambient clock read is reported unless its line names a gap allowance`` () =
        task {
            let! without = findings "let read () = System.DateTime.UtcNow\n"
            test <@ without = [ 1 ] @>
            let! withBoundary =
                findings "let read () = System.DateTime.UtcNow // axial-allow-raw-effect: desktop host bridge (gap: desktop-clock)\n"
            test <@ withBoundary = [] @>
        }

    [<Fact>]
    let ``cryptographic random generation permits gap allowances`` () =
        task {
            let! found =
                findings (
                    "let create () = System.Security.Cryptography.RandomNumberGenerator.Create() // axial-allow-raw-effect: secure random live implementation (gap: keys)\n"
                    + "let bytes (rng: System.Security.Cryptography.RandomNumberGenerator) (buffer: byte array) =\n"
                    + "    rng.GetBytes buffer // axial-allow-raw-effect: secure random live implementation (gap: keys)\n")
            test <@ found = [] @>
            let rule = builtInRules |> List.find (fun rule -> rule.Id = "random.cryptographic")
            test <@ rule.Guardrail = "Axial" @>
            test <@ rule.Replacement = "System.Security.Cryptography in a file that claims the secure-random capability" @>
            test <@ rule.Capability = Some "secure-random" @>
        }

    [<Fact>]
    let ``blocking coordination is a blocking wait but mutual exclusion is not reported`` () =
        task {
            let! found =
                findings (
                    "let gate = new System.Threading.SemaphoreSlim(1)\n"
                    + "let take () = gate.Wait()\n"
                    + "let guarded = lock (obj ()) (fun () -> 1)\n"
                    + "let park (o: obj) = System.Threading.Monitor.Wait o\n"
                    + "let signal (handle: System.Threading.ManualResetEvent) = handle.WaitOne()\n"
                    + "let count = let mutable n = 0 in System.Threading.Interlocked.Increment(&n)\n")
            test <@ found = [ 2; 4; 5 ] @>
            let rule = builtInRules |> List.find (fun rule -> rule.Id = "blocking.semaphore-wait")
            test <@ rule.Capability = Some "blocking" && rule.Replacement.Contains "Semaphore.withPermit" @>
        }

    [<Fact>]
    let ``local time zone is flagged but explicit conversion is not`` () =
        task {
            let! found =
                findings (
                    "let local () = System.TimeZoneInfo.Local\n"
                    + "let explicitZone (utc: System.DateTime) (zone: System.TimeZoneInfo) =\n"
                    + "    System.TimeZoneInfo.ConvertTimeFromUtc(utc, zone)\n")
            test <@ found = [ 1 ] @>
            let rule = builtInRules |> List.find (fun rule -> rule.Id = "clock.local-timezone")
            test <@ rule.Guardrail = "Axial" && rule.Capability = Some "timezone" @>
            test <@ rule.Replacement.Contains("TimeZone.local") @>
        }

    [<Fact>]
    let ``printing and the machine's tick count are flagged, making text is not`` () =
        task {
            let! found =
                findings (
                    "let say name = printfn \"hello %s\" name\n"
                    + "let warn () = eprintf \"careful\"\n"
                    + "let flush () = stdout.Flush()\n"
                    + "let since () = System.Environment.TickCount64\n"
                    + "let text name = sprintf \"hello %s\" name\n"
                    + "let own (writer: System.IO.TextWriter) = fprintfn writer \"hello\"\n")
            test <@ found = [ 1; 2; 3; 4 ] @>
        }

    [<Fact>]
    let ``environment state points at the configuration capability`` () =
        let rule = builtInRules |> List.find (fun rule -> rule.Id = "environment.state")
        test <@ rule.Guardrail = "Axial.Configuration" @>
        test <@ not (rule.Replacement.Contains("IEnvironment")) @>
        test <@ rule.Replacement.Contains("ConfigSource.environment") @>

    [<Fact>]
    let ``constructing FileSystemWatcher is flagged`` () =
        task {
            let! found = findings "let watcher () = new System.IO.FileSystemWatcher()\n"
            test <@ found = [ 1 ] @>
        }

    [<Fact>]
    let ``constructing HttpClient is flagged`` () =
        task {
            let! found = findings "let client () = new System.Net.Http.HttpClient()\n"
            test <@ found = [ 1 ] @>
        }
