/// The package's platform-variant surface. This file holds the FABLE_COMPILER directives for every genuinely
/// dual-bodied Flow primitive: each half declares the same names (and, where the shape itself differs between
/// platforms, the same type aliases), so the rest of the code is platform-directive-free. (Fable 5's project
/// cracker does not expose FABLE_COMPILER as an MSBuild property, so the variants live in one conditionally-halved
/// file rather than two conditionally-included ones; split them if Fable restores the property.)
///
/// Not every FABLE_COMPILER directive in the package is a true platform swap. A handful of members inside
/// otherwise dual-bodied files (BindError.fs's Task/ValueTask adapters, FlowBuilder.fs's ColdTask sources
/// overloads) have no Fable-side counterpart at all. Moving those into this module would bloat Platform.fs with
/// business logic that never varies -- it would just be "the .NET body" with an empty Fable twin -- so per this
/// module's purpose (isolating genuine platform variance) they are left as `#if !FABLE_COMPILER` guarded
/// declarations in their original files.
///
/// This file also implements the executor mechanics behind timed flows. Timed operations receive the caller's
/// IClock through their environment; this module adapts that clock to internal execution outcomes. The platform
/// timer below is used by the named live clock implementation, not selected implicitly by a Flow.
///
/// <remarks>
/// <b>Scope of the "Fable" half below: Fable's JavaScript target specifically, not Fable in general.</b> Fable
/// also compiles to Python, Rust, Dart, PHP, and (as of this writing, newly) Erlang, each with a genuinely
/// different concurrency model -- Python has real OS threads and a GIL that does not prevent races between
/// bytecode instructions, Rust has real parallel shared-memory threads, Erlang has no shared mutable state to
/// race on in the first place (isolated processes, message passing). Every branch below guarded only by
/// <c>FABLE_COMPILER</c> -- not a more specific check -- is implicitly a "no preemption, single JS thread,
/// shared mutable state is safe to touch unsynchronized" assumption. That assumption holds for both of Fable's
/// current JS-hosted runtimes (browser and Node.js: single-threaded event loop, no <c>SharedArrayBuffer</c>-style
/// shared memory by default) but would be UNSOUND if this package ever targeted Fable.Python or Fable.Rust, and
/// moot-but-differently-shaped on Fable.Erlang (no shared state to guard, so the primitive would need a
/// message-passing shape rather than a no-op lock). These call sites are marked <c>[JS-only assumption]</c> in
/// their doc comments so a future non-JS Fable target can be grepped for and re-audited rather than silently
/// inheriting a no-op that only made sense for JS.
/// </remarks>
module internal Axial.Platform

open System
open System.Threading
open System.Threading.Tasks
#if FABLE_COMPILER
open Fable.Core
#endif

#if FABLE_COMPILER
[<Emit("console.error($0)")>]
let logError (_message: string) : unit = jsNative
#else
let logError (message: string) : unit =
    Console.Error.WriteLine message
#endif

