/// Concurrency escape hatches outside the runtime and silently abandoned work.
module Axial.Guardrails.ConcurrencyHazardsAnalyzer

open System
open System.IO
open FSharp.Analyzers.SDK
open FSharp.Compiler.Syntax
open FSharp.Compiler.SyntaxTrivia
open FSharp.Compiler.Symbols
open FSharp.Compiler.Symbols.FSharpExprPatterns
open FSharp.Compiler.Text
open Axial.Guardrails.ResourceFromFiberAnalyzer

/// What a raw concurrency call is there for, as far as the call itself shows it.
type RawCall =
    /// A cancellation source made with a delay.
    | TimeLimit
    /// A cancellation source without one: a stop signal kept beside the flow's own.
    | StopSignal
    /// A TaskCompletionSource: waiting for a value from elsewhere, or for the first of two things.
    | HandOver
    /// ContinueWith.
    | Continuation
    /// Task.Run, new Task, StartNew and the thread pool.
    | StartedWork
    /// A Thread.
    | OwnThread

/// AXG009's advice, shared by Fast and Full. Whoever reads it may see nothing else, so it says which function serves
/// this call and gives code to copy. It shows no allowance comment: in a trial with a model that comment was the only
/// code in the text, read as the expected answer, and was copied every time. The rule's page has claims and allowances.
let rawConcurrencyAdvice call =
    let fix, lookup =
        match call with
        | TimeLimit ->
            "This CancellationTokenSource is a time limit: use Flow.timeout. In a release or other cleanup, "
            + "which cannot fail: `Flow.attemptUnitTask (fun stop -> server.StopAsync stop) |> Flow.timeoutToOk "
            + "(TimeSpan.FromSeconds 5.0) () |> Flow.recover report`, where report takes the exn and "
            + "gives a flow that cannot fail. Elsewhere: `Flow.timeout (TimeSpan.FromSeconds 5.0) error`. When the time is up, the token given to the call is "
            + "cancelled. In a release that token is fresh, also when the flow was interrupted.",
            "Flow.timeout"
        | StopSignal ->
            "This CancellationTokenSource is a stop signal. A flow already has one, its own interruption, so "
            + "do not keep another. To stop work, start it with `let! fiber = Flow.fork work` and stop it with "
            + "`Fiber.interrupt fiber`; the end of its scope stops it too. When .NET gives you a token, such as "
            + "a request's, pass it where the flow starts: `work.StartAsTask(env, cancellationToken = token)`. "
            + "For a time limit use Flow.timeout.",
            "Fiber.interrupt"
        | HandOver ->
            "This is a TaskCompletionSource. To take whichever of two things ends first, use `Flow.race first "
            + "second`: it stops the other one and waits for its cleanup. To wait for a value from elsewhere, "
            + "`let! slot = Deferred.make ()` and `Deferred.await slot`; a .NET callback fills it with "
            + "`Deferred.succeedNow value slot`. To stop a flow when a .NET token is cancelled, start it with "
            + "`work.StartAsTask(env, cancellationToken = token)`.",
            "Flow.race"
        | Continuation ->
            "This is ContinueWith. Bind the task and go on in the next line: `let! value = Flow.fromTask (fun "
            + "stop -> call stop)`. If this watches work that was left behind, do not leave it behind: "
            + "Flow.race and Flow.timeout stop the work, wait for its cleanup and report its defects.",
            "Flow.fromTask"
        | StartedWork ->
            "This starts a task that nobody owns. To start work beside this work, use `let! fiber = Flow.fork "
            + "work`, and `Fiber.join fiber` for its result; it stops with its scope. For a call that blocks, "
            + "`Flow.attemptBlocking (fun stop -> read stop)`.",
            "Flow.fork"
        | OwnThread ->
            "This starts a thread that nobody owns. To run work on a thread of its own, use `Flow.runOn "
            + "RunOn.DedicatedThread work`. For a call that blocks, `Flow.attemptBlocking (fun stop -> read "
            + "stop)`.",
            "Flow.runOn"
    $"{fix} Run: dotnet axial api {lookup}. If Axial has nothing for this, "
    + "https://adz.github.io/Axial/guardrails/diagnostics/raw-concurrency.html says what to do."

