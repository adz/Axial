namespace Axial.Guardrails.Tests

open System.IO
open FSharp.Analyzers.SDK
open FSharp.Compiler.Text
open Axial.Guardrails
open Swensen.Unquote
open Xunit

module HardeningTests =
    let private run analyzer source =
        task {
            let! ctx = AnalyzerTestContext.create source
            return! analyzer ctx |> Async.StartAsTask
        }

    let private runWithAxial analyzer source =
        task {
            let! ctx = AnalyzerTestContext.createWithAxial true source
            let! messages = analyzer ctx |> Async.StartAsTask
            return ctx, messages
        }

    let private applyFix (source: string) (fix: Fix) =
        let lines = source.Split('\n')
        let index = fix.FromRange.StartLine - 1
        let line = lines[index]
        lines[index] <- line.Substring(0, fix.FromRange.StartColumn) + fix.ToText + line.Substring(fix.FromRange.EndColumn)
        System.String.Join("\n", lines)

    [<Fact>]
    let ``an AXG001 allowance needs a reason that names its gap or why`` () =
        task {
            let! plain = AnalyzerTestContext.create "module M\nlet value = System.DateTime.UtcNow // axial-allow-raw-effect: live clock\n"
            let directive = Assert.Single(Suppressions.validDirectives plain.SourceText)
            Assert.Equal(Some "AXG001", directive.RuleId)
            Assert.Equal("live clock", directive.Reason)
            Assert.False(Suppressions.isAllowed plain.SourceText 2 "AXG001")
            let! gap = AnalyzerTestContext.create "module M\nlet value = System.DateTime.UtcNow // axial-allow-raw-effect: no clock yet (gap: clock-x)\n"
            Assert.Equal(Some(Suppressions.Gap "clock-x"), Suppressions.allowanceOf (Assert.Single(Suppressions.validDirectives gap.SourceText)))
            Assert.True(Suppressions.isAllowed gap.SourceText 2 "AXG001")
            let! why = AnalyzerTestContext.create "module M\n// axial-allow-raw-effect: (why: this test checks the real clock)\nlet value = System.DateTime.UtcNow\n"
            Assert.Equal(Some(Suppressions.Why "this test checks the real clock"), Suppressions.allowanceOf (Assert.Single(Suppressions.validDirectives why.SourceText)))
            Assert.True(Suppressions.isAllowed why.SourceText 3 "AXG001")
            let! emptyWhy = AnalyzerTestContext.create "module M\nlet value = System.DateTime.UtcNow // axial-allow-raw-effect: live clock (why: )\n"
            Assert.False(Suppressions.isAllowed emptyWhy.SourceText 2 "AXG001")
            let! fileWide = AnalyzerTestContext.create "// axial-allow-file-raw-effect: whole file (gap: clock-x)\nmodule M\nlet value = System.DateTime.UtcNow\n"
            Assert.False(Suppressions.isAllowed fileWide.SourceText 3 "AXG001")
        }

    [<Fact>]
    let ``suppression-like text in strings XML docs and block comments is ignored`` () =
        task {
            let! ctx =
                AnalyzerTestContext.create
                    "module M\nlet text = \"axial-allow-raise-in-flow: example\"\n/// axial-allow-shared-fixture: docs\n(* axial-allow-dropped-cancel: block *)\nlet value = 1\n"
            Assert.Empty(Suppressions.allDirectives ctx.SourceText)
        }

    [<Theory>]
    [<InlineData("AXG003")>]
    [<InlineData("AXG004")>]
    [<InlineData("AXG005")>]
    [<InlineData("AXG006")>]
    [<InlineData("AXG007")>]
    [<InlineData("AXG008")>]
    let ``AXG002 rejects stale suppressions for every structural rule`` ruleId =
        task {
            let source = $"module M\n// axial-allow-{RuleNames.nameOf ruleId}: obsolete boundary\nlet value = 1\n"
            let! messages = run SuppressionIntegrityAnalyzer.suppressionIntegrityAnalyzer source
            let message = Assert.Single messages
            Assert.Equal("AXG002", message.Code)
            Assert.Contains("stale suppression", message.Message)
        }

    [<Theory>]
    [<InlineData("// axial-allow-AXG003: foreign callback", "Rename `axial-allow-AXG003` to `axial-allow-raise-in-flow`: rules are named in comments, and AXG003 is raise-in-flow.")>]
    [<InlineData("// axial-allow-file-AXG004: shared", "Rename `axial-allow-file-AXG004` to `axial-allow-file-shared-fixture`: rules are named in comments, and AXG004 is shared-fixture.")>]
    [<InlineData("// axial-note AXG014: bridge", "Rename `axial-note AXG014` to `axial-note task-surface`: rules are named in comments, and AXG014 is task-surface.")>]
    let ``a numbered allowance or note is rejected with the name to use`` (comment: string) (expected: string) =
        task {
            let! messages = run SuppressionIntegrityAnalyzer.suppressionIntegrityAnalyzer $"{comment}\nmodule M\nlet value = 1\n"
            let message = Assert.Single messages
            Assert.Equal("AXG002", message.Code)
            Assert.Equal("stale-allow: " + expected, message.Message)
        }

    [<Fact>]
    let ``a numbered allowance allows nothing`` () =
        task {
            let! ctx = AnalyzerTestContext.create "module M\n// axial-allow-AXG001: (why: old spelling)\nlet value = System.DateTime.UtcNow\n"
            Assert.False(Suppressions.isAllowed ctx.SourceText 3 "AXG001")
        }

    [<Fact>]
    let ``an unknown rule name is reported`` () =
        task {
            let! messages = run SuppressionIntegrityAnalyzer.suppressionIntegrityAnalyzer "module M\n// axial-allow-raw-efect: typo\nlet value = 1\n"
            Assert.Contains("unknown rule `raw-efect`", (Assert.Single messages).Message)
        }

    [<Fact>]
    let ``AXG002 rejects legacy syntax and offers removal for a comment line`` () =
        task {
            let! messages = run SuppressionIntegrityAnalyzer.suppressionIntegrityAnalyzer "module M\n// axial-allow-raise\nlet x = 1\n"
            let message = Assert.Single messages
            Assert.Equal("AXG002", message.Code)
            Assert.Equal(Severity.Error, message.Severity)
            let fix = Assert.Single message.Fixes
            Assert.Equal("// axial-allow-raise", fix.FromText)
            Assert.Equal("", fix.ToText)
        }

    [<Fact>]
    let ``AXG003 offers a Flow fail fix only when the flow accepts the error and the result type-checks`` () =
        task {
            let source =
                "module M\nopen Axial\nlet operation : Flow<unit, string, int> =\n    flow {\n        failwith \"nope\"\n        return 1\n    }\n"
            let! _, messages = runWithAxial RaiseInFlowAnalyzer.raiseInFlowAnalyzer source
            let fix = (Assert.Single messages).Fixes |> Assert.Single
            Assert.Equal("return! Flow.fail \"nope\"", fix.ToText)
            let fixedSource = applyFix source fix
            let! _ = AnalyzerTestContext.createWithAxial true fixedSource
            ()
        }

    [<Fact>]
    let ``AXG003 uses Flow die for a proven exception and the result type-checks`` () =
        task {
            let source =
                "module M\nopen System\nopen Axial\nlet operation (error: Exception) : Flow<unit, string, int> =\n    flow {\n        raise error\n        return 1\n    }\n"
            let! _, messages = runWithAxial RaiseInFlowAnalyzer.raiseInFlowAnalyzer source
            let fix = (Assert.Single messages).Fixes |> Assert.Single
            Assert.Equal("return! Flow.die error", fix.ToText)
            let! _ = AnalyzerTestContext.createWithAxial true (applyFix source fix)
            ()
        }

    [<Fact>]
    let ``AXG003 with a constrained non-string error has no fix`` () =
        task {
            let source =
                "module M\nopen Axial\ntype DomainError = Bad\nlet operation : Flow<unit, DomainError, int> =\n    flow {\n        failwith \"nope\"\n        return 1\n    }\n"
            let! _, messages = runWithAxial RaiseInFlowAnalyzer.raiseInFlowAnalyzer source
            Assert.Empty((Assert.Single messages).Fixes)
        }

    [<Fact>]
    let ``AXG003 inside a local try with has no fix`` () =
        task {
            let source =
                "module M\nopen Axial\nlet operation : Flow<unit, string, int> =\n    flow {\n        try\n            failwith \"nope\"\n            return 0\n        with _ ->\n            return 1\n    }\n"
            let! _, messages = runWithAxial RaiseInFlowAnalyzer.raiseInFlowAnalyzer source
            Assert.Empty((Assert.Single messages).Fixes)
        }

    [<Theory>]
    [<InlineData("AXG001")>]
    [<InlineData("AXG002")>]
    [<InlineData("AXG003")>]
    [<InlineData("AXG004")>]
    [<InlineData("AXG005")>]
    [<InlineData("AXG006")>]
    [<InlineData("AXG007")>]
    [<InlineData("AXG008")>]
    let ``every rule uses configured default error severity`` code =
        task {
            let! ctx = AnalyzerTestContext.create "module M\nlet value = 1\n"
            let diagnostic =
                { Type = "test"
                  Message = "replace the offending construct"
                  Code = code
                  Severity = Severity.Warning
                  Range = Range.mkRange ctx.FileName (Position.mkPos 2 4) (Position.mkPos 2 9)
                  Fixes = [] }
            let actual = GuardrailConfig.applyWith GuardrailConfig.defaults EffectCatalog.CoreGuardrail ctx [ diagnostic ]
            Assert.Equal(Severity.Error, (Assert.Single actual).Severity)

            let file = Path.GetRelativePath(GuardrailConfig.defaults.BaselineRoot, ctx.FileName).Replace('\\', '/')
            let hash = GuardrailConfig.fingerprint ctx.SourceText diagnostic
            let baselined =
                { GuardrailConfig.defaults with Baseline = [ { RuleId = code; File = file; Fingerprint = hash; Count = 1 } ] }
                |> fun config -> GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx [ diagnostic ]
            Assert.Equal(Severity.Warning, (Assert.Single baselined).Severity)
        }

    [<Fact>]
    let ``baseline fingerprint survives line movement and includes the enclosing symbol`` () =
        task {
            let! first = AnalyzerTestContext.create "module M\nlet operation () = System.DateTime.UtcNow\n"
            let! moved = AnalyzerTestContext.create "module M\n\n\nlet operation () = System.DateTime.UtcNow\n"
            let! other = AnalyzerTestContext.create "module M\nlet different () = System.DateTime.UtcNow\n"
            let diagnostic (ctx: CliContext) line =
                { Type = "test"
                  Message = "use IClock"
                  Code = "AXG001"
                  Severity = Severity.Error
                  Range = Range.mkRange ctx.FileName (Position.mkPos line 19) (Position.mkPos line 41)
                  Fixes = [] }
            let firstHash = GuardrailConfig.fingerprint first.SourceText (diagnostic first 2)
            let movedHash = GuardrailConfig.fingerprint moved.SourceText (diagnostic moved 4)
            let otherHash = GuardrailConfig.fingerprint other.SourceText (diagnostic other 2)
            test <@ firstHash = movedHash @>
            test <@ firstHash <> otherHash @>
        }

    [<Fact>]
    let ``duplicate baseline matching counts diagnostics and ignores source occurrences`` () =
        task {
            let! ctx =
                AnalyzerTestContext.create
                    "module M\nlet operation () =\n    // unrelated System.DateTime.UtcNow text\n    System.DateTime.UtcNow, System.DateTime.UtcNow\n"
            let diagnostic startColumn =
                { Type = "test"
                  Message = "use IClock"
                  Code = "AXG001"
                  Severity = Severity.Error
                  Range = Range.mkRange ctx.FileName (Position.mkPos 4 startColumn) (Position.mkPos 4 (startColumn + 22))
                  Fixes = [] }
            let firstDiagnostic = diagnostic 4
            let secondDiagnostic = diagnostic 28
            let hash = GuardrailConfig.fingerprint ctx.SourceText firstDiagnostic
            test <@ hash = GuardrailConfig.fingerprint ctx.SourceText secondDiagnostic @>

            let file = Path.GetRelativePath(GuardrailConfig.defaults.BaselineRoot, ctx.FileName).Replace('\\', '/')
            let config =
                { GuardrailConfig.defaults with Baseline = [ { RuleId = "AXG001"; File = file; Fingerprint = hash; Count = 2 } ] }

            let two = GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx [ firstDiagnostic; secondDiagnostic ]
            test <@ two |> List.map _.Severity = [ Severity.Warning; Severity.Warning ] @>

            let thirdDiagnostic = { secondDiagnostic with Range = Range.mkRange ctx.FileName (Position.mkPos 4 28) (Position.mkPos 4 50) }
            let three = GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx [ firstDiagnostic; secondDiagnostic; thirdDiagnostic ]
            test <@ three |> List.map _.Severity = [ Severity.Warning; Severity.Warning; Severity.Error ] @>
            Assert.Contains("2 baselined, 3 found", three[2].Message)

            let one = GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx [ secondDiagnostic ]
            test <@ one |> List.map _.Severity = [ Severity.Warning ] @>
        }

    [<Fact>]
    let ``shared baseline grammar vectors match the analyzer parser`` () =
        let hash = String.replicate 64 "a"
        let vectorPath = Path.Combine(__SOURCE_DIRECTORY__, "baseline-grammar-vectors.tsv")

        for raw in File.ReadLines vectorPath do
            if not (raw.StartsWith("#")) && raw <> "" then
                let fields = raw.Split('\t')
                Assert.Equal(4, fields.Length)
                let name, expectation, encodedRecord, encodedExpected = fields[0], fields[1], fields[2], fields[3]
                let record = encodedRecord.Replace("\\t", "\t").Replace("\\s", " ").Replace("\\\\", "\\").Replace("{hash}", hash)
                let expected = encodedExpected.Replace("{hash}", hash)

                match expectation with
                | "valid" ->
                    let parsed = GuardrailConfig.parse [ "baseline\t" + record ]
                    let entry = Assert.Single parsed.Baseline
                    let actual = sprintf "%s|%s|%s|%d" entry.RuleId entry.File entry.Fingerprint entry.Count
                    Assert.Equal(expected, actual)
                | "invalid" ->
                    let error =
                        Assert.Throws<System.ArgumentException>(fun () ->
                            GuardrailConfig.parse [ "guardrail\tAxial"; "baseline\t" + record ] |> ignore)
                    Assert.Contains("line 2", error.Message)
                    Assert.Equal("error", expected)
                | value -> Assert.Fail($"Vector '{name}' has unknown expectation '{value}'")

    [<Fact>]
    let ``test processes keep their output and fail when a descendant holds the pipe open`` () =
        let shell (script: string) =
            let info = System.Diagnostics.ProcessStartInfo("/bin/sh")
            info.ArgumentList.Add "-c"
            info.ArgumentList.Add script
            info
        let code, out, err = TestProcess.run 30_000 (shell "echo out; echo err >&2; exit 3")
        Assert.Equal((3, "out\n", "err\n"), (code, out, err))
        // A backgrounded job inherits stdout and outlives the shell: the drain never reaches end-of-file.
        let error = Assert.ThrowsAny<exn>(fun () -> TestProcess.run 30_000 (shell "echo started; sleep 30 &") |> ignore)
        Assert.Contains("output stayed open", error.Message)
        Assert.Contains("started", error.Message)
        if System.OperatingSystem.IsLinux() then Assert.Contains("(held by: sleep 30 )", error.Message)

[<Xunit.CollectionDefinition("BusyThreadPool", DisableParallelization = true)>]
type BusyThreadPoolCollection() = class end

[<Xunit.Collection("BusyThreadPool")>]
module BusyThreadPoolTests =
    [<Xunit.Fact>]
    let ``test processes are read while every pool thread is blocked`` () =
        // Not disposed: the blocked threads leave it after the test has ended.
        let release = new System.Threading.ManualResetEventSlim(false)
        for _ in 1 .. 500 do
            System.Threading.ThreadPool.QueueUserWorkItem(fun _ -> release.Wait()) |> ignore
        try
            let info = System.Diagnostics.ProcessStartInfo("/bin/sh")
            info.ArgumentList.Add "-c"
            info.ArgumentList.Add "sleep 0.2; echo out"
            let code, out, _ = TestProcess.run 30_000 info
            Xunit.Assert.Equal((0, "out\n"), (code, out))
        finally
            release.Set()