module Cancellation =
    // Roots without a parent and scheduling operations need an inert token, not a cleanup region.
    let never: CancellationToken = CancellationToken.None

    // Token substitution only: Flow finalizers must also retain their existing runtime masking.
    [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)>]
    let uninterruptible (cleanup: CancellationToken -> 'value) : 'value =
        cleanup never

// ---------------------------------------------------------------------------------------------
// Execution<'value, 'error>: the workflow's core awaitable outcome type.
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// The platform's awaitable workflow outcome. Fable has no value-type task, so plain <c>Async</c> is used.
type Execution<'value, 'error> = Async<Exit<'value, 'error>>
#else
/// The platform's awaitable workflow outcome. <c>ValueTask</c> avoids a heap allocation for the common
/// synchronously-completed case.
type Execution<'value, 'error> = ValueTask<Exit<'value, 'error>>
#endif

// ---------------------------------------------------------------------------------------------
// The shared computation expression. `async` and `task` are both ordinary F# values (builder
// instances resolved statically per compiled branch), so most of the CE *bodies* below need not be
// duplicated at all -- only the builder they run against, and the final wrap into `Execution`,
// differ.
//
// A custom builder that produces `ValueTask` directly (so even that final wrap could be dropped) was
// tried and rejected: FSharp.Core's `TaskBuilderBase`, the extension point IcedTasks/Ply use for their
// own `valueTask { }` builders, has no constructor usable from outside FSharp.Core itself on the
// FSharp.Core version this repo builds against (confirmed with a throwaway `dotnet fsi` probe --
// `inherit TaskBuilderBase()` fails with `FS1133: No constructors are available for the type
// 'TaskBuilderBase'`), so it cannot be subclassed here. `Execution<'value, 'error>` therefore stays
// `ValueTask`-shaped on .NET exactly as before; only the handful of steps *inside* a single
// primitive's body now run on a plain `Task` there, wrapped into a `ValueTask` once at the end via
// `ofAwaitable`. F#'s `task` builder already awaits `ValueTask`-typed sub-expressions natively (no
// `.AsTask()` needed), so the shared body can freely `let!`/`return!` against `Execution<_, _>` values.
//
// Where the platforms' bodies differ for a real reason -- a different concurrency primitive
// (Async.Parallel vs. Task.WhenAny), not just the CE keyword -- the function is still fully gated
// (see zipParExecution, raceExecution, startFiber, timeoutExecution, and the two async-conversion
// primitives below that need an explicit CancellationToken threaded through `Async.StartAsTask`).
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// The platform's bare (non-`Exit`-wrapped) awaitable, i.e. what `execution { }` produces.
type Awaitable<'value> = Async<'value>
/// The computation expression shared by every Platform primitive whose body is otherwise identical
/// on both platforms.
let execution = async
#else
/// The platform's bare (non-`Exit`-wrapped) awaitable, i.e. what `execution { }` produces.
type Awaitable<'value> = Task<'value>
/// The computation expression shared by every Platform primitive whose body is otherwise identical
/// on both platforms.
let execution = task
#endif

/// Wraps the result of an <c>execution { }</c> block as an <c>Execution</c>.
let ofAwaitable (awaitable: Awaitable<Exit<'value, 'error>>) : Execution<'value, 'error> =
#if FABLE_COMPILER
    awaitable
#else
    ValueTask<Exit<'value, 'error>>(awaitable)
#endif

/// Lifts an already-known exit outcome into an execution.
let ofExit (exit: Exit<'value, 'error>) : Execution<'value, 'error> =
#if FABLE_COMPILER
    async.Return exit
#else
    ValueTask<Exit<'value, 'error>>(exit)
#endif

/// True when the execution has already settled, so its result is available without awaiting. Fable's <c>Async</c>
/// is always pending, so the answer there is <c>false</c>.
let isCompletedSuccessfully (effect: Execution<'value, 'error>) : bool =
#if FABLE_COMPILER
    ignore effect
    false
#else
    effect.IsCompletedSuccessfully
#endif

/// Invokes a thunk that produces an execution, capturing a synchronous throw instead of letting it escape.
/// The first item is the thrown exception, or <c>null</c> when the thunk returned normally.
let inline tryInvoke (thunk: unit -> Execution<'value, 'error>) : struct (exn * Execution<'value, 'error>) =
    try
        struct (null, thunk ())
    with error ->
        struct (error, Unchecked.defaultof<Execution<'value, 'error>>)

// ---------------------------------------------------------------------------------------------
// Stack safety. A flow is a chain of closures; when steps complete synchronously each bind, map, loop
// iteration, or traversal element nests further into the stack instead of returning first. Long loops,
// large traversals, left-nested bind chains, and deep recursive flows therefore overflowed — within a few
// thousand steps on 1MB thread stacks (Windows). Every flow invocation passes through `guardStack`, which
// counts synchronous nesting on the current thread and, past a limit, continues on a fresh thread-pool
// stack. Fable's `Async` already trampolines, so the guard is the identity there.
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// Runs <paramref name="run" />; Fable's <c>Async</c> is already stack safe.
let inline guardStack (run: unit -> Execution<'value, 'error>) : Execution<'value, 'error> = run ()
#else
/// Synchronous flow nesting depth on the current thread.
type internal StackDepth =
    [<ThreadStatic; DefaultValue>]
    static val mutable private depth: int

    static member Depth
        with get () = StackDepth.depth
        and set value = StackDepth.depth <- value

/// Nesting depth after which a flow invocation continues on a fresh stack. Each level costs a handful of frames,
/// so this stays far below a 1MB stack while hopping rarely (once per this many nested synchronous steps).
[<Literal>]
let MaxSynchronousDepth = 96

/// Runs <paramref name="run" /> inline, or on a fresh thread-pool stack once synchronous nesting is deep.
/// <c>Task.Run</c> flows the <c>ExecutionContext</c> (so <c>AsyncLocal</c> runtime state is preserved) and ignores
/// any <c>SynchronizationContext</c>, so a caller blocking on the result cannot deadlock.
let guardStack (run: unit -> Execution<'value, 'error>) : Execution<'value, 'error> =
    let depth = StackDepth.Depth

    if depth >= MaxSynchronousDepth then
        ValueTask<Exit<'value, 'error>>(Task.Run<Exit<'value, 'error>>(fun () -> run().AsTask()))
    else
        StackDepth.Depth <- depth + 1

        try
            run ()
        finally
            StackDepth.Depth <- depth
#endif

/// Awaits an execution and folds both its success and failure channel into a follow-up execution.
let fold
    (onSuccess: 'value -> Execution<'next, 'nextError>)
    (onFailure: Cause<'error> -> Execution<'next, 'nextError>)
    (effect: Execution<'value, 'error>)
    : Execution<'next, 'nextError> =
#if !FABLE_COMPILER
    // Already-completed executions (the common synchronous case) continue directly, without a task state machine.
    // The continuation is guarded: recursion built directly on executions (stream pulls, schedule loops) nests here.
    if effect.IsCompletedSuccessfully then
        match effect.Result with
        | Exit.Success value -> guardStack (fun () -> onSuccess value)
        | Exit.Failure cause -> guardStack (fun () -> onFailure cause)
    else
#endif
    execution {
        let! exit = effect

        match exit with
        | Exit.Success value -> return! onSuccess value
        | Exit.Failure cause -> return! onFailure cause
    }
    |> ofAwaitable

/// One iteration's decision in <c>loop</c>: run another iteration with a new state, or finish with a result.
type LoopStep<'state, 'result> =
    | Continue of state: 'state
    | Break of result: 'result

/// Runs <paramref name="step" /> repeatedly until it returns <c>Break</c> or fails, in constant memory.
/// Recursing through <c>fold</c> instead keeps every iteration's continuation alive when steps complete
/// asynchronously: iteration N cannot complete until iteration N+1 does, so a loop that runs for the life of an
/// application grows without bound. Here synchronous steps run in a <c>while</c> loop (so no stack depth is
/// needed either), and the first pending step moves the rest of the loop into one state machine that awaits each
/// step in turn.
let loop (initial: 'state) (step: 'state -> Execution<LoopStep<'state, 'result>, 'error>) : Execution<'result, 'error> =
#if FABLE_COMPILER
    // F# Async runs `return!` as a trampolined tail call, so recursion does not retain earlier iterations.
    let rec go state =
        async {
            let! exit = step state

            match exit with
            | Exit.Success(Continue next) -> return! go next
            | Exit.Success(Break result) -> return Exit.Success result
            | Exit.Failure cause -> return Exit.Failure cause
        }

    go initial
#else
    let awaitRest (pending: Execution<LoopStep<'state, 'result>, 'error>) : Execution<'result, 'error> =
        ValueTask<Exit<'result, 'error>>(
            task {
                let mutable current = pending
                let mutable outcome = ValueNone

                while outcome.IsNone do
                    let! exit = current

                    match exit with
                    | Exit.Success(Continue next) -> current <- step next
                    | Exit.Success(Break result) -> outcome <- ValueSome(Exit.Success result)
                    | Exit.Failure cause -> outcome <- ValueSome(Exit.Failure cause)

                return outcome.Value
            })

    let mutable current = step initial
    let mutable outcome = ValueNone

    while outcome.IsNone do
        if current.IsCompletedSuccessfully then
            match current.Result with
            | Exit.Success(Continue next) -> current <- step next
            | Exit.Success(Break result) -> outcome <- ValueSome(ofExit (Exit.Success result))
            | Exit.Failure cause -> outcome <- ValueSome(ofExit (Exit.Failure cause))
        else
            outcome <- ValueSome(awaitRest current)

    outcome.Value
#endif

/// Repeats a unit-valued body without mapping every iteration into a separate loop-step execution.
let whileLoop (guard: unit -> bool) (body: unit -> Execution<unit, 'error>) : Execution<unit, 'error> =
#if FABLE_COMPILER
    let rec consume () =
        async {
            if guard () then
                let! exit = body ()
                match exit with
                | Exit.Success () -> return! consume ()
                | Exit.Failure cause -> return Exit.Failure cause
            else
                return Exit.Success ()
        }
    consume ()
#else
    let awaitRest (pending: Execution<unit, 'error>) =
        ValueTask<Exit<unit, 'error>>(
            task {
                let mutable current = pending
                let mutable result = Unchecked.defaultof<Exit<unit, 'error>>
                let mutable running = true

                while running do
                    let! exit = current
                    match exit with
                    | Exit.Failure _ ->
                        result <- exit
                        running <- false
                    | Exit.Success () ->
                        if guard () then current <- body ()
                        else
                            result <- exit
                            running <- false

                return result
            })

    let mutable result = Unchecked.defaultof<Execution<unit, 'error>>
    let mutable running = true

    while running do
        if guard () then
            let current = body ()
            if current.IsCompletedSuccessfully then
                match current.Result with
                | Exit.Success () -> ()
                | Exit.Failure cause ->
                    result <- ofExit (Exit.Failure cause)
                    running <- false
            else
                result <- awaitRest current
                running <- false
        else
            result <- ofExit (Exit.Success ())
            running <- false

    result
#endif

/// Transforms both channels of an already-known exit outcome. A private mirror of <c>Exit.mapBoth</c> (defined
/// later, in Core.fs) so this file does not need to depend on modules compiled after it.
let private mapBothExit
    (onSuccess: 'value -> 'next)
    (onFailure: Cause<'error> -> Cause<'nextError>)
    (exit: Exit<'value, 'error>)
    : Exit<'next, 'nextError> =
    match exit with
    | Exit.Success value -> Exit.Success(onSuccess value)
    | Exit.Failure cause -> Exit.Failure(onFailure cause)

/// Awaits an execution and transforms both its success and failure channel with pure functions.
let mapBoth
    (onSuccess: 'value -> 'next)
    (onFailure: Cause<'error> -> Cause<'nextError>)
    (effect: Execution<'value, 'error>)
    : Execution<'next, 'nextError> =
#if !FABLE_COMPILER
    if effect.IsCompletedSuccessfully then
        guardStack (fun () -> ofExit (mapBothExit onSuccess onFailure effect.Result))
    else
#endif
    execution {
        let! exit = effect
        return mapBothExit onSuccess onFailure exit
    }
    |> ofAwaitable

/// Runs a thunk that produces an execution and routes both synchronous and asynchronous exceptions raised while
/// producing or awaiting it through <paramref name="onError" />, exactly as a bare <c>try/with</c> around a
/// <c>return!</c> would. This is the workhorse used by every Flow combinator that needs to observe or recover
/// from a thrown exception (cancellation handling, <c>Flow.catch</c>, resource cleanup, and similar).
let tryExecution
    (thunk: unit -> Execution<'value, 'error>)
    (onError: exn -> Execution<'value, 'error>)
    : Execution<'value, 'error> =
    execution {
        try
            return! thunk ()
        with error ->
            return! onError error
    }
    |> ofAwaitable

#if FABLE_COMPILER
// Fable erases a directly constructed OperationCanceledException to Exception. Keep one private marker so
// internal cancellation continuations retain identity without classifying any foreign exception as ours.
let private runtimeCancellation = Exception "Axial runtime cancellation"
let runtimeCancellationException () : exn = runtimeCancellation
#endif

/// True when <paramref name="error" /> is a cancellation the runtime's own token asked for. A library that cancels
/// for its own reasons has failed, and reporting that as an interruption nobody requested would hide it.
let isOwnCancellation (cancellationToken: CancellationToken) (error: exn) : bool =
    let isCancellation =
        error :? OperationCanceledException
#if FABLE_COMPILER
        || obj.ReferenceEquals(error, runtimeCancellation)
#endif
    isCancellation && cancellationToken.IsCancellationRequested

/// The cause a thrown exception stands for: an interruption when the runtime's token asked for it, else a defect.
let causeOfThrown (cancellationToken: CancellationToken) (error: exn) : Cause<'error> =
    if isOwnCancellation cancellationToken error then Cause.Interrupt else Cause.Die error

/// Awaits an execution and hands its outcome, or an exception it faults with, to the matching continuation.
/// Exceptions from the continuations are not caught, so a throwing handler becomes the result rather than being
/// re-dispatched. A completed execution continues directly; a pending one is awaited by a single state machine.
let inline observeThrown
    (onThrown: exn -> Execution<'value, 'error>)
    (onExit: Exit<'value, 'error> -> Execution<'next, 'nextError>)
    (effect: Execution<'value, 'error>)
    : Execution<'next, 'nextError> =
#if FABLE_COMPILER
    async {
        // Fable's Async only reliably observes a throw from after an await across `return!`, so the inner body
        // delegates the effect rather than binding it. `onThrown` recovers into the same outcome type.
        let! exit =
            async {
                try
                    return! effect
                with error ->
                    return! onThrown error
            }

        return! onExit exit
    }
#else
    if effect.IsCompletedSuccessfully then
        guardStack (fun () -> onExit effect.Result)
    else
        execution {
            let mutable exit = Unchecked.defaultof<Exit<'value, 'error>>
            let mutable thrown: exn = null

            try
                let! settled = effect
                exit <- settled
            with error ->
                thrown <- error

            if isNull thrown then
                return! onExit exit
            else
                let! recovered = onThrown thrown
                return! onExit recovered
        }
        |> ofAwaitable
#endif

/// Like <c>fold</c>, but an exception the execution faults with reaches <paramref name="onFailure" /> as the cause
/// <c>causeOfThrown</c> gives it, as <c>tryExecution</c> would. Exceptions from the continuations are not caught.
let inline foldObserved
    (cancellationToken: CancellationToken)
    (onSuccess: 'value -> Execution<'next, 'nextError>)
    (onFailure: Cause<'error> -> Execution<'next, 'nextError>)
    (effect: Execution<'value, 'error>)
    : Execution<'next, 'nextError> =
    observeThrown
        (fun error -> ofExit (Exit.Failure(causeOfThrown cancellationToken error)))
        (fun exit ->
            match exit with
            | Exit.Success value -> onSuccess value
            | Exit.Failure cause -> onFailure cause)
        effect

/// Like <c>mapBoth</c>, but an exception the execution faults with is mapped as the cause <c>causeOfThrown</c>
/// gives it. Exceptions from the mapping functions are not caught.
let inline mapBothObserved
    (cancellationToken: CancellationToken)
    (onSuccess: 'value -> 'next)
    (onFailure: Cause<'error> -> Cause<'nextError>)
    (effect: Execution<'value, 'error>)
    : Execution<'next, 'nextError> =
    observeThrown
        (fun error -> ofExit (Exit.Failure(causeOfThrown cancellationToken error)))
        (fun exit ->
            match exit with
            | Exit.Success value -> ofExit (Exit.Success(onSuccess value))
            | Exit.Failure cause -> ofExit (Exit.Failure(onFailure cause)))
        effect

#if FABLE_COMPILER
// ---------------------------------------------------------------------------------------------
// The ambient slot on JavaScript. There is one thread but many interleaved fibers: a fiber that suspends leaves
// whatever value it installed in place for the code that runs next. So every point in this module that resumes a
// suspended continuation reinstalls the value that continuation suspended under, and gives the resumer its own
// value back afterwards; and every point that starts work synchronously restores the starter's value when the work
// first suspends. Code outside this module must do the same when it resumes or starts Flow work by hand.
// ---------------------------------------------------------------------------------------------

let private ambientSlot: obj ref = ref null

/// The ambient value current now, to hand to <c>resumeWith</c> when a continuation registered now is resumed.
let captureAmbient () : obj = ambientSlot.Value

/// Reinstalls an ambient value captured before an await, once the await has resumed.
let restoreAmbient (captured: obj) : unit = ambientSlot.Value <- captured

/// Resumes a continuation under the ambient value it suspended with, then gives the resumer its own value back.
let resumeWith (captured: obj) (continuation: 'value -> unit) (value: 'value) : unit =
    let resumer = ambientSlot.Value
    ambientSlot.Value <- captured

    try
        continuation value
    finally
        ambientSlot.Value <- resumer

/// Runs code that may start other work synchronously, then restores the caller's ambient value.
let preserveAmbient (start: unit -> unit) : unit =
    let saved = ambientSlot.Value

    try
        start ()
    finally
        ambientSlot.Value <- saved

/// Replaces Fable's <c>Async</c> trampoline. After a few thousand synchronous steps, that trampoline continues the
/// computation on a fresh stack through <c>setTimeout</c>: a resume this module does not otherwise see, which
/// would run the rest of the computation under whatever ambient value is current when the timer fires. This one
/// carries the value across the hop. The member names and shape are the ones fable-library's <c>Async</c> calls.
[<AttachMembers>]
type AmbientTrampoline() =
    let mutable calls = 0

    member _.carriesAmbient = true

    member _.incrementAndCheck() : bool =
        calls <- calls + 1
        calls > 2000

    member _.hijack(resume: unit -> unit) : unit =
        calls <- 0
        let captured = captureAmbient ()
        JS.setTimeout (fun () -> resumeWith captured resume ()) 0 |> ignore

// A Fable Async is a function of its context; every step it binds inherits the context's trampoline.
[<Emit("(ctx) => $1(ctx.trampoline.carriesAmbient ? ctx : { onSuccess: ctx.onSuccess, onError: ctx.onError, onCancel: ctx.onCancel, cancelToken: ctx.cancelToken, trampoline: $0() })")>]
let private withTrampoline (_create: unit -> AmbientTrampoline) (_computation: Async<'value>) : Async<'value> = jsNative

/// Runs <paramref name="computation" /> on a trampoline that carries the ambient value across its stack hops, unless
/// it already runs on one.
let carryAmbient (computation: Async<'value>) : Async<'value> =
    withTrampoline (fun () -> AmbientTrampoline()) computation

/// Starts work at once, on a trampoline that carries the ambient value, then restores the caller's ambient value.
let startImmediate (computation: Async<unit>) (cancellationToken: CancellationToken option) : unit =
    preserveAmbient (fun () ->
        match cancellationToken with
        | Some token -> Async.StartImmediate(carryAmbient computation, token)
        | None -> Async.StartImmediate(carryAmbient computation))
#endif

/// Converts a raw async operation into an execution, mapping its produced value into an exit outcome. Thrown
/// exceptions are not caught; they propagate as a faulted execution for the caller to handle (typically with
/// <c>tryExecution</c>).
/// <remarks>
/// Kept fully gated rather than sharing <c>execution { }</c>: <c>task { }</c>'s built-in support for binding a
/// bare <c>Async&lt;'a&gt;</c> observes <c>Async.DefaultCancellationToken</c>, not the token this primitive was
/// given, which would silently drop cancellation for every caller. <c>Async.StartAsTask</c> is used instead so
/// the supplied token is the one actually observed.
/// </remarks>
let executionOfAsyncUnguarded
    (cancellationToken: CancellationToken)
    (mapResult: 'value -> Exit<'v, 'e>)
    (operation: Async<'value>)
    : Execution<'v, 'e> =
#if FABLE_COMPILER
    async {
        // A foreign async resumes from callbacks this module does not control.
        let captured = captureAmbient ()
        let! value = operation
        restoreAmbient captured
        return mapResult value
    }
#else
    ValueTask<Exit<'v, 'e>>(
        task {
            let! value = Async.StartAsTask(operation, cancellationToken = cancellationToken)
            return mapResult value
        })
#endif

/// Converts an execution into a plain <c>Async</c>, for platform-neutral callers such as <c>Flow.ToAsync</c>.
let executionToAsync (execution: Execution<'value, 'error>) : Async<Exit<'value, 'error>> =
#if FABLE_COMPILER
    execution
#else
    execution.AsTask() |> Async.AwaitTask
#endif

/// Converts a raw async operation that already produces an exit outcome into an execution.
/// <remarks>Kept fully gated for the same reason as <c>executionOfAsyncUnguarded</c>.</remarks>
let executionOfAsyncExit
    (cancellationToken: CancellationToken)
    (operation: Async<Exit<'value, 'error>>)
    : Execution<'value, 'error> =
#if FABLE_COMPILER
    async {
        // A foreign async resumes from callbacks this module does not control.
        let captured = captureAmbient ()
        let! exit = operation
        restoreAmbient captured
        return exit
    }
#else
    ValueTask<Exit<'value, 'error>>(Async.StartAsTask(operation, cancellationToken = cancellationToken))
#endif

// ---------------------------------------------------------------------------------------------
// Deed: a bare, unit-producing awaitable used for finalizers and scope cleanup.
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// A bare awaitable side effect with no result value, used for finalizers and scope cleanup.
type Deed = Async<unit>
#else
/// A bare awaitable side effect with no result value, used for finalizers and scope cleanup.
type Deed = Task
#endif

/// A finalizer registered with a <see cref="T:Axial.Scope" />.
type Finalizer = CancellationToken -> Deed

/// An already-completed deed.
let completedDeed () : Deed =
#if FABLE_COMPILER
    async.Return()
#else
    Task.CompletedTask
#endif

/// Wraps an async-disposable resource's disposal as a deed.
let disposeAsyncDeed (resource: IAsyncDisposable) : Deed =
#if FABLE_COMPILER
    ignore resource
    async.Return()
#else
    resource.DisposeAsync().AsTask()
#endif

/// Runs a scope's finalizers in reverse registration order, collecting and re-raising any failures as a single
/// exception or an <see cref="T:System.AggregateException" />.
let runFinalizers (finalizers: Finalizer[]) (cancellationToken: CancellationToken) : Deed =
    // Most scopes close empty (a race loser, a parallel branch that acquired nothing): skip the state machine.
    if finalizers.Length = 0 then
        completedDeed ()
#if !FABLE_COMPILER
    // Porting this path to Fable requires a minimised failing Fable test first.
    elif finalizers.Length = 1 then
        try finalizers[0] cancellationToken
        with
        | :? OperationCanceledException as canceled -> task { return raise canceled }
        | error -> Task.FromException(error)
#endif
    else
        execution {
            let errors = ResizeArray<exn>()

            for index = finalizers.Length - 1 downto 0 do
                try
                    do! finalizers[index] cancellationToken
                with error ->
                    errors.Add error

            match errors.Count with
            | 0 -> ()
            | 1 -> raise errors[0]
            | _ -> raise (AggregateException("One or more scope finalizers failed.", errors))
        }

// ---------------------------------------------------------------------------------------------
// Mutual exclusion.
// ---------------------------------------------------------------------------------------------

/// Runs <paramref name="f" /> while holding <paramref name="gate" />. [JS-only assumption] Fable's JavaScript
/// target has no preemption within a single thread, so there is nothing to guard against there and the gate is
/// unused; .NET uses <see cref="T:System.Threading.Monitor" />. A non-JS Fable target with real shared-memory
/// threads (e.g. Fable.Rust) would need this to be a real lock, not a no-op.
let lock (gate: obj) (f: unit -> 'a) : 'a =
#if FABLE_COMPILER
    ignore gate
    f ()
#else
    Monitor.Enter gate

    try
        f ()
    finally
        Monitor.Exit gate
#endif

// ---------------------------------------------------------------------------------------------
// IServiceProvider-backed service resolution (Service.resolve).
// ---------------------------------------------------------------------------------------------

/// Resolves a service from a provider, if the platform supports dynamic resolution at all. Fable erases
/// generics at runtime, so there is no way to ask an <c>IServiceProvider</c> for <c>typeof&lt;'service&gt;</c>
/// there; it always reports no registration.
let resolveService<'service> (provider: IServiceProvider) : 'service option =
#if FABLE_COMPILER
    ignore provider
    None
#else
    match provider.GetService(typeof<'service>) with
    | null -> None
    | service -> Some(unbox<'service> service)
#endif

/// Produces the execution used when a service could not be resolved: either because the platform does not
/// support dynamic resolution at all (Fable), or because the requested service was not registered (.NET).
let serviceResolutionUnavailable<'service, 'error> () : Execution<'service, 'error> =
#if FABLE_COMPILER
    ofExit (
        Exit.Failure(
            Cause.Die(PlatformNotSupportedException("IServiceProvider service resolution is not supported on Fable."))
        )
    )
#else
    ofExit (
        Exit.Failure(
            Cause.Die(
                InvalidOperationException(
                    (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Service {0} was not registered in the IServiceProvider.", typeof<'service>.Name))
                )
            )
        )
    )
#endif

// ---------------------------------------------------------------------------------------------
// Fiber id allocation.
// ---------------------------------------------------------------------------------------------

/// Allocates the next value from a shared counter. [JS-only assumption] Fable's JavaScript target has no
/// preemption within a single thread, so a plain increment is safe there; .NET uses an interlocked increment to
/// stay correct under concurrent fiber creation. A non-JS Fable target with real threads would need an atomic
/// increment here too.
let nextId (counter: int64 ref) : int64 =
#if FABLE_COMPILER
    counter.Value <- counter.Value + 1L
    counter.Value
#else
    Interlocked.Increment(&counter.contents)
#endif

/// Advances a shared cursor and returns its new value, with the same single-thread assumption as <c>nextId</c>.
let nextIndex (counter: int ref) : int =
#if FABLE_COMPILER
    counter.Value <- counter.Value + 1
    counter.Value
#else
    Interlocked.Increment(&counter.contents)
#endif

// ---------------------------------------------------------------------------------------------
// Defect description.
// ---------------------------------------------------------------------------------------------

/// Describes a defect exception for <c>Cause.prettyPrint</c>. Fable does not expose a reliable runtime type name
/// for exceptions, so it falls back to a fixed "Exception" label.
let dieDescription (error: exn) : string =
#if FABLE_COMPILER
    (System.String.Format(Globalization.CultureInfo.InvariantCulture, "Exception: {0}", error.Message))
#else
    (System.String.Format(Globalization.CultureInfo.InvariantCulture, "{0}: {1}", error.GetType().Name, error.Message))
#endif

// ---------------------------------------------------------------------------------------------
// Ambient runtime cell (used by RuntimeState.current/withRuntime).
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// An ambient cell holding the current runtime context. [JS-only assumption] It reads and writes the single ambient
/// slot above, which the resume and start points in this module keep correct across interleaved fibers. A Fable target
/// with real threads would need a per-strand cell instead.
type RuntimeCell<'value>(initial: 'value) =
    do
        if isNull ambientSlot.Value then
            ambientSlot.Value <- box initial

    member _.Current
        with get () = unbox<'value> ambientSlot.Value
        and set (value: 'value) = ambientSlot.Value <- box value
#else
/// An ambient cell holding the current runtime context. .NET uses <see cref="T:System.Threading.AsyncLocal`1" />
/// so the value flows correctly across async continuations without leaking between concurrent fibers.
type RuntimeCell<'value> =
    { Current: AsyncLocal<'value> }
#endif

/// Creates a new ambient runtime cell seeded with the supplied default value.
let newCell (initial: 'value) : RuntimeCell<'value> =
#if FABLE_COMPILER
    RuntimeCell initial
#else
    let cell = AsyncLocal<'value>()
    cell.Value <- initial
    { Current = cell }
#endif

/// Reads the current value held by the cell, or the supplied default if none has been set (.NET's
/// <c>AsyncLocal</c> reports <c>null</c> outside any <c>withCell</c> scope).
let getCellOrDefault (fallback: unit -> 'value) (cell: RuntimeCell<'value>) : 'value =
#if FABLE_COMPILER
    cell.Current
#else
    match box cell.Current.Value with
    | null -> fallback ()
    | _ -> cell.Current.Value
#endif

/// Runs <paramref name="operation" /> with the cell holding <paramref name="value" />, restoring the previous
/// value once the operation completes (even if it throws).
#if FABLE_COMPILER
let withCell
    (cell: RuntimeCell<'value>)
    (value: 'value)
    (operation: unit -> Async<'result>)
    : Async<'result> =
    async {
        let previous = cell.Current
        cell.Current <- value

        try
            return! operation ()
        finally
            cell.Current <- previous
    }
    |> carryAmbient
#else
let withCell (cell: RuntimeCell<'value>) (value: 'value) (operation: unit -> 'result) : 'result =
    let previous = cell.Current.Value
    cell.Current.Value <- value

    try
        operation ()
    finally
        cell.Current.Value <- previous
#endif

// ---------------------------------------------------------------------------------------------
// Scoped execution: run a body, always close the scope, and combine the two outcomes.
// ---------------------------------------------------------------------------------------------

/// Runs <paramref name="body" />, closes <paramref name="scope" /> regardless of the outcome, and folds the
/// body's result, any exception it raised, and any exception the scope close raised through
/// <paramref name="combine" />. This is the shared execution boundary behind <c>Flow.ToExecution</c>,
/// <c>Flow.runEffect</c>, and <c>Flow.provide</c>.
let inline runScoped
    (closeScope: CancellationToken -> Deed)
    (cancellationToken: CancellationToken)
    (body: unit -> Execution<'value, 'error>)
    (combine: exn option -> exn option -> Exit<'value, 'error> option -> Exit<'value, 'error>)
    : Execution<'value, 'error> =
#if FABLE_COMPILER
    execution {
        let mutable exit: Exit<'value, 'error> option = None
        let mutable executionError: exn option = None

        try
            let! result = body ()
            exit <- Some result
        with error ->
            executionError <- Some error

        let mutable cleanupError: exn option = None

        try
            do! closeScope cancellationToken
        with error ->
            cleanupError <- Some error

        return combine cleanupError executionError exit
    }
    |> ofAwaitable
#else
    let struct (exit, executionError, pending) =
        try
            let current = body ()
            if current.IsCompletedSuccessfully then
                struct (Some current.Result, None, Unchecked.defaultof<_>)
            else
                struct (None, None, current)
        with error ->
            struct (None, Some error, Unchecked.defaultof<_>)

    if exit.IsSome || executionError.IsSome then
        let struct (cleanup, cleanupError) =
            try
                struct (closeScope cancellationToken, None)
            with error ->
                struct (Task.CompletedTask, Some error)

        if cleanup.IsCompletedSuccessfully then
            ofExit (combine cleanupError executionError exit)
        else
            ValueTask<Exit<'value, 'error>>(
                task {
                    let mutable failure = cleanupError
                    try
                        do! cleanup
                    with error ->
                        failure <- Some error
                    return combine failure executionError exit
                })
    else
        // Once the body suspends, keep body and cleanup in one state machine, including when both suspend.
        ValueTask<Exit<'value, 'error>>(
            task {
                let mutable result = None
                let mutable failure = None
                try
                    let! value = pending
                    result <- Some value
                with error ->
                    failure <- Some error

                let mutable cleanupError = None
                try
                    do! closeScope cancellationToken
                with error ->
                    cleanupError <- Some error

                return combine cleanupError failure result
            })
#endif

// ---------------------------------------------------------------------------------------------
// Sleep and timeout.
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
[<Emit("setTimeout($0, $1)")>]
let scheduleTimer (_callback: unit -> unit) (_milliseconds: int) : obj = jsNative

[<Emit("clearTimeout($0)")>]
let cancelTimer (_timer: obj) : unit = jsNative
#endif

#if FABLE_COMPILER
[<Emit("performance.now()")>]
let private performanceNow () : float = jsNative
#endif

/// A monotonic timestamp for measuring elapsed time within this process. It is executor mechanics like the sleep
/// timer, not a wall clock: only differences between two readings are meaningful.
let monotonicNow () : TimeSpan =
#if FABLE_COMPILER
    TimeSpan.FromMilliseconds(performanceNow ())
#else
    // The runtime's own monotonic timer; applications measure durations through IClock.Elapsed.
    let timestamp = System.Diagnostics.Stopwatch.GetTimestamp()
    TimeSpan.FromTicks(int64 (float timestamp * (float TimeSpan.TicksPerSecond / float System.Diagnostics.Stopwatch.Frequency)))
#endif

/// A delay as whole milliseconds, rounded up: both platform timers take whole milliseconds, and rounding down would
/// let a sleep end before its delay, which a fixed-rate schedule would take for a run belonging to the previous tick.
let private timerMilliseconds (delay: TimeSpan) : float =
    if delay <= TimeSpan.Zero then 0.0 else Math.Ceiling delay.TotalMilliseconds

/// The longest single timer either platform accepts (about 24.8 days); longer sleeps wait in pieces of this size.
let private longestTimer = float Int32.MaxValue

/// Suspends for at least the given delay, observing cancellation as an interruption.
let sleepExecution (delay: TimeSpan) (cancellationToken: CancellationToken) : Execution<unit, 'error> =
#if FABLE_COMPILER
    async {
        let! interrupted =
            Async.FromContinuations(fun (onSuccess, onError, onCancel) ->
                let settled = ref false
                let registration: IDisposable option ref = ref None
                let captured = captureAmbient ()

                // Disposing the registration when the timer fires keeps a long-lived token from accumulating one
                // callback per sleep, which a repeating schedule would otherwise do on every tick.
                let settle value =
                    if not settled.Value then
                        settled.Value <- true
                        registration.Value |> Option.iter (fun disposable -> disposable.Dispose())
                        resumeWith captured onSuccess value

                if cancellationToken.IsCancellationRequested then
                    settle true
                else
                    let timer: obj ref = ref null
                    let deadline = monotonicNow () + delay

                    // Wait until the deadline itself, not for a number of timer callbacks: a timer can fire a little
                    // early, and a long sleep needs several timers.
                    let rec wait () =
                        let remaining = timerMilliseconds (deadline - monotonicNow ())

                        if remaining <= 0.0 then
                            settle false
                        else
                            timer.Value <- scheduleTimer wait (int (Math.Min(remaining, longestTimer)))

                    wait ()

                    // Fable's registration is a plain `{ Dispose }` object; its F# type does not expose Dispose.
                    registration.Value <-
                        Some(
                            unbox<IDisposable> (
                                box (
                                    cancellationToken.Register(fun () ->
                                        cancelTimer timer.Value
                                        settle true)
                                )
                            )
                        ))

        return if interrupted then Exit.Failure Cause.Interrupt else Exit.Success()
    }
#else
    ValueTask<Exit<unit, 'error>>(
        task {
            try
                // Wait until the deadline itself, not for a number of timer callbacks: Task.Delay can return up to a
                // millisecond early, and a long sleep needs several delays.
                let deadline = monotonicNow () + delay
                let mutable remaining = timerMilliseconds (deadline - monotonicNow ())

                while remaining > 0.0 do
                    do! Task.Delay(int (Math.Min(remaining, longestTimer)), cancellationToken)
                    remaining <- timerMilliseconds (deadline - monotonicNow ())

                if cancellationToken.IsCancellationRequested then
                    return Exit.Failure Cause.Interrupt
                else
                    return Exit.Success()
            with :? OperationCanceledException ->
                return Exit.Failure Cause.Interrupt
        })
#endif

/// The runtime's time: a monotonic clock and cancellable sleeps. It is executor mechanics, separate from the
/// application clock (<c>IClock</c>) that workflows read through their environment. The runtime context carries one,
/// so tests can replace it with a <c>ManualTime</c> and drive timed behaviour deterministically.
type ITimeSource =
    /// A monotonic timestamp; only differences between readings are meaningful.
    abstract Now: unit -> TimeSpan
    /// Suspends for <paramref name="delay" />, observing cancellation as an interruption.
    abstract Sleep<'error> : delay: TimeSpan * cancellationToken: CancellationToken -> Execution<unit, 'error>

/// Adapts the environment's one clock to the executor's outcome representation.
let timeOfClock (clock: IClock) : ITimeSource =
    { new ITimeSource with
        member _.Now() = clock.Elapsed()
        member _.Sleep(delay, cancellationToken) =
#if FABLE_COMPILER
            async {
                let captured = captureAmbient ()
                try
                    do! clock.Sleep(delay, cancellationToken) |> Async.AwaitTask
                    restoreAmbient captured
                    return Exit.Success()
                with
                // Fable's Promise bridge may surface a cancelled task as a generic Exception. The token is the
                // authority for interruption; a failure while it is live remains a defect.
                | _ when cancellationToken.IsCancellationRequested ->
                    restoreAmbient captured
                    return Exit.Failure Cause.Interrupt
                | error ->
                    restoreAmbient captured
                    return raise error
            }
#else
            ValueTask<Exit<unit, 'error>>(task {
                try
                    do! clock.Sleep(delay, cancellationToken)
                    return Exit.Success()
                with
                | :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                    return Exit.Failure Cause.Interrupt
            })
#endif
    }


/// Cancels <paramref name="target" /> when <paramref name="parent" /> is cancelled. Returns a function that detaches
/// the link once it is no longer needed, so a long-lived parent does not accumulate one callback per call.
let linkTo (parent: CancellationToken) (target: CancellationTokenSource) : unit -> unit =
#if FABLE_COMPILER
    // Fable's registration is a plain `{ Dispose }` object; its F# type does not expose Dispose.
    let registration = unbox<IDisposable> (box (parent.Register(fun () -> target.Cancel())))
    fun () -> registration.Dispose()
#else
    if not parent.CanBeCanceled then
        ignore
    else
        let registration = parent.Register(fun () -> target.Cancel())
        fun () -> registration.Dispose()
#endif

#if FABLE_COMPILER
/// A running branch of a concurrent combinator on Fable: its exit once settled, and a way to be told of it.
/// JavaScript runs one callback at a time, so the shared state needs no lock.
type private Branch<'value, 'error> =
    { Settled: unit -> Exit<'value, 'error> option
      OnSettled: (Exit<'value, 'error> -> unit) -> unit }

/// Starts an execution at once. An exception it raises settles the branch with the same token-aware cause as the
/// other Fable boundaries: requested cancellation is an interruption, anything else is a defect.
let private startBranch (operation: CancellationToken -> Execution<'value, 'error>) (token: CancellationToken) =
    let finished: Exit<'value, 'error> option ref = ref None
    let waiters: (Exit<'value, 'error> -> unit) list ref = ref []

    startImmediate
        (async {
            let! exit =
                async {
                    try
                        return! operation token
                    with error ->
                        return Exit.Failure(causeOfThrown token error)
                }

            finished.Value <- Some exit
            let pending = List.rev waiters.Value
            waiters.Value <- []

            for waiter in pending do
                preserveAmbient (fun () -> waiter exit)
        })
        None

    { Settled = fun () -> finished.Value
      OnSettled =
        fun waiter ->
            match finished.Value with
            | Some exit -> waiter exit
            | None -> waiters.Value <- waiter :: waiters.Value }

let private awaitBranch (branch: Branch<'value, 'error>) : Async<Exit<'value, 'error>> =
    Async.FromContinuations(fun (resolve, _, _) -> branch.OnSettled(resumeWith (captureAmbient ()) resolve))

/// Waits for whichever of two branches settles first.
let private awaitFirst (left: Branch<'left, 'error>) (right: Branch<'right, 'error>) =
    Async.FromContinuations(fun (resolve, _, _) ->
        let decided = ref false
        let captured = captureAmbient ()

        let decide choice =
            if not decided.Value then
                decided.Value <- true
                resumeWith captured resolve choice

        left.OnSettled(Choice1Of2 >> decide)
        right.OnSettled(Choice2Of2 >> decide))

/// A cancellation source for one branch, cancelled when the enclosing execution is, and a function that detaches
/// it from the enclosing execution once the branch no longer needs that.
let private branchSource (parent: CancellationToken) =
    let source = new CancellationTokenSource()
    source, linkTo parent source
#endif

/// Runs <paramref name="operation" />, racing it against a timeout of <paramref name="after" />. Falls back to
/// <paramref name="onTimeout" /> if the timeout wins, after handing the interrupted operation's outcome to
/// <paramref name="onDiscarded" />: its exit, or the exception its task escaped with. This is the shared implementation behind
/// <c>Flow.timeout</c>, <c>timeoutToOk</c>, <c>timeoutToError</c>, and <c>timeoutWith</c>, which differ
/// only in what they do when the timeout fires.
let timeoutExecution
    (time: ITimeSource)
    (after: TimeSpan)
    (operation: CancellationToken -> Execution<'value, 'error>)
    (cancellationToken: CancellationToken)
    (onDiscarded: Result<Exit<'value, 'error>, exn> -> unit)
    (onTimeout: unit -> Execution<'value, 'error>)
    : Execution<'value, 'error> =
#if FABLE_COMPILER
    // The operation and the timer race on the supplied clock; the loser of a timeout is interrupted and
    // awaited, as on .NET.
    async {
        let operationSource, unlink = branchSource cancellationToken
        let timerSource = new CancellationTokenSource()
        let operation = startBranch operation operationSource.Token
        operation.OnSettled(fun _ -> timerSource.Cancel())

        match operation.Settled() with
        | Some exit ->
            unlink ()
            return exit
        | None ->
            let! timer = time.Sleep<unit>(after, timerSource.Token)

            match timer, operation.Settled() with
            | _, Some exit ->
                unlink ()
                return exit
            | Exit.Success(), None ->
                operationSource.Cancel()
                // The losing operation's exit is dropped here and can never be observed by anyone else,
                // so hand it to the caller for unobserved-defect reporting before discarding it.
                let! discarded = awaitBranch operation
                unlink ()
                onDiscarded (Ok discarded)
                return! onTimeout ()
            | Exit.Failure _, None ->
                let! exit = awaitBranch operation
                unlink ()
                return exit
    }
#else
    ValueTask<Exit<'value, 'error>>(
        task {
            let timeoutSource = CancellationTokenSource.CreateLinkedTokenSource cancellationToken
            try
                let timerSource = new CancellationTokenSource()
                try
                    let running = (operation timeoutSource.Token).AsTask()
                    let timeoutTask = (time.Sleep<unit>(after, timerSource.Token)).AsTask() :> Task
                    let! completed = Task.WhenAny([| running :> Task; timeoutTask |])

                    if not (obj.ReferenceEquals(completed, timeoutTask)) then
                        timerSource.Cancel()

                    if obj.ReferenceEquals(completed, timeoutTask) then
                        timeoutSource.Cancel()
                        // The losing operation's exit is dropped here and can never be observed by anyone else,
                        // so hand it to the caller for unobserved-defect reporting before discarding it.
                        try
                            let! discarded = running
                            onDiscarded (Ok discarded)
                        with
                        // Cancellation of the raw task is the timeout's requested interruption, not a defect.
                        | :? OperationCanceledException when running.IsCanceled -> ()
                        | error -> onDiscarded (Error error)
                        return! onTimeout ()
                    else
                        return! running
                finally
                    timerSource.Dispose()
            finally
                timeoutSource.Dispose()
        })
#endif

// ---------------------------------------------------------------------------------------------
// Parallel composition: zipPar (fail-fast, cancels the loser) and race.
// ---------------------------------------------------------------------------------------------

/// The exit of a zipPar whose first settled side failed with <paramref name="first" /> and cancelled the other, which
/// then settled with <paramref name="other" />. The other side's interruption is that cancellation, so it is dropped.
/// A first failure that is itself an interruption came from the shared cancellation (a failure elsewhere in the same
/// sequencePar, which may reach this zipPar before the failure itself does), so it gives way to a real failure.
let private failedAfterCancel
    (leftFirst: bool)
    (first: Cause<'error>)
    (other: Exit<'other, 'error>)
    : Exit<'value, 'error> =
    match first, other with
    | _, Exit.Success _
    | _, Exit.Failure Cause.Interrupt -> Exit.Failure first
    | Cause.Interrupt, Exit.Failure otherCause -> Exit.Failure otherCause
    | _, Exit.Failure otherCause ->
        Exit.Failure(if leftFirst then Cause.Both(first, otherCause) else Cause.Both(otherCause, first))

#if !FABLE_COMPILER
/// Starts <paramref name="operation" />, returning a synchronous exception instead of raising it.
let private startOperation
    (operation: CancellationToken -> Execution<'value, 'error>)
    (cancellationToken: CancellationToken)
    : Result<Execution<'value, 'error>, exn> =
    try
        Ok(operation cancellationToken)
    with error ->
        Error error

let private faultedExecution (error: exn) : Execution<'value, 'error> =
    ValueTask<Exit<'value, 'error>>(Task.FromException<Exit<'value, 'error>> error)

/// The exit of a zipPar branch awaited after the other one failed and cancelled the shared source. An exception it
/// faults with is classified against that source, so the cancellation zipPar requested stays an interruption.
let private settleAfterCancel (cts: CancellationTokenSource) (branch: Task<Exit<'value, 'error>>) : Task<Exit<'value, 'error>> =
    task {
        try
            return! branch
        with error ->
            return Exit.Failure(causeOfThrown cts.Token error)
    }

/// The outcome of a zipPar whose first settled branch faulted with an exception instead of settling with an exit:
/// the other branch was cancelled and has settled with <paramref name="other" />. The exception keeps its channel
/// (as when a branch throws synchronously), so an enclosing try/with still sees it, unless the other branch failed
/// for a reason of its own: then both are returned as causes, the exception as Die, so neither is lost.
let private faultedAfterCancel
    (requestedCancellation: bool)
    (leftFirst: bool)
    (faulted: Task<Exit<'first, 'error>>)
    (other: Exit<'other, 'error>)
    : Exit<'value, 'error> =
    match other with
    | Exit.Success _
    | Exit.Failure Cause.Interrupt ->
        // The task has completed; this rethrows its fault with the original stack trace.
        faulted.GetAwaiter().GetResult() |> ignore
        Unchecked.defaultof<Exit<'value, 'error>>
    | Exit.Failure otherCause ->
        if faulted.IsCanceled && requestedCancellation then
            // The shared source was already cancelled before this branch settled: the cancellation was requested.
            Exit.Failure otherCause
        else
            let error =
                match faulted.Exception with
                | null -> OperationCanceledException() :> exn
                | aggregate when aggregate.InnerExceptions.Count = 1 -> aggregate.InnerExceptions[0]
                | aggregate -> aggregate :> exn

            let first = Cause.Die error
            Exit.Failure(if leftFirst then Cause.Both(first, otherCause) else Cause.Both(otherCause, first))

/// The asynchronous half of <c>zipParExecution</c>: waits for the first branch to settle, cancels the other on
/// failure, and combines the exits. A branch that faults (user code threw after an await) counts as a failure too:
/// the other branch is cancelled and awaited before the fault is passed on, so it is never left running.
let private awaitBoth
    (cts: CancellationTokenSource)
    (leftRun: Execution<'left, 'error>)
    (rightRun: Execution<'right, 'error>)
    : Execution<'left * 'right, 'error> =
    ValueTask<Exit<'left * 'right, 'error>>(
        task {
            let leftFiberTask = leftRun.AsTask()
            let rightFiberTask = rightRun.AsTask()

            let! completed = Task.WhenAny(leftFiberTask, rightFiberTask)

            if obj.ReferenceEquals(completed, leftFiberTask) then
                if not leftFiberTask.IsCompletedSuccessfully then
                    let requestedCancellation = cts.IsCancellationRequested
                    cts.Cancel()
                    let! rightExit = settleAfterCancel cts rightFiberTask
                    return faultedAfterCancel requestedCancellation true leftFiberTask rightExit
                else
                    match leftFiberTask.Result with
                    | Exit.Failure cause ->
                        cts.Cancel()
                        let! rightExit = settleAfterCancel cts rightFiberTask
                        return failedAfterCancel true cause rightExit
                    | Exit.Success leftValue ->
                        let! rightExit = rightFiberTask

                        return
                            match rightExit with
                            | Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                            | Exit.Failure cause -> Exit.Failure cause
            else if not rightFiberTask.IsCompletedSuccessfully then
                let requestedCancellation = cts.IsCancellationRequested
                cts.Cancel()
                let! leftExit = settleAfterCancel cts leftFiberTask
                return faultedAfterCancel requestedCancellation false rightFiberTask leftExit
            else
                match rightFiberTask.Result with
                | Exit.Failure cause ->
                    cts.Cancel()
                    let! leftExit = settleAfterCancel cts leftFiberTask
                    return failedAfterCancel false cause leftExit
                | Exit.Success rightValue ->
                    let! leftExit = leftFiberTask

                    return
                        match leftExit with
                        | Exit.Success leftValue -> Exit.Success(leftValue, rightValue)
                        | Exit.Failure cause -> Exit.Failure cause
        })

#endif
#if !FABLE_COMPILER
/// The right operation threw while starting, after the left one had started: cancels, awaits the left branch (so it
/// is interrupted and has released before the outcome is observed, and its defect is combined) and faults.
let private rightStartFaulted
    (cts: CancellationTokenSource)
    (leftRun: Execution<'left, 'error>)
    (error: exn)
    : Execution<'left * 'right, 'error> =
    cts.Cancel()

    ValueTask<Exit<'left * 'right, 'error>>(
        task {
            let! leftExit = settleAfterCancel cts (leftRun.AsTask())
            return faultedAfterCancel false false (Task.FromException<Exit<'right, 'error>>(error)) leftExit
        })

#endif
/// Runs two operations concurrently under <paramref name="source" />, cancelling it as soon as one of them fails,
/// and folds their exits with <paramref name="chooseParallel" /> (both settled) or <c>failedAfterCancel</c> (one
/// failed and cancelled the other). The caller owns <paramref name="source" />: nested calls that share it cancel one
/// another, and the caller detaches it from its own token once they have all settled.
let zipParExecution
    (leftOp: CancellationToken -> Execution<'left, 'error>)
    (rightOp: CancellationToken -> Execution<'right, 'error>)
    (source: CancellationTokenSource)
    (chooseParallel: Exit<'left, 'error> -> Exit<'right, 'error> -> Exit<'left * 'right, 'error>)
    : Execution<'left * 'right, 'error> =
#if FABLE_COMPILER
    // Fail-fast, as on .NET: the first failure cancels the other branch, which is awaited before combining.
    async {
        let left = startBranch leftOp source.Token
        let right = startBranch rightOp source.Token
        let! first = awaitFirst left right

        match first with
        | Choice1Of2(Exit.Failure cause) ->
            source.Cancel()
            let! rightExit = awaitBranch right
            return failedAfterCancel true cause rightExit
        | Choice2Of2(Exit.Failure cause) ->
            source.Cancel()
            let! leftExit = awaitBranch left
            return failedAfterCancel false cause leftExit
        | Choice1Of2 leftExit ->
            let! rightExit = awaitBranch right
            return chooseParallel leftExit rightExit
        | Choice2Of2 rightExit ->
            let! leftExit = awaitBranch left
            return chooseParallel leftExit rightExit
    }
#else
    let cts = source

    // The operations start outside the task builder so that branches which complete synchronously are combined
    // without allocating one. A throwing operation faults the result and, like a failure, cancels the other one; a
    // throwing left operation leaves the right one unstarted.
    match startOperation leftOp cts.Token with
    | Error error ->
        cts.Cancel()
        faultedExecution error
    | Ok leftRun ->
        match startOperation rightOp cts.Token with
        | Error error -> rightStartFaulted cts leftRun error
        | Ok rightRun when leftRun.IsCompletedSuccessfully && rightRun.IsCompletedSuccessfully ->
            // Both settled: the left exit counts as the first, as Task.WhenAny would report it.
            let exit =
                match leftRun.Result, rightRun.Result with
                | Exit.Failure cause, rightExit ->
                    cts.Cancel()
                    failedAfterCancel true cause rightExit
                | Exit.Success leftValue, Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                | Exit.Success _, Exit.Failure cause -> Exit.Failure cause

            ValueTask<Exit<'left * 'right, 'error>>(exit)
        | Ok rightRun -> awaitBoth cts leftRun rightRun
#endif

/// Unit-specialized parallel composition. Synchronously successful branches avoid constructing a tuple exit and a
/// mapping continuation at every internal node of sequencePar's balanced tree.
let zipParUnitExecution
    (leftOp: CancellationToken -> Execution<unit, 'error>)
    (rightOp: CancellationToken -> Execution<unit, 'error>)
    (source: CancellationTokenSource)
    (chooseParallel: Exit<unit, 'error> -> Exit<unit, 'error> -> Exit<unit * unit, 'error>)
    : Execution<unit, 'error> =
#if FABLE_COMPILER
    async {
        let! exit = zipParExecution leftOp rightOp source chooseParallel
        return match exit with Exit.Success _ -> Exit.Success() | Exit.Failure cause -> Exit.Failure cause
    }
#else
    match startOperation leftOp source.Token with
    | Error error ->
        source.Cancel()
        faultedExecution error
    | Ok leftRun ->
        match startOperation rightOp source.Token with
        | Error error ->
            ValueTask<Exit<unit, 'error>>(
                task {
                    let! exit = rightStartFaulted source leftRun error
                    return match exit with Exit.Success _ -> Exit.Success() | Exit.Failure cause -> Exit.Failure cause
                })
        | Ok rightRun when leftRun.IsCompletedSuccessfully && rightRun.IsCompletedSuccessfully ->
            match leftRun.Result, rightRun.Result with
            | Exit.Failure cause, rightExit ->
                source.Cancel()
                match failedAfterCancel true cause rightExit with
                | Exit.Failure combined -> ValueTask<Exit<unit, 'error>>(Exit.Failure combined)
                | Exit.Success _ -> ValueTask<Exit<unit, 'error>>(Exit.Success())
            | Exit.Success _, Exit.Success _ -> ValueTask<Exit<unit, 'error>>(Exit.Success())
            | Exit.Success _, Exit.Failure cause -> ValueTask<Exit<unit, 'error>>(Exit.Failure cause)
        | Ok rightRun ->
            ValueTask<Exit<unit, 'error>>(
                task {
                    let! exit = zipParExecution (fun _ -> leftRun) (fun _ -> rightRun) source chooseParallel
                    return match exit with Exit.Success _ -> Exit.Success() | Exit.Failure cause -> Exit.Failure cause
                })
#endif

// ---------------------------------------------------------------------------------------------
// Fail-first parallel composition (flow { and! }): like zipPar, but the first failure wins and a
// sibling's typed failure is dropped while its defects are preserved.
// ---------------------------------------------------------------------------------------------

/// <paramref name="first" /> beside every defect of the sibling's cause; the sibling's typed failures are dropped.
/// <c>Cause.defects</c> is compiled after this file.
let private keepDefects (first: Cause<'error>) (sibling: Cause<'error>) : Cause<'error> =
    let rec defects cause =
        match cause with
        | Cause.Fail _
        | Cause.Interrupt -> []
        | Cause.Die error -> [ error ]
        | Cause.Then(left, right)
        | Cause.Both(left, right) -> defects left @ defects right
        | Cause.Traced(inner, _) -> defects inner

    defects sibling |> List.fold (fun cause error -> Cause.Both(cause, Cause.Die error)) first

/// The exit of a fail-first zipPar whose first settled side failed with <paramref name="first" /> and cancelled the
/// other, which then settled with <paramref name="other" />. A first interruption gives way to a real sibling failure
/// (the shared source was cancelled by a failure elsewhere); otherwise the first failure wins, any sibling defect
/// is kept, and <paramref name="dropped" /> gets the sibling's cause.
let private failedAfterCancelFirst
    (dropped: Cause<'error> -> unit)
    (first: Cause<'error>)
    (other: Exit<'other, 'error>)
    : Exit<'value, 'error> =
    match first, other with
    | _, Exit.Success _
    | _, Exit.Failure Cause.Interrupt -> Exit.Failure first
    | Cause.Interrupt, Exit.Failure otherCause -> Exit.Failure otherCause
    | _, Exit.Failure otherCause ->
        dropped otherCause
        Exit.Failure(keepDefects first otherCause)

#if !FABLE_COMPILER
/// The outcome of a fail-first zipPar whose first settled branch faulted with an exception: the other branch was
/// cancelled and has settled with <paramref name="other" />. The exception keeps its channel, unless the other branch
/// failed for a reason of its own; then the fault's <c>Cause.Die</c> wins and the sibling's defects are kept.
let private faultedAfterCancelFirst
    (dropped: Cause<'error> -> unit)
    (requestedCancellation: bool)
    (faulted: Task<Exit<'first, 'error>>)
    (other: Exit<'other, 'error>)
    : Exit<'value, 'error> =
    match other with
    | Exit.Success _
    | Exit.Failure Cause.Interrupt ->
        // The task has completed; this rethrows its fault with the original stack trace.
        faulted.GetAwaiter().GetResult() |> ignore
        Unchecked.defaultof<Exit<'value, 'error>>
    | Exit.Failure otherCause ->
        if faulted.IsCanceled && requestedCancellation then
            // The shared source was already cancelled before this branch settled: the cancellation was requested.
            Exit.Failure otherCause
        else
            let error =
                match faulted.Exception with
                | null -> OperationCanceledException() :> exn
                | aggregate when aggregate.InnerExceptions.Count = 1 -> aggregate.InnerExceptions[0]
                | aggregate -> aggregate :> exn

            dropped otherCause
            Exit.Failure(keepDefects (Cause.Die error) otherCause)

/// The asynchronous half of <c>zipParFirstExecution</c>: waits for the first branch to settle, cancels the other on
/// failure, and returns the first failure. A branch that faults counts as a failure too.
let private awaitBothFirst
    (dropped: Cause<'error> -> unit)
    (cts: CancellationTokenSource)
    (leftRun: Execution<'left, 'error>)
    (rightRun: Execution<'right, 'error>)
    : Execution<'left * 'right, 'error> =
    ValueTask<Exit<'left * 'right, 'error>>(
        task {
            let leftFiberTask = leftRun.AsTask()
            let rightFiberTask = rightRun.AsTask()

            let! completed = Task.WhenAny(leftFiberTask, rightFiberTask)

            if obj.ReferenceEquals(completed, leftFiberTask) then
                if not leftFiberTask.IsCompletedSuccessfully then
                    let requestedCancellation = cts.IsCancellationRequested
                    cts.Cancel()
                    let! rightExit = settleAfterCancel cts rightFiberTask
                    return faultedAfterCancelFirst dropped requestedCancellation leftFiberTask rightExit
                else
                    match leftFiberTask.Result with
                    | Exit.Failure cause ->
                        cts.Cancel()
                        let! rightExit = settleAfterCancel cts rightFiberTask
                        return failedAfterCancelFirst dropped cause rightExit
                    | Exit.Success leftValue ->
                        let! rightExit = rightFiberTask

                        return
                            match rightExit with
                            | Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                            | Exit.Failure cause -> Exit.Failure cause
            else if not rightFiberTask.IsCompletedSuccessfully then
                let requestedCancellation = cts.IsCancellationRequested
                cts.Cancel()
                let! leftExit = settleAfterCancel cts leftFiberTask
                return faultedAfterCancelFirst dropped requestedCancellation rightFiberTask leftExit
            else
                match rightFiberTask.Result with
                | Exit.Failure cause ->
                    cts.Cancel()
                    let! leftExit = settleAfterCancel cts leftFiberTask
                    return failedAfterCancelFirst dropped cause leftExit
                | Exit.Success rightValue ->
                    let! leftExit = leftFiberTask

                    return
                        match leftExit with
                        | Exit.Success leftValue -> Exit.Success(leftValue, rightValue)
                        | Exit.Failure cause -> Exit.Failure cause
        })

/// The right operation threw while starting, after the left one had started: cancels, awaits the left branch and
/// faults. A sibling's defect is kept.
let private rightStartFaultedFirst
    (dropped: Cause<'error> -> unit)
    (cts: CancellationTokenSource)
    (leftRun: Execution<'left, 'error>)
    (error: exn)
    : Execution<'left * 'right, 'error> =
    cts.Cancel()

    ValueTask<Exit<'left * 'right, 'error>>(
        task {
            let! leftExit = settleAfterCancel cts (leftRun.AsTask())
            return faultedAfterCancelFirst dropped false (Task.FromException<Exit<'right, 'error>>(error)) leftExit
        })
#endif

/// Runs two operations concurrently under <paramref name="source" /> and returns the first failure, cancelling the
/// other branch as soon as one fails. A sibling's cause goes to <paramref name="dropped" /> when its typed failures are
/// left out; its defects are preserved. The caller owns <paramref name="source" />, as with <c>zipParExecution</c>.
let zipParFirstExecution
    (leftOp: CancellationToken -> Execution<'left, 'error>)
    (rightOp: CancellationToken -> Execution<'right, 'error>)
    (source: CancellationTokenSource)
    (dropped: Cause<'error> -> unit)
    : Execution<'left * 'right, 'error> =
#if FABLE_COMPILER
    async {
        let left = startBranch leftOp source.Token
        let right = startBranch rightOp source.Token
        let! first = awaitFirst left right

        match first with
        | Choice1Of2(Exit.Failure cause) ->
            source.Cancel()
            let! rightExit = awaitBranch right
            return failedAfterCancelFirst dropped cause rightExit
        | Choice2Of2(Exit.Failure cause) ->
            source.Cancel()
            let! leftExit = awaitBranch left
            return failedAfterCancelFirst dropped cause leftExit
        | Choice1Of2 leftExit ->
            let! rightExit = awaitBranch right

            return
                match leftExit, rightExit with
                | Exit.Success leftValue, Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                | Exit.Failure cause, _ -> Exit.Failure cause
                | _, Exit.Failure cause -> Exit.Failure cause
        | Choice2Of2 rightExit ->
            let! leftExit = awaitBranch left

            return
                match leftExit, rightExit with
                | Exit.Success leftValue, Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                | Exit.Failure cause, _ -> Exit.Failure cause
                | _, Exit.Failure cause -> Exit.Failure cause
    }
#else
    let cts = source

    // The operations start outside the task builder so that branches which complete synchronously are combined
    // without allocating one. A throwing operation faults the result and, like a failure, cancels the other one.
    match startOperation leftOp cts.Token with
    | Error error ->
        cts.Cancel()
        faultedExecution error
    | Ok leftRun ->
        match startOperation rightOp cts.Token with
        | Error error -> rightStartFaultedFirst dropped cts leftRun error
        | Ok rightRun when leftRun.IsCompletedSuccessfully && rightRun.IsCompletedSuccessfully ->
            // Both settled: the left exit counts as the first, as Task.WhenAny would report it.
            let exit =
                match leftRun.Result, rightRun.Result with
                | Exit.Failure cause, rightExit ->
                    cts.Cancel()
                    failedAfterCancelFirst dropped cause rightExit
                | Exit.Success leftValue, Exit.Success rightValue -> Exit.Success(leftValue, rightValue)
                | Exit.Success _, Exit.Failure cause -> Exit.Failure cause

            ValueTask<Exit<'left * 'right, 'error>>(exit)
        | Ok rightRun -> awaitBothFirst dropped cts leftRun rightRun
#endif

/// Runs two operations concurrently, waits for both regardless of failure (catching any exception either one
/// raises as a defect), and folds their exits with <paramref name="chooseParallel" />. Used by
/// <c>Layer.zipPar</c>, which -- unlike <c>Flow.zipPar</c> -- has no "cancel the loser" behavior because
/// provisioning failures still need their sibling's scope to finish acquiring before either scope can close.
let zipParAllExecution
    (leftOp: unit -> Execution<'left, 'error>)
    (rightOp: unit -> Execution<'right, 'error>)
    (causeOfException: exn -> Cause<'error>)
    (chooseParallel: Exit<'left, 'error> -> Exit<'right, 'error> -> Exit<'left * 'right, 'error>)
    : Execution<'left * 'right, 'error> =
#if FABLE_COMPILER
    let runBranch (op: unit -> Execution<'a, 'error>) =
        async {
            try
                return! op ()
            with error ->
                return Exit.Failure(causeOfException error)
        }

    async {
        let! exits =
            [| async {
                   let! exit = runBranch leftOp
                   return box exit
               }
               async {
                   let! exit = runBranch rightOp
                   return box exit
               } |]
            |> Async.Parallel

        let leftExit = unbox<Exit<'left, 'error>> exits[0]
        let rightExit = unbox<Exit<'right, 'error>> exits[1]
        return chooseParallel leftExit rightExit
    }
#else
    ValueTask<Exit<'left * 'right, 'error>>(
        task {
            let runBranch (op: unit -> Execution<'a, 'error>) =
                task {
                    try
                        return! (op ()).AsTask()
                    with error ->
                        return Exit.Failure(causeOfException error)
                }

            let leftTask = runBranch leftOp
            let rightTask = runBranch rightOp

            do! Task.WhenAll(leftTask :> Task, rightTask :> Task)

            return chooseParallel leftTask.Result rightTask.Result
        })
#endif

#if !FABLE_COMPILER
/// Awaits a race loser and reports its outcome without allowing a faulted task to bypass structured settlement.
let private awaitRaceLoser
    (losing: Task<Exit<'value, 'error>>)
    (onLoserSettled: Result<Exit<'value, 'error> option, exn> -> unit)
    : Task =
    task {
        try
            let! exit = losing
            onLoserSettled (Ok(Some exit))
        with
        | :? OperationCanceledException when losing.IsCanceled -> onLoserSettled (Ok None)
        // Report a raw losing task fault separately from its Exit so settlement retains the selected winner.
        | error -> onLoserSettled (Error error)
    }

/// Settles a race whose winner has already completed: cancels and awaits the loser before returning the winner.
let private decideRace
    (cts: CancellationTokenSource)
    (unlink: unit -> unit)
    (leftWon: bool)
    (winner: Execution<'value, 'error>)
    (loser: Execution<'value, 'error>)
    (onDecided: bool -> unit)
    (onLoserSettled: Result<Exit<'value, 'error> option, exn> -> unit)
    : Execution<'value, 'error> =
    cts.Cancel()
    unlink ()
    onDecided leftWon

    if loser.IsCompletedSuccessfully then
        onLoserSettled (Ok(Some loser.Result))
        ValueTask<Exit<'value, 'error>>(winner.Result)
    else
        ValueTask<Exit<'value, 'error>>(
            task {
                do! awaitRaceLoser (loser.AsTask()) onLoserSettled
                return winner.Result
            })

/// The asynchronous half of <c>raceExecution</c>: waits for the first operation to settle, then cancels the other.
let private awaitRace
    (cts: CancellationTokenSource)
    (unlink: unit -> unit)
    (leftRun: Execution<'value, 'error>)
    (rightRun: Execution<'value, 'error>)
    (onDecided: bool -> unit)
    (onLoserSettled: Result<Exit<'value, 'error> option, exn> -> unit)
    : Execution<'value, 'error> =
    ValueTask<Exit<'value, 'error>>(
        task {
            let leftFiberTask = leftRun.AsTask()
            let rightFiberTask = rightRun.AsTask()

            let! completed = Task.WhenAny(leftFiberTask, rightFiberTask)
            cts.Cancel()
            unlink ()

            let leftWon = obj.ReferenceEquals(completed, leftFiberTask)
            onDecided leftWon
            do! awaitRaceLoser (if leftWon then rightFiberTask else leftFiberTask) onLoserSettled

            return completed.GetAwaiter().GetResult()
        })

#endif
/// Runs two operations concurrently and returns whichever settles first, cancelling and awaiting the loser.
/// <paramref name="onDecided" /> is told whether the left operation won before the loser is awaited.
/// <paramref name="onLoserSettled" /> is called before the race returns, with the loser's exit (None for a canceled
/// raw task) or an escaped task fault; faults are reported as unobserved without replacing the selected winner.
let raceExecution
    (leftOp: CancellationToken -> Execution<'value, 'error>)
    (rightOp: CancellationToken -> Execution<'value, 'error>)
    (cancellationToken: CancellationToken)
    (onDecided: bool -> unit)
    (onLoserSettled: Result<Exit<'value, 'error> option, exn> -> unit)
    : Execution<'value, 'error> =
#if FABLE_COMPILER
    async {
        let leftSource, unlinkLeft = branchSource cancellationToken
        let rightSource, unlinkRight = branchSource cancellationToken
        let left = startBranch leftOp leftSource.Token
        let right = startBranch rightOp rightSource.Token
        let! first = awaitFirst left right
        // Once decided, the winner has settled and the loser is cancelled: neither needs the caller's token.
        unlinkLeft ()
        unlinkRight ()

        match first with
        | Choice1Of2 exit ->
            rightSource.Cancel()
            onDecided true
            let! loserExit = awaitBranch right
            onLoserSettled (Ok(Some loserExit))
            return exit
        | Choice2Of2 exit ->
            leftSource.Cancel()
            onDecided false
            let! loserExit = awaitBranch left
            onLoserSettled (Ok(Some loserExit))
            return exit
    }
#else
    // Not CreateLinkedTokenSource: the link to the caller's token is detached as soon as the race is decided, while
    // the source stays usable by a loser that is still running.
    let cts = new CancellationTokenSource()
    let unlink = linkTo cancellationToken cts

    // As in zipParExecution, the operations start outside the task builder so that a winner that has already
    // settled is returned without allocating one. Task.WhenAny reports the left operation first when both have
    // settled, so the right one wins synchronously only while the left one is still running.
    match startOperation leftOp cts.Token with
    | Error error ->
        unlink ()
        faultedExecution error
    | Ok leftRun ->
        match startOperation rightOp cts.Token with
        | Error error ->
            cts.Cancel()
            unlink ()
            onDecided false

            ValueTask<Exit<'value, 'error>>(
                task {
                    do! awaitRaceLoser (leftRun.AsTask()) onLoserSettled
                    return raise error
                })
        | Ok rightRun when leftRun.IsCompletedSuccessfully ->
            decideRace cts unlink true leftRun rightRun onDecided onLoserSettled
        | Ok rightRun when not leftRun.IsCompleted && rightRun.IsCompletedSuccessfully ->
            decideRace cts unlink false rightRun leftRun onDecided onLoserSettled
        | Ok rightRun -> awaitRace cts unlink leftRun rightRun onDecided onLoserSettled
#endif

// ---------------------------------------------------------------------------------------------
// Fibers: fork, join, interrupt.
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// The platform's handle for awaiting a forked fiber's outcome.
type ExitTask<'value, 'error> = Async<Exit<'value, 'error>>
#else
/// The platform's handle for awaiting a forked fiber's outcome.
type ExitTask<'value, 'error> = Task<Exit<'value, 'error>>
#endif

/// Starts <paramref name="run" /> as hot, detached work and returns both a cancellation source that requests its
/// interruption and a handle that completes with its final exit. <paramref name="onSettled" /> is invoked with
/// the fiber's terminal status and exit once <paramref name="run" /> settles (including when it throws), so the
/// caller can update fiber metadata and notify lifecycle observers.
let startFiber
    (parentCancellationToken: CancellationToken)
    (onSettled: FiberStatus -> Exit<'value, 'error> -> unit)
    (run: CancellationToken -> Execution<'value, 'error>)
    : CancellationTokenSource * ExitTask<'value, 'error> =
    // A local mirror of Cause.isInterrupted (defined later, in Core.fs) so this file does not need to
    // depend on modules compiled after it.
    let rec isInterruptedCause (cause: Cause<'error>) : bool =
        match cause with
        | Cause.Interrupt -> true
        | Cause.Then(left, right)
        | Cause.Both(left, right) -> isInterruptedCause left || isInterruptedCause right
        | Cause.Traced(inner, _) -> isInterruptedCause inner
        | Cause.Fail _
        | Cause.Die _ -> false

    let statusFromExit (exit: Exit<'value, 'error>) =
        match exit with
        | Exit.Success _ -> FiberStatus.Succeeded
        | Exit.Failure cause when isInterruptedCause cause -> FiberStatus.Interrupted
        | Exit.Failure _ -> FiberStatus.Failed

#if FABLE_COMPILER
    // Fable has no cooperative CancellationTokenSource linking, so a forked fiber gets an independent source.
    // Fable does not support Async.RunSynchronously, so the fiber's completion is published through a
    // hand-rolled rendezvous cell (mirroring the Signal type below) rather than Async.StartChild.
    let cts = new CancellationTokenSource()

    let mutable settled: Exit<'value, 'error> option = None
    let mutable waiters: (Exit<'value, 'error> -> unit) list = []

    let settle (exit: Exit<'value, 'error>) =
        if settled.IsNone then
            settled <- Some exit
            let toNotify = List.rev waiters
            waiters <- []

            for waiter in toNotify do
                waiter exit

    startImmediate
        (async {
            try
                let! exit = run cts.Token
                onSettled (statusFromExit exit) exit
                settle exit
            with error ->
                let exit = Exit.Failure(causeOfThrown cts.Token error)
                onSettled (statusFromExit exit) exit
                settle exit
        })
        None

    ignore parentCancellationToken

    let exitTask =
        async {
            match settled with
            | Some exit -> return exit
            | None ->
                return!
                    Async.FromContinuations(fun (resolve, _, _) ->
                        waiters <- resumeWith (captureAmbient ()) resolve :: waiters)
        }

    cts, exitTask
#else
    // Not CreateLinkedTokenSource: its link stays on the parent token until the source is disposed, and the source
    // must outlive the fiber because interrupting a settled fiber is allowed. The explicit registration is
    // disposed at settle, so a long-lived parent token does not retain every fiber forked under it.
    let cts = new CancellationTokenSource()
    let link = parentCancellationToken.Register(fun () -> cts.Cancel())

    let settle status exit =
        link.Dispose()
        onSettled status exit

    // The fiber starts on the thread pool, so a fiber that never suspends (a CPU-bound loop) cannot hold its parent
    // inside fork: fork always returns as soon as the fiber is started.
    let exitTask =
        Task.Run<Exit<'value, 'error>>(fun () ->
            task {
                try
                    let! exit = (run cts.Token).AsTask()
                    settle (statusFromExit exit) exit
                    return exit
                with error ->
                    let exit = Exit.Failure(causeOfThrown cts.Token error)
                    settle (statusFromExit exit) exit
                    return exit
            })

    cts, exitTask
#endif

/// Awaits a fiber's exit task as an execution.
let joinExitTask (exitTask: ExitTask<'value, 'error>) : Execution<'value, 'error> =
#if FABLE_COMPILER
    exitTask
#else
    ValueTask<Exit<'value, 'error>>(exitTask)
#endif

/// Awaits a fiber's exit task and wraps it as an always-successful execution, used by <c>Fiber.interrupt</c> to
/// report the fiber's final outcome without itself being able to fail.
let awaitExitTaskAsSuccess (exitTask: ExitTask<'value, 'error>) : Execution<Exit<'value, 'error>, 'none> =
    execution {
        let! exit = exitTask
        return Exit.Success exit
    }
    |> ofAwaitable

/// What a fiber's join reports about its wait, so the fiber can tell a consumed outcome from an abandoned wait.
type IExitWaiter =
    /// The join is about to wait for an outcome that is not there yet.
    abstract Waiting: unit -> unit
    /// The join received the outcome.
    abstract Delivered: unit -> unit
    /// The join stopped waiting without the outcome, because the joining flow was interrupted.
    abstract GaveUp: unit -> unit

/// Waits for a fiber's exit and maps it with <paramref name="onExit" />, or stops waiting with an interruption when
/// <paramref name="cancellationToken" /> is cancelled first: interrupting a join stops the wait, not the fiber.
let awaitFiberExit
    (exitTask: ExitTask<'value, 'error>)
    (cancellationToken: CancellationToken)
    (waiter: IExitWaiter)
    (onExit: Exit<'value, 'error> -> Exit<'result, 'resultError>)
    : Execution<'result, 'resultError> =
#if FABLE_COMPILER
    // Fable's tokens have no CanBeCanceled, so every wait registers with its token.
    if cancellationToken.IsCancellationRequested then
        ofExit (Exit.Failure Cause.Interrupt)
    else
        waiter.Waiting()
        async {
            return!
                Async.FromContinuations(fun (resolveContinuation, _, _) ->
                    let settled = ref false
                    let registration: IDisposable option ref = ref None
                    let captured = captureAmbient ()

                    let settle (exit: Exit<'result, 'resultError>) =
                        if not settled.Value then
                            settled.Value <- true
                            registration.Value |> Option.iter (fun disposable -> disposable.Dispose())
                            resumeWith captured resolveContinuation exit

                    startImmediate (async {
                        let! exit = exitTask
                        if not settled.Value then
                            waiter.Delivered()
                            settle (onExit exit)
                    }) None

                    // Fable's registration is a plain `{ Dispose }` object; its F# type does not expose Dispose.
                    let disposable =
                        unbox<IDisposable> (box (cancellationToken.Register(fun () ->
                            if not settled.Value then
                                waiter.GaveUp()
                                settle (Exit.Failure Cause.Interrupt))))

                    if settled.Value then disposable.Dispose() else registration.Value <- Some disposable)
        }
#else
    if exitTask.IsCompleted then
        waiter.Delivered()
        ofExit (onExit exitTask.Result)
    elif cancellationToken.IsCancellationRequested then
        ofExit (Exit.Failure Cause.Interrupt)
    else
        waiter.Waiting()

        ValueTask<Exit<'result, 'resultError>>(
            task {
#if NET
                // WaitAsync is one runtime object; cancellation surfaces as an OperationCanceledException.
                try
                    let! exit = exitTask.WaitAsync cancellationToken
                    waiter.Delivered()
                    return onExit exit
                with :? OperationCanceledException ->
                    if exitTask.IsCompleted then
                        waiter.Delivered()
                        return onExit exitTask.Result
                    else
                        waiter.GaveUp()
                        return Exit.Failure Cause.Interrupt
#else
                let cancellation = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                let registration = cancellationToken.Register(fun () -> cancellation.TrySetResult() |> ignore)

                // try/finally rather than `use`: a task's `use` compiles to TaskBuilderBase.Using, which the
                // FSharp.Core that dotnet fsi loads does not have.
                try
                    let! completed = Task.WhenAny(exitTask :> Task, cancellation.Task :> Task)

                    if obj.ReferenceEquals(completed, exitTask :> Task) || exitTask.IsCompleted then
                        waiter.Delivered()
                        return onExit exitTask.Result
                    else
                        waiter.GaveUp()
                        return Exit.Failure Cause.Interrupt
                finally
                    registration.Dispose()
#endif
            })
#endif

/// Invokes a callback when a fiber settles without consuming its outcome.
let observeExitTask (exitTask: ExitTask<'value, 'error>) (observer: Exit<'value, 'error> -> unit) : unit =
#if FABLE_COMPILER
    startImmediate
        (async {
            let! exit = exitTask
            observer exit
        })
        None
#else
    exitTask.ContinueWith(
        (fun (completed: Task<Exit<'value, 'error>>) -> observer completed.Result),
        Cancellation.never,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default)
    |> ignore
#endif

// ---------------------------------------------------------------------------------------------
// Signal: a single-assignment async rendezvous cell shared by Concurrency.fs (Deferred, Semaphore)
// and State.fs (the STM retry/commit wait).
// ---------------------------------------------------------------------------------------------

#if FABLE_COMPILER
/// A single-assignment async rendezvous cell. [JS-only assumption] Fable's JavaScript target backs this with a
/// resolved-value option plus a list of pending waiter continuations, woken in registration order once the
/// signal resolves. A non-JS Fable target with real threads would need the resolve/register race itself
/// synchronized, not just the waiter list built portably.
type Signal<'value> =
    { mutable Value: 'value option
      mutable Waiters: ('value -> unit) list }
#else
/// One wait for a signal. It completes with <c>true</c> when the signal resolves and <c>false</c> when the wait is
/// cancelled, whichever happens first.
[<AllowNullLiteral; Sealed>]
type SignalWait() =
    inherit TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
    member val Previous: SignalWait = null with get, set
    member val Next: SignalWait = null with get, set

/// A single-assignment async rendezvous cell. Resolving it and cancelling a wait settle the same
/// <see cref="T:Axial.Platform.SignalWait" />, which the waiting fiber awaits directly. <c>Task.WhenAny</c> over two
/// sources that run continuations asynchronously would pass through the thread pool before it returns to the fiber's
/// own scheduler, so a scheduler that decides the order of work would not see that the fiber is ready.
[<Sealed>]
type Signal<'value>() =
    let gate = obj ()
    let mutable value = Unchecked.defaultof<'value>
    let mutable first: SignalWait = null
    let mutable last: SignalWait = null

    [<VolatileField>]
    let mutable isResolved = false

    member _.IsResolved = isResolved

    /// The value, once <c>IsResolved</c>.
    member _.Value = value

    member _.Resolve(result: 'value) : bool =
        let mutable wait: SignalWait = null

        let isFirst =
            lock gate (fun () ->
                if isResolved then
                    false
                else
                    value <- result
                    isResolved <- true
                    true)

        if isFirst then
            // Nobody enters or leaves the list any more.
            wait <- first
            first <- null
            last <- null

            while not (isNull wait) do
                let next = wait.Next
                wait.Previous <- null
                wait.Next <- null
                wait.TrySetResult true |> ignore
                wait <- next

        isFirst

    /// A wait in the order of arrival, or <c>null</c> when the signal has resolved.
    member _.Enter() : SignalWait =
        lock gate (fun () ->
            if isResolved then
                null
            else
                let wait = SignalWait()

                if isNull last then
                    first <- wait
                else
                    wait.Previous <- last
                    last.Next <- wait

                last <- wait
                wait)

    /// Forgets a cancelled wait, so a signal that lives long keeps nothing of it.
    member _.Leave(wait: SignalWait) =
        lock gate (fun () ->
            if not isResolved then
                if isNull wait.Previous then first <- wait.Next else wait.Previous.Next <- wait.Next
                if isNull wait.Next then last <- wait.Previous else wait.Next.Previous <- wait.Previous
                wait.Previous <- null
                wait.Next <- null)
#endif

/// Creates a new, unresolved signal.
let newSignal<'value> () : Signal<'value> =
#if FABLE_COMPILER
    { Value = None; Waiters = [] }
#else
    Signal<'value>()
#endif

/// Resolves the signal with a value. Idempotent: returns <c>true</c> only to the caller that won the race to
/// resolve it first, and wakes every waiter registered so far.
let resolveSignal (signal: Signal<'value>) (value: 'value) : bool =
#if FABLE_COMPILER
    match signal.Value with
    | Some _ -> false
    | None ->
        signal.Value <- Some value
        let waiters = List.rev signal.Waiters
        signal.Waiters <- []

        for waiter in waiters do
            waiter value

        true
#else
    signal.Resolve value
#endif

/// Returns the value if the signal has resolved, otherwise <c>None</c>.
let pollSignal (signal: Signal<'value>) : 'value option =
#if FABLE_COMPILER
    signal.Value
#else
    if signal.IsResolved then Some signal.Value else None
#endif

/// Awaits the signal's value as an execution, observing cancellation as an interruption. Multiple callers may
/// await the same signal concurrently; cancelling one caller's wait does not affect the others or the signal
/// itself.
let awaitSignal (signal: Signal<'value>) (cancellationToken: CancellationToken) : Execution<'value, 'error> =
#if FABLE_COMPILER
    match signal.Value with
    | Some value -> ofExit (Exit.Success value)
    | None ->
        if cancellationToken.IsCancellationRequested then
            ofExit (Exit.Failure Cause.Interrupt)
        else
            async {
                return!
                    Async.FromContinuations(fun (resolveContinuation, _, _) ->
                        let settled = ref false
                        let registration: IDisposable option ref = ref None
                        let captured = captureAmbient ()

                        // Disposing the cancellation registration at settle keeps a long-lived token from
                        // accumulating one callback per wait.
                        let settle (exit: Exit<'value, 'error>) =
                            if not settled.Value then
                                settled.Value <- true
                                registration.Value |> Option.iter (fun disposable -> disposable.Dispose())
                                resumeWith captured resolveContinuation exit

                        // The async can start later than it was built (Fable's async runtime trampolines deep
                        // chains), so the signal may have resolved in between: check again before waiting, or the
                        // wake-up is lost.
                        match signal.Value with
                        | Some value -> settle (Exit.Success value)
                        | None -> signal.Waiters <- (fun value -> settle (Exit.Success value)) :: signal.Waiters

                        // Fable's registration is a plain `{ Dispose }` object; its F# type does not expose Dispose.
                        let disposable =
                            unbox<IDisposable> (box (cancellationToken.Register(fun () -> settle (Exit.Failure Cause.Interrupt))))

                        if settled.Value then disposable.Dispose() else registration.Value <- Some disposable)
            }
#else
    if cancellationToken.IsCancellationRequested then
        ofExit (Exit.Failure Cause.Interrupt)
    else
        let wait = signal.Enter()

        if isNull wait then
            ofExit (Exit.Success signal.Value)
        else
            ValueTask<Exit<'value, 'error>>(
                task {
                    let registration = cancellationToken.Register(fun () -> wait.TrySetResult false |> ignore)

                    try
                        let! isResolved = wait.Task

                        if isResolved then
                            return Exit.Success signal.Value
                        else
                            signal.Leave wait
                            return Exit.Failure Cause.Interrupt
                    finally
                        registration.Dispose()
                })
#endif

/// Awaits the first fiber exit without interrupting the remaining fibers.
let awaitAnyExitTaskAsSuccess
    (exitTasks: ExitTask<'value, 'error> list)
    (cancellationToken: CancellationToken)
    : Execution<int * Exit<'value, 'error>, 'none> =
#if FABLE_COMPILER
    let signal = newSignal ()
    exitTasks
    |> List.iteri (fun index exitTask ->
        startImmediate
            (async {
                let! exit = exitTask
                resolveSignal signal (index, exit) |> ignore
            })
            (Some cancellationToken))
    awaitSignal signal cancellationToken
#else
    ValueTask<Exit<int * Exit<'value, 'error>, 'none>>(task {
        let tasks = List.toArray exitTasks
        let! completed = Task.WhenAny tasks
        let index = Array.findIndex (fun candidate -> obj.ReferenceEquals(candidate, completed)) tasks
        let! exit = completed
        return Exit.Success(index, exit)
    })
#endif

// ---------------------------------------------------------------------------------------------
// Cancellation wiring for operations that must stop on an event without racing a consuming operation.
// ---------------------------------------------------------------------------------------------

/// Cancels <paramref name="target" /> once <paramref name="delay" /> has passed on the supplied clock, unless the
/// returned function is called first.
let cancelAfter (time: ITimeSource) (delay: TimeSpan) (target: CancellationTokenSource) : unit -> unit =
    let timer = new CancellationTokenSource()

    let fire (exit: Exit<unit, unit>) =
        match exit with
        | Exit.Success() -> target.Cancel()
        | Exit.Failure _ -> ()

#if FABLE_COMPILER
    startImmediate
        (async {
            let! exit = time.Sleep<unit>(delay, timer.Token)
            fire exit
        })
        None
#else
    (time.Sleep<unit>(delay, timer.Token))
        .AsTask()
        .ContinueWith((fun (settled: Task<Exit<unit, unit>>) -> fire settled.Result), TaskContinuationOptions.ExecuteSynchronously)
    |> ignore
#endif

    fun () -> timer.Cancel()

/// Runs <paramref name="action" /> once <paramref name="execution" /> settles, whether with an exit or by faulting.
let afterSettled (action: unit -> unit) (execution: Execution<'value, 'error>) : Execution<'value, 'error> =
#if FABLE_COMPILER
    async {
        try
            return! execution
        finally
            action ()
    }
#else
    if execution.IsCompleted then
        action ()
        execution
    else
        ValueTask<Exit<'value, 'error>>(
            task {
                try
                    let! exit = execution
                    return exit
                finally
                    action ()
            }
        )
#endif

/// Runs <paramref name="action" /> once a fiber's exit task has settled.
let whenSettled (exitTask: ExitTask<'value, 'error>) (action: unit -> unit) : unit =
#if FABLE_COMPILER
    startImmediate
        (async {
            let! _ = exitTask
            action ()
        })
        None
#else
    exitTask.ContinueWith((fun (_: Task<Exit<'value, 'error>>) -> action ()), TaskContinuationOptions.ExecuteSynchronously)
    |> ignore
#endif

/// Starts <paramref name="deed" /> without awaiting it, passing any exception it raises to <paramref name="onError" />.
let startDeed (deed: unit -> Deed) (onError: exn -> unit) : unit =
#if FABLE_COMPILER
    startImmediate
        (async {
            try
                do! deed ()
            with error ->
                onError error
        })
        None
#else
    let started =
        try
            deed ()
        with error ->
            Task.FromException error

    if not started.IsCompletedSuccessfully then
        started.ContinueWith(
            (fun (settled: Task) ->
                if settled.IsFaulted then
                    let failure = settled.Exception

                    onError (
                        if failure.InnerExceptions.Count = 1 then
                            failure.InnerExceptions[0]
                        else
                            failure :> exn
                    )),
            TaskContinuationOptions.ExecuteSynchronously)
        |> ignore
#endif

// ---------------------------------------------------------------------------------------------
// Manual time for deterministic tests.
// ---------------------------------------------------------------------------------------------

#if !FABLE_COMPILER
/// Awaits a source of the test clock. Its own options decide where the continuations run.
let awaitSource (signal: TaskCompletionSource<'value>) (cancellationToken: CancellationToken) : Execution<'value, 'error> =
    ValueTask<Exit<'value, 'error>>(
        task {
            if cancellationToken.IsCancellationRequested then
                return Exit.Failure Cause.Interrupt
            else
                let cancellation = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let registration =
                    cancellationToken.Register(fun () -> cancellation.TrySetResult() |> ignore)

                try
                    let! completed = Task.WhenAny(signal.Task :> Task, cancellation.Task :> Task)

                    if obj.ReferenceEquals(completed, signal.Task :> Task) then
                        return Exit.Success signal.Task.Result
                    else
                        return Exit.Failure Cause.Interrupt
                finally
                    registration.Dispose()
        })

/// A time source that moves only when a test advances it. Sleepers wake in deadline order, and a cancelled sleep
/// is forgotten, so <c>Sleepers</c> counts only fibers genuinely waiting on time.
type ManualTime() =
    let gate = obj ()
    let mutable now = TimeSpan.Zero
    let mutable order = 0L
    let sleepers = System.Collections.Generic.List<TimeSpan * int64 * TaskCompletionSource<unit>>()
    // `ManualClock.Changed` shows this source to tests as it is.
    let newChanged () = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable changed = newChanged ()

    /// A signal that resolves whenever a new sleep is registered.
    member _.Changed = lock gate (fun () -> changed)

    /// The sleeper count and the signal for the next registration, read together so a waiter cannot miss a
    /// registration that lands between reading the count and reading the signal.
    member internal _.SleepersAndChanged = lock gate (fun () -> sleepers.Count, changed)

    /// The number of sleeps waiting for time to reach their deadline.
    member _.Sleepers = lock gate (fun () -> sleepers.Count)

    /// The earliest deadline among waiting sleeps.
    member _.NextDeadline =
        lock gate (fun () ->
            if sleepers.Count = 0 then
                None
            else
                Some(sleepers |> Seq.map (fun (deadline, _, _) -> deadline) |> Seq.min))

    /// The last deadline currently registered; later registrations do not extend it.
    member _.LastDeadline =
        lock gate (fun () ->
            if sleepers.Count = 0 then None
            else Some(sleepers |> Seq.map (fun (deadline, _, _) -> deadline) |> Seq.max))

    /// Moves time forward and wakes every sleep whose deadline has been reached, earliest first.
    member _.Advance(by: TimeSpan) =
        if by < TimeSpan.Zero then invalidArg (nameof by) "Clock cannot move backwards."
        let due =
            lock gate (fun () ->
                now <- now + by

                let ready =
                    sleepers
                    |> Seq.filter (fun (deadline, _, _) -> deadline <= now)
                    |> Seq.sortBy (fun (deadline, sequence, _) -> deadline, sequence)
                    |> Seq.toArray

                for entry in ready do
                    sleepers.Remove entry |> ignore

                ready)

        for _, _, signal in due do
            signal.TrySetResult() |> ignore

    /// Moves time to the earliest waiting deadline. Returns <c>false</c> when nothing is waiting.
    member _.AdvanceToNextDeadline() =
        let due =
            lock gate (fun () ->
                if sleepers.Count = 0 then None
                else
                    let deadline = sleepers |> Seq.map (fun (deadline, _, _) -> deadline) |> Seq.min
                    now <- max now deadline
                    let ready =
                        sleepers
                        |> Seq.filter (fun (deadline, _, _) -> deadline <= now)
                        |> Seq.sortBy (fun (deadline, sequence, _) -> deadline, sequence)
                        |> Seq.toArray
                    for entry in ready do sleepers.Remove entry |> ignore
                    Some ready)
        match due with
        | None -> false
        | Some ready ->
            for _, _, signal in ready do signal.TrySetResult() |> ignore
            true

    interface ITimeSource with
        member _.Now() = lock gate (fun () -> now)

        member _.Sleep(delay, cancellationToken) =
            if delay <= TimeSpan.Zero then
                ofExit (Exit.Success())
            else
                // Manual time advances on the test-driver thread. Inline timer continuations before that thread
                // can advance again, so work released by an earlier deadline cannot be overtaken by a later one.
                let signal = TaskCompletionSource<unit>()

                let entry =
                    lock gate (fun () ->
                        let entry = now + delay, order, signal
                        order <- order + 1L
                        sleepers.Add entry
                        let previous = changed
                        changed <- newChanged ()
                        previous.TrySetResult() |> ignore
                        entry)

                cancellationToken.Register(fun () -> lock gate (fun () -> sleepers.Remove entry |> ignore))
                |> ignore

                awaitSource signal cancellationToken
#endif

/// Raw platform constructs that the platform-operation modules expose through a tested service. Keeping them here
/// means the concrete service modules stay free of unsuppressed ambient effects while behaviour is unchanged.
module internal Bridge =
#if !FABLE_COMPILER && !NETSTANDARD2_1
    let timeProviderDelay (provider: TimeProvider) (delay: TimeSpan) (cancellationToken: CancellationToken) : Task =
        Task.Delay(delay, provider, cancellationToken)
#endif

    let newCancellationSource () : CancellationTokenSource =
        new CancellationTokenSource()

    let seededRandom (seed: int) : Random =
        System.Random(seed)

#if FABLE_COMPILER
    [<Emit("(typeof navigator !== 'undefined' && navigator.language) ? navigator.language : (Intl.DateTimeFormat().resolvedOptions().locale || 'en-US')")>]
    let private jsCurrentCultureName () : string = jsNative

    [<Emit("(function (name) { if (name === '') return ''; try { return Intl.getCanonicalLocales(name)[0]; } catch (error) { return null; } })($0)")>]
    let private jsCanonicalCultureName (_name: string) : string = jsNative

    [<Emit("Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'")>]
    let private jsCurrentTimeZoneId () : string = jsNative

    [<Emit("(function (id) { try { new Intl.DateTimeFormat('en-US', { timeZone: id }); return id; } catch (error) { return null; } })($0)")>]
    let private jsCanonicalTimeZoneId (_id: string) : string = jsNative

    [<Emit("(function (culture, value) { return new Intl.NumberFormat(culture === '' ? 'en-US' : culture, { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(value); })($0, $1)")>]
    let private jsFormatNumber (_culture: string) (_value: float) : string = jsNative

    [<Emit("(function (culture, region, value) { var currencies = { US: 'USD', GB: 'GBP', DE: 'EUR', FR: 'EUR', ES: 'EUR', IT: 'EUR', NL: 'EUR', PT: 'EUR', IE: 'EUR', AT: 'EUR', BE: 'EUR', FI: 'EUR', GR: 'EUR', JP: 'JPY', CN: 'CNY', AU: 'AUD', CA: 'CAD', CH: 'CHF', IN: 'INR', BR: 'BRL', RU: 'RUB', KR: 'KRW', MX: 'MXN', NZ: 'NZD', SE: 'SEK', NO: 'NOK', DK: 'DKK', PL: 'PLN', TR: 'TRY', ZA: 'ZAR', SG: 'SGD', HK: 'HKD', TW: 'TWD' }; var currency = currencies[region] || 'USD'; return new Intl.NumberFormat(culture === '' ? 'en-US' : culture, { style: 'currency', currency: currency }).format(value); })($0, $1, $2)")>]
    let private jsFormatCurrency (_culture: string) (_region: string) (_value: float) : string = jsNative

    [<Emit("(function (culture, milliseconds) { return new Intl.DateTimeFormat(culture === '' ? 'en-US' : culture, { timeZone: 'UTC', year: 'numeric', month: 'numeric', day: 'numeric' }).format(new Date(milliseconds)); })($0, $1)")>]
    let private jsFormatDate (_culture: string) (_milliseconds: float) : string = jsNative

    [<Emit("(function (culture, milliseconds) { return new Intl.DateTimeFormat(culture === '' ? 'en-US' : culture, { timeZone: 'UTC', hour: 'numeric', minute: 'numeric' }).format(new Date(milliseconds)); })($0, $1)")>]
    let private jsFormatTime (_culture: string) (_milliseconds: float) : string = jsNative

    [<Emit("(function (culture) { try { return new Intl.Locale(culture === '' ? 'en-US' : culture).maximize().region || 'US'; } catch (error) { return 'US'; } })($0)")>]
    let private jsRegionOf (_culture: string) : string = jsNative

    [<Emit("""(function (zoneId, milliseconds) {
        var date = new Date(milliseconds);
        var parts = new Intl.DateTimeFormat('en-US', { timeZone: zoneId, year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' }).formatToParts(date);
        var value = function (type) { var part = parts.find(function (candidate) { return candidate.type === type; }); return part ? parseInt(part.value, 10) : 0; };
        var wall = Date.UTC(value('year'), value('month') - 1, value('day'), value('hour'), value('minute'), value('second'), date.getUTCMilliseconds());
        return wall - date.getTime();
    })($0, $1)""")>]
    let private jsOffsetMilliseconds (_zoneId: string) (_milliseconds: float) : float = jsNative
#endif

    let currentCultureName () : string =
#if FABLE_COMPILER
        jsCurrentCultureName ()
#else
        System.Globalization.CultureInfo.CurrentCulture.Name
#endif

    let currentTimeZoneId () : string =
#if FABLE_COMPILER
        jsCurrentTimeZoneId ()
#else
        System.TimeZoneInfo.Local.Id
#endif

    let canonicalCultureName (name: string) : string option =
#if FABLE_COMPILER
        Option.ofObj (jsCanonicalCultureName name)
#else
        if String.IsNullOrEmpty name then Some ""
        else
            try
                Some((System.Globalization.CultureInfo.GetCultureInfo name).Name)
            with
            | :? System.Globalization.CultureNotFoundException -> None
            | :? ArgumentException -> None
#endif

    let canonicalTimeZoneId (id: string) : string option =
#if FABLE_COMPILER
        Option.ofObj (jsCanonicalTimeZoneId id)
#else
        try
            Some((System.TimeZoneInfo.FindSystemTimeZoneById id).Id)
        with
        | :? System.TimeZoneNotFoundException -> None
        | :? InvalidTimeZoneException -> None
        | :? ArgumentException -> None
#endif

    let setProcessCulture (name: string) : unit =
#if FABLE_COMPILER
        ignore name
#else
        let culture =
            if String.IsNullOrEmpty name then System.Globalization.CultureInfo.InvariantCulture
            else System.Globalization.CultureInfo.GetCultureInfo name

        System.Globalization.CultureInfo.DefaultThreadCurrentCulture <- culture
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture <- culture
        System.Globalization.CultureInfo.CurrentCulture <- culture
        System.Globalization.CultureInfo.CurrentUICulture <- culture
#endif

    let formatNumber (cultureName: string) (value: float) : string =
#if FABLE_COMPILER
        jsFormatNumber cultureName value
#else
        let culture =
            if String.IsNullOrEmpty cultureName then System.Globalization.CultureInfo.InvariantCulture
            else System.Globalization.CultureInfo.GetCultureInfo cultureName

        value.ToString("N2", culture)
#endif

    let formatCurrency (cultureName: string) (value: decimal) : string =
#if FABLE_COMPILER
        let region = jsRegionOf cultureName
        jsFormatCurrency cultureName region (float value)
#else
        let culture =
            if String.IsNullOrEmpty cultureName then System.Globalization.CultureInfo.InvariantCulture
            else System.Globalization.CultureInfo.GetCultureInfo cultureName

        value.ToString("C", culture)
#endif

    let formatDate (cultureName: string) (instant: DateTimeOffset) : string =
#if FABLE_COMPILER
        jsFormatDate cultureName (float (instant.ToUnixTimeMilliseconds() + int64 instant.Offset.TotalMilliseconds))
#else
        let culture =
            if String.IsNullOrEmpty cultureName then System.Globalization.CultureInfo.InvariantCulture
            else System.Globalization.CultureInfo.GetCultureInfo cultureName

        instant.ToString("d", culture)
#endif

    let formatTime (cultureName: string) (instant: DateTimeOffset) : string =
#if FABLE_COMPILER
        jsFormatTime cultureName (float (instant.ToUnixTimeMilliseconds() + int64 instant.Offset.TotalMilliseconds))
#else
        let culture =
            if String.IsNullOrEmpty cultureName then System.Globalization.CultureInfo.InvariantCulture
            else System.Globalization.CultureInfo.GetCultureInfo cultureName

        instant.ToString("t", culture)
#endif

    let toLocal (zoneId: string) (instant: DateTimeOffset) : DateTimeOffset =
#if FABLE_COMPILER
        if String.Equals(zoneId, "UTC", StringComparison.OrdinalIgnoreCase) then
            instant.ToUniversalTime()
        else
            let offset = TimeSpan.FromMilliseconds(jsOffsetMilliseconds zoneId (float (instant.ToUnixTimeMilliseconds())))
            DateTimeOffset(instant.UtcDateTime.Ticks + offset.Ticks, offset)
#else
        let zone =
            if String.Equals(zoneId, "UTC", StringComparison.OrdinalIgnoreCase) then System.TimeZoneInfo.Utc
            else System.TimeZoneInfo.FindSystemTimeZoneById zoneId

        System.TimeZoneInfo.ConvertTime(instant, zone)
#endif