let private expressions (ctx: CliContext) =
    match ctx.ParseFileResults.ParseTree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
        modules |> List.collect (fun (SynModuleOrNamespace(decls = decls)) -> allExprsInModule decls)
    | _ -> []

let rec private walk expr = expr :: (childExprs expr |> List.collect walk)

let rec private handlerExpressions expr =
    let children =
        match expr with
        // Recording an exception in mutable state is handling it, too.
        | SynExpr.Record(_, _, fields, _) ->
            fields |> List.choose (fun (SynExprRecordField(expr = value)) -> value)
        | SynExpr.DotGet(target, _, _, _) -> [ target ]
        | SynExpr.TypeTest(value, _, _) -> [ value ]
        | SynExpr.LongIdentSet(_, value, _) -> [ value ]
        | SynExpr.DotSet(target, _, value, _) | SynExpr.Set(target, value, _) -> [ target; value ]
        | _ -> childExprs expr
    expr :: (children |> List.collect handlerExpressions)

let private key (r: range) = r.StartLine, r.StartColumn, r.EndLine, r.EndColumn

/// Raw concurrency calls with what each is for. The range of a constructor or method is that of its name.
let private rawCall (value: FSharpMemberOrFunctionOrValue) =
    let owner = value.DeclaringEntity |> Option.bind _.TryFullName |> Option.defaultValue ""
    let name = value.CompiledName
    match owner with
    | "System.Threading.Tasks.TaskCompletionSource" | "System.Threading.Tasks.TaskCompletionSource`1" when value.IsConstructor -> Some HandOver
    | "System.Threading.CancellationTokenSource" when value.IsConstructor ->
        // Every constructor with parameters takes a delay.
        Some(if value.CurriedParameterGroups |> Seq.exists (fun group -> group.Count > 0) then TimeLimit else StopSignal)
    | "System.Threading.Thread" when value.IsConstructor -> Some OwnThread
    | "System.Threading.ThreadPool" -> Some StartedWork
    | "System.Threading.Tasks.Task" | "System.Threading.Tasks.Task`1" when value.IsConstructor || name = "Run" -> Some StartedWork
    | "System.Threading.Tasks.Task" | "System.Threading.Tasks.Task`1" when name = "ContinueWith" -> Some Continuation
    | "System.Threading.Tasks.TaskFactory" | "System.Threading.Tasks.TaskFactory`1" when name = "StartNew" -> Some StartedWork
    | _ -> None

let private rawCalls (ctx: CliContext) =
    SymbolIndex.memo ctx "AXG009.calls" (fun () ->
        (SymbolIndex.forContext ctx).All
        |> Seq.choose (fun site ->
            match site.Symbol with
            | :? FSharpMemberOrFunctionOrValue as value -> rawCall value |> Option.map (fun call -> key site.Range, call)
            | _ -> None)
        |> Seq.distinctBy fst
        |> Map.ofSeq)

let private symbolRanges code (ctx: CliContext) =
    (SymbolIndex.forContext ctx).All
    |> Seq.choose (fun site ->
        match site.Symbol with
        | :? FSharpMemberOrFunctionOrValue as value ->
            let owner = value.DeclaringEntity |> Option.bind _.TryFullName |> Option.defaultValue ""
            let name = value.CompiledName
            let matches =
                match code with
                | "AXG009" -> (rawCall value).IsSome
                | "AXG011" -> owner = "System.Threading.CancellationToken" && (name = "get_None" || name = "None")
                | _ -> false
            if matches then Some site.Range else None
        | _ -> None)
    |> Seq.toList

let rec private boundNames pat =
    match pat with
    | SynPat.Named(ident = SynIdent(id, _)) -> [ id.idText ]
    | SynPat.Paren(inner, _) | SynPat.Typed(inner, _, _) -> boundNames inner
    | SynPat.As(left, right, _) -> boundNames left @ boundNames right
    | _ -> []

let rec private baseExceptionType (t: FSharpType) =
    if t.IsAbbreviation then baseExceptionType t.AbbreviatedType
    else t.HasTypeDefinition && t.TypeDefinition.TryFullName = Some "System.Exception"

let rec private catchAll (ctx: CliContext) pat =
    match pat with
    | SynPat.Wild _ | SynPat.Named _ -> true
    | SynPat.Paren(inner, _) | SynPat.Typed(inner, _, _)
    | SynPat.Attrib(inner, _, _) | SynPat.As(inner, _, _) -> catchAll ctx inner
    | SynPat.Or(left, right, _, _) -> catchAll ctx left || catchAll ctx right
    | SynPat.Ands(patterns, _) -> patterns |> List.forall (catchAll ctx)
    | SynPat.IsInst(targetType, _) ->
        (SymbolIndex.forContext ctx).ContainedIn targetType.Range
        |> Seq.exists (fun site ->
            (match site.Symbol with
                | :? FSharpEntity as entity ->
                    if entity.IsFSharpAbbreviation then baseExceptionType entity.AbbreviatedType
                    else entity.TryFullName = Some "System.Exception"
                | _ -> false))
    | _ -> false

let private swallowed ctx expr =
    match expr with
    | SynExpr.TryWith(_, clauses, _, _, _, _) ->
        clauses |> List.choose (fun (SynMatchClause(pat = pat; resultExpr = body; whenExpr = guard)) ->
            let names = boundNames pat |> Set.ofList
            let handled =
                (handlerExpressions body @ (guard |> Option.toList |> List.collect handlerExpressions)) |> List.exists (fun node ->
                    match node with
                    | SynExpr.Ident id when names.Contains id.idText -> true
                    | SynExpr.LongIdent(_, ids, _, _) when ids.LongIdent |> List.exists (fun id -> names.Contains id.idText) -> true
                    | SynExpr.App _ ->
                        headIdent node |> Option.exists (fun name ->
                            name = "raise" || name = "reraise")
                    | _ -> false)
            if not (catchAll ctx pat) || handled then None else Some body.Range)
    | _ -> []

let private concurrentTypeNames =
    set [ "System.Threading.Tasks.Task"; "System.Threading.Tasks.Task`1"
          "System.Threading.Tasks.ValueTask"; "System.Threading.Tasks.ValueTask`1"; "Axial.Fiber`2" ]

let rec private concurrentType (t: FSharpType) =
    if t.IsAbbreviation then concurrentType t.AbbreviatedType
    else t.HasTypeDefinition && (t.TypeDefinition.TryFullName |> Option.exists concurrentTypeNames.Contains)

let private typedConcurrentRanges (ctx: CliContext) =
    let rec visit (expr: FSharpExpr) =
        [ if concurrentType expr.Type then yield expr.Range
          yield! expr.ImmediateSubExpressions |> List.collect visit ]
    let rec declarations declaration =
        match declaration with
        | FSharpImplementationFileDeclaration.Entity(_, nested) -> nested |> List.collect declarations
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(_, _, body)
        | FSharpImplementationFileDeclaration.InitAction body -> visit body
    SymbolIndex.declarations ctx |> List.collect declarations |> List.map key |> Set.ofList

let private collectRanges code (ctx: CliContext) =
    let nodes =
        if code = "AXG010" || code = "AXG012" then
            SymbolIndex.memo ctx "concurrency.nodes" (fun () -> expressions ctx |> List.collect walk)
        else []
    let syntactic =
        match code with
        | "AXG010" -> nodes |> List.collect (swallowed ctx)
        | "AXG012" ->
            let typed = typedConcurrentRanges ctx
            // Array/list syntax uses Sequential for retained elements, not discarded statements.
            let rec elements expr =
                match expr with
                | SynExpr.Sequential(_, _, first, next, _, _) -> elements first @ elements next
                | _ -> [ key expr.Range ]
            let collectionElements =
                nodes |> List.collect (function SynExpr.ArrayOrListComputed(_, inner, _) -> elements inner | _ -> [])
                |> Set.ofList
            let rec discarded (expr: SynExpr) =
                typed.Contains(key expr.Range)
                || (match expr with
                    // Typed lowering can erase the source range of an explicit task cast.
                    | SynExpr.Paren(inner, _, _, _) | SynExpr.Typed(inner, _, _)
                    | SynExpr.Upcast(inner, _, _) | SynExpr.Downcast(inner, _, _)
                    | SynExpr.InferredUpcast(inner, _) | SynExpr.InferredDowncast(inner, _) -> discarded inner
                    | _ -> false)
            let rec ignores (target: SynExpr) =
                match target with
                | SynExpr.Paren(inner, _, _, _) | SynExpr.Typed(inner, _, _)
                | SynExpr.TypeApp(inner, _, _, _, _, _, _) -> ignores inner
                | SynExpr.Ident _ | SynExpr.LongIdent _ ->
                    (SymbolIndex.forContext ctx).ContainedIn target.Range
                    |> Seq.exists (fun site ->
                        (match site.Symbol with
                            | :? FSharpMemberOrFunctionOrValue as value ->
                                value.CompiledName = "Ignore"
                                && (value.DeclaringEntity |> Option.bind _.TryFullName) = Some "Microsoft.FSharp.Core.Operators"
                            | _ -> false))
                | _ -> false
            nodes |> List.collect (fun node ->
                match pipe node with
                | Some(value, target) when ignores target && discarded value -> [ value.Range ]
                | _ ->
                    match node with
                    | SynExpr.LetOrUse binding ->
                        binding.Bindings |> List.choose (fun (SynBinding(headPat = pat; expr = rhs; trivia = trivia)) ->
                            match trivia.LeadingKeyword with
                            | SynLeadingKeyword.LetBang _ | SynLeadingKeyword.UseBang _ | SynLeadingKeyword.AndBang _ -> None
                            | _ ->
                                match pat with
                                | SynPat.Wild _ when discarded rhs -> Some rhs.Range
                                | _ -> None)
                    | SynExpr.Sequential(_, _, first, _, _, _) when not (collectionElements.Contains(key first.Range)) && discarded first -> [ first.Range ]
                    | SynExpr.Do(inner, _) when discarded inner -> [ inner.Range ]
                    | SynExpr.App(_, false, target, value, _) when ignores target && discarded value -> [ value.Range ]
                    | _ -> [])
        | _ -> []
    let symbols = if code = "AXG009" || code = "AXG011" then symbolRanges code ctx else []
    symbols @ syntactic |> List.distinctBy key

let rawRanges code (ctx: CliContext) =
    SymbolIndex.memo ctx (code + ".ranges") (fun () -> collectRanges code ctx)

let private descriptions =
    Map.ofList [ "AXG010", "This catch-all handler ignores the exception. Consider narrowing the catch to the specific exception type(s), for example | :? FileNotFoundException ->. A typed catch need not use the exception value."
                 "AXG011",
                 "Pass on the token that this code was given; Flow.fromTask and Flow.attemptTask give one. If "
                 + "the call must finish although the flow is stopped, make it cleanup, which runs without the "
                 + "flow's cancellation: `Flow.ensuring cleanup work`, or Flow.onExit when it depends on how "
                 + "the work ended. Run: dotnet axial api Flow.ensuring."
                 "AXG012",
                 "This work is thrown away: nobody waits for it, and nobody hears when it fails. Await a task "
                 + "with `let! value = Flow.fromTask (fun stop -> call stop)`; join a fiber with `Fiber.join "
                 + "fiber`. If nobody should wait, say so with `Flow.forkDetached work`. Run: dotnet axial api "
                 + "Flow.forkDetached." ]

let private analyzeContained (config: GuardrailConfig.Config) code (ctx: CliContext) =
    let role = GuardrailConfig.resolvedPolicy config ctx |> Option.map _.Role
    let exempt =
        match role, config.Policy, config.PolicyRoot, config.ProjectPath with
        | Some Policy.Host, Some policy, Some root, Some project ->
            let relative = Path.GetRelativePath(root, Path.GetFullPath project).Replace('\\', '/')
            policy.Exemptions |> Map.tryFind code |> Option.defaultValue []
            |> List.exists (fun pattern -> Policy.matchesGlob pattern relative)
        | _ -> false
    let runtime = GuardrailConfig.claimsConcurrency config ctx.FileName
    // The one definition that owns the uncancellable token: nothing else in src may name CancellationToken.None.
    let rec primitiveDefinitions declaration =
        match declaration with
        | FSharpImplementationFileDeclaration.Entity(_, nested) -> List.collect primitiveDefinitions nested
        | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue(value, _, body)
            when value.CompiledName = "never"
                 && (value.DeclaringEntity |> Option.bind _.TryFullName) = Some "Axial.Platform.Cancellation" -> [ body.Range ]
        | _ -> []
    let primitives = lazy (
        if code = "AXG011" then
            SymbolIndex.declarations ctx |> List.collect primitiveDefinitions
        else [])
    if exempt || ((code = "AXG009" || code = "AXG012") && runtime)
       || (role = Some Policy.Test && not (String.Equals(config.InTests, "all", StringComparison.OrdinalIgnoreCase))) then []
    else
        rawRanges code ctx
        |> List.filter (fun r ->
            not (code = "AXG011" && primitives.Value |> List.exists (fun definition -> Range.rangeContainsRange definition r)))
        // One deliberate raw call may carry a raw-concurrency allowance ending in `(why: reason)` or `(gap: name)`.
        |> List.filter (fun r -> not (code = "AXG009" && Suppressions.isAllowed ctx.SourceText r.StartLine "AXG009"))
        |> List.map (fun r ->
            let message =
                if code = "AXG009" then rawConcurrencyAdvice (rawCalls ctx |> Map.tryFind (key r) |> Option.defaultValue StartedWork)
                else descriptions[code]
            { Type = "Axial Concurrency Hazard"; Code = code; Message = message
              Severity = Severity.Error; Range = r; Fixes = [] })
        |> List.map (fun message -> if code = "AXG010" then Suppressions.guideMessage config ctx message else message)
        |> GuardrailConfig.applyWith config EffectCatalog.CoreGuardrail ctx

let analyzeWithConfig (config: GuardrailConfig.Config) code (ctx: CliContext) =
    if GuardrailConfig.isSkippedSource config ctx.FileName
       || (not (GuardrailConfig.reportsInTestSet code) && GuardrailConfig.usesTestAnalyzerSet config) then []
    else analyzeContained config code ctx

[<CliAnalyzer("RawConcurrency", "Flags raw concurrency outside the runtime.", "https://github.com/adz/Axial")>]
let rawConcurrencyAnalyzer: Analyzer<CliContext> = fun ctx -> Execution.track "RawConcurrency" (fun ctx -> async { return analyzeWithConfig (GuardrailConfig.load ()) "AXG009" ctx }) ctx

[<CliAnalyzer("SwallowedException", "Flags unreported exceptions.", "https://github.com/adz/Axial")>]
let swallowedExceptionAnalyzer: Analyzer<CliContext> = fun ctx -> Execution.track "SwallowedException" (fun ctx -> async { return analyzeWithConfig (GuardrailConfig.load ()) "AXG010" ctx }) ctx

[<CliAnalyzer("UncancellableWork", "Flags CancellationToken.None outside runtime cleanup.", "https://github.com/adz/Axial")>]
let uncancellableWorkAnalyzer: Analyzer<CliContext> = fun ctx -> Execution.track "UncancellableWork" (fun ctx -> async { return analyzeWithConfig (GuardrailConfig.load ()) "AXG011" ctx }) ctx

[<CliAnalyzer("DiscardedWork", "Flags discarded concurrent work.", "https://github.com/adz/Axial")>]
let discardedWorkAnalyzer: Analyzer<CliContext> = fun ctx -> Execution.track "DiscardedWork" (fun ctx -> async { return analyzeWithConfig (GuardrailConfig.load ()) "AXG012" ctx }) ctx
