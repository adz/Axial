# Axial Flow-Group and Platform Backlog

This is the Flow-group and platform-track backlog, kept demand-driven per `PLAN.md`: the
active queue (`TASKS.md`) is the 1.0 gate, and items here are pulled forward when a concrete application
needs them, not worked top to bottom. Section numbering and the v1.0/post-v1.0 labels are preserved from the original
ZIO-delta roadmap for continuity; "v1.0" sections describe what a full Flow 1.0 would require, not the current gate.
One ordering rule survives from the original PRD: runtime foundation before broad module expansion — rich
`Cause`/`Exit`, fiber identity, scope, and environment/layer semantics (sections 3–4, done) stay prerequisites for
faithful concurrency, STM, streams, metrics, and tracing work.

It is .NET focused. JavaScript means Fable-generated JavaScript. JVM, JS, and Native reference material should be used as behavioral and compatibility input only, not as target platforms for .NET.

## References

- Product plan: `PLAN.md`
- Reference PRD: external ZIO reference corpus, `specs/prd.md`
- Reference TODO: external ZIO reference corpus, `TODO.md`
- Reference source/test specs: external ZIO reference corpus, `specs/*.md`

## 1. Lock the Current Baseline

- [x] Run the current Axial test suite and record the baseline command/result in this repo.
- [x] Record a source/test inventory in CI or docs so future delta reviews can prove every `src/**/*.fs`, `src/**/*.fsproj`, `tests/**/*.fs`, and `tests/**/*.fsproj` file is covered.
- [x] Add API-shape tests for the public `Flow`, builder, validation, schedule, stream, STM, and service modules.
- [x] Add a Fable compilation gate for the intended JavaScript surface.
- [x] Add a .NET trimming/NativeAOT compatibility gate for the `net8.0` target.
- [x] Keep planning docs in `dev-docs/` (`PLAN.md`, `TASKS.md`, `decisions/`); the root `prd.md`/`TODO.md` were retired.

## 2. v1.0 Core Scope

- [ ] Freeze the stable v1.0 `Flow<'env,'error,'value>` surface: constructors, execution, map/bind/fold, typed recovery, environment access, and `Result`/`Async`/`Task`/`ValueTask` interop.
- [ ] Preserve remaining builder, validation, diagnostics, service, hosting, and telemetry APIs unless a specific breaking change is approved.
- [x] Complete the approved Check/Take/BindError redesign: remove Guard, rename the old ok/fail-style checks to regular predicates, keep `Check.withError`, and regenerate tests/reference/guides.
- [x] Complete the 'continued' Check/Take/BindError redesign: collapse Take into Check, use when/take variants, and regenerate tests/reference/guides.
- [x] Add a v1.0 API baseline and changelog policy.

## 3. v1.0 Runtime Semantics

- [x] Expand `Cause<'error>` beyond `Fail | Die | Interrupt` with sequential/parallel composition, defect accumulation, trace attachment, and pretty printing.
- [x] Expand `Exit<'value,'error>` helpers to preserve full cause information across conversions.
- [x] Add fiber identity and metadata: `FiberId`, fiber start time, parent/child relationship, status, and diagnostic dump shape.
- [x] Document exact outcomes for cancellation token cancellation, `OperationCanceledException`, `Cause.Interrupt`, timeout, failed parallel branches, defects, and finalizer failures.
- [x] Decide not to add masking/unmasking APIs for v1; rely on scoped finalizer guarantees and cause composition.
- [x] Add tests for nested fibers, parent cancellation propagation, interrupted joins, and finalizer ordering under cancellation.

## 4. v1.0 Environment, Layers, and Scope

- [x] Remove the registry-backed runtime dependency model.
- [x] Replace `Flow.service` and `Flow.inject` with `Service<'service>.get()` and `Service<'service>.resolve()`.
- [x] Make `Scope`, `Layer`, and `Flow.provide` part of the public service provisioning model.
- [x] Move former ambient operational services to explicit services.
- [x] Add `BaseRuntime` and live/provider-backed layer helpers in `Axial`.
- [x] Align Console, FileSystem, Http, and Process packages to the service-plus-layer model.
- [x] Add public docs for explicit services, provider boundaries, layers, scopes/resources, and base runtime construction.
- [x] Update `llms.txt`, agent guidance, and generated API reference docs for the service/layer model.
- [x] Add v1 Layer composition ergonomics: child scopes, `mapError`, sequential `zip`, parallel `zipPar` / `merge`, `map2`, `map3`, and `layer { let! / and! }`.
- [x] Decide not to add tagged services or automatic `IHas<'service>` layer merging for v1; use explicit records and nominal contracts.
- [x] Add scoped resource helpers for local acquire/use/release, runtime-scope acquisition, layer-scope acquisition, finalizer ordering, and release on success/failure/defect/interruption.
- [x] Validate integration with `Microsoft.Extensions.DependencyInjection` and existing service packages.
- [x] Document intentional limitations in layer error typing, provider-backed startup validation, and scope ownership.

## 5. v1.0 Concurrency and State

- [x] Add Promise/deferred result primitive.
- [x] Add `Queue` (bounded, dropping, sliding, unbounded) with draining shutdown and lossless interruption (`src/Axial/Queue.fs`).
- [x] Add semaphore primitive.
- [x] Add a minimal atomic `Ref` implementation with `make`, `get`, `set`, `update`, and `modify`, backed by a lock and covered by state tests and public docs.
- [x] Stabilize `Ref` for v1.0: `modify`, `getAndSet`, and `updateAndGet` are implemented, tested in `WorkflowStateTests.fs`, and documented in `docs/08-concurrency-and-state/03-ref.md`.
- [x] Cover queue shutdown, fairness, and interruption races in tests (`WorkflowQueueTests.fs`).

## 6. v1.0 Scheduling and Time

- [x] Add a minimal schedule implementation with recurrence limits, fixed spacing, exponential backoff, fixed-range jitter, attempt/delay outputs, and retry/repeat integration.
- [x] Harden schedule semantics: deterministic jitter (`jitteredWith`), overflow capping, invalid-delay rejection, and pinned `recurs`/statelessness/retry/repeat behavior (see `current-ideas/schedule-expansion.md`).
- [x] Add `Schedule.union`, `Schedule.intersect`, and `Schedule.fixedRate`.
- [x] Add `andThen`, `whileInput`/`untilInput`, `whileOutput`/`untilOutput`, `recursAtMost`, `upTo` (time budget), `elapsed`, `map`, and `resetAfter`; retry, repeat, and supervise run each attempt in a child scope, and schedules keep per-run memory for combinators that need it.
- [x] Remove `Unchecked.defaultof<'error>` from `Flow.repeat` when schedule evaluation or sleeping is interrupted, preserving interruption/cause information without fabricating a typed error (sleep runs at the workflow's error type; schedule-evaluation failure becomes `Cause.Die`). Also hardened: `exponential` caps at the max delay instead of overflowing ticks, `spaced`/`exponential` reject negative delays, and `Schedule.jitteredWith` takes an injectable sample source for deterministic jitter.
- [x] Add deterministic clock-driven tests for retry, repeat, timeout, and sleep on the runtime's manual time source.

## 7. v1.0 Observability

- [x] Add scoped runtime annotations, trace IDs, annotation sinks, and request/correlation/tenant metadata propagation into telemetry spans.
- [x] Add a minimal `ActivitySource` telemetry wrapper that creates spans and tags environment metadata plus existing and dynamically-added runtime annotations.
- [x] Integrate observability with `Axial.Telemetry` and `Microsoft.Extensions.Logging` (fiber-lifecycle wiring: `FiberTelemetry.observe` records fiber defect / unobserved-defect error spans; `Microsoft.Extensions.Logging` recipe documented in the supervision guide).
- [x] Fix `Activity.trace` span lifetime: stop the activity when the execution settles instead of `use`-disposing when the workflow is started, so async work is measured by its span.
- [x] Stamp exits onto spans with one canonical tag vocabulary: `ActivityStatusCode` from the exit, `axial.flow.outcome` (success/fail/die/interrupt), `axial.flow.error` for rendered typed errors (`Activity.traceWith` for custom renderers), OTel `exception.*` tags for defects, `axial.flow.interrupted` for cancellation, and `axial.flow.cause` (via `Cause.prettyPrint`) for composite causes.
- [x] Expose the current fiber id through `Flow.Runtime` (`Flow.fiberId`) and tag it on traced spans so workflow spans correlate with fiber telemetry.
- [x] Make annotation sinks composable (`Flow.addAnnotationSink` tees to the previous sink), swallow sink exceptions at the annotate call site, and switch `Activity.trace` to the composing form so nested traces and user sinks all receive annotations.
- [x] Give forked fibers real spans: `FiberTelemetry.observeWithSpans` opens an `axial.flow.fiber` activity at the fork site (parented to the forking workflow span), closes it with exit conventions at settle, links unobserved-defect spans to it, and stays opt-in alongside the defect-only `FiberTelemetry.observe`.
- [x] Add an extensible `IHasTelemetryTags` environment trait applied by `Activity.trace` alongside the existing `IHasRequestId`/`IHasCorrelationId`/`IHasTenantId` trio. (Fiber spans cannot apply environment traits — the observer deliberately never sees the environment.)
- [x] Add an exception-carrying member to `ILog` (`LogException`, with `Log.logException`/`errorExn`/`criticalExn` helpers), forward it through the Hosting MEL bridge, and ship `FiberLogging.observer`/`FiberLogging.observe` in `Axial.Hosting` plus `FiberObserver.compose` in core (replacing the docs-recipe-only logging integration).
- [x] Remove the unused `LogEntry` type (it had no consumers).
- [x] Add a producer for `Cause.Traced` (`Flow.tracedError`) so the existing cause-trace channel and `Cause.prettyPrint` rendering are reachable from user code.
- [x] Add tests for annotation/span propagation through flows, fibers, layers, resources, retries, and supervised restarts, plus span-lifetime, exit-mapping, nesting/parentage, fiber-span, and logging-observer coverage.
- [x] Add `Axial.Telemetry.JavaScript`: OpenTelemetry JS tracing for Fable targets (Node and browser) — `Otel.install` over a host-supplied `@opentelemetry/api` object via structural bindings, `Otel.trace`/`traceWith` with the .NET span vocabulary, `FiberTelemetry` observer twins; covered by the Fable JS surface gate with an in-memory api fake.

## 7a. Future Service Packages

- [ ] Treat service packages as explicit service contracts over the expected .NET API surface: wrap most operations a competent .NET developer would look for, omitting only obsolete, legacy-only, redundant, unsafe-to-abstract, or poor-Axial-fit APIs.
- [x] Use `Axial` and `Axial.FileSystem` as the first examples of near-complete service surfaces with live implementations, typed Flow helpers, fake-friendly contracts, tests, and generated reference docs.
- [x] Expand `Axial.Console` into a near-complete console/terminal service package rather than only read/write-line helpers.
- [x] Expand `Axial.HttpClient` into a practical HTTP service package covering common requests/responses, headers, text/JSON/byte content, per-request timeout, cancellation, error classification, host-owned `HttpClient` configuration, live tests, and user guides.
- [x] Expand `Axial.Process` into a practical process service package covering commands and pipelines, environment and working-directory configuration, structured and streaming output, cancellation, exit handling, typed errors, live tests, scripts, and user guides.
- [x] Add explicit process timeout/deadline configuration and tests (`Process.timeout` / DSL `timeout` on `ProcessSpec`, enforced via `Flow.timeout` with `ProcessError.TimedOut` and process-tree termination; live integration test in `ProcessServiceTests`).
- [x] Decided not to add an Avalonia example app (T7, 2026-11-27): gitkay and LogDug are the Avalonia applications, and the UI-dispatcher part is `Axial.ElmishFlows`'s host-supplied `Post`.
- [x] First `Axial.Network` (0.19.0): local connections and TCP. What it leaves out is listed in `current-ideas/flow-transport-packages.md`.
- [x] Decide whether telemetry needs explicit service contracts under a future telemetry package: it remains runtime instrumentation through `Axial.Telemetry` — see `decisions/README.md` (2026-07-14). Logging stays the explicit `ILog` service.
- [x] Define telemetry-service composition with annotations, `ActivitySource`, `Microsoft.Extensions.Logging`, layers, and host-provider boundaries — not applicable; no telemetry service contracts are introduced per the decision above.

## 8. v1.0 Compatibility Tracks

- [ ] Define the supported Fable subset explicitly.
- [x] Add a runnable Fable JavaScript project/gate that references Axial, compiles the intended surface, executes a codec round trip under Node, and checks that .NET-only APIs do not leak into the output (`examples/Axial.Hosting.Browser.Example` via `scripts/check-fable-js-surface.sh`; runtime behaviour under Node in `tests/Axial.Fable.Tests` via `scripts/run-fable-tests.sh`).
- [ ] Audit remaining `#if FABLE_COMPILER` branches (now confined to `Platform.fs`, `Flow.fs`, `Core.fs`, `FlowBuilder.fs`, `BindError.fs`, `Interop.fs`, `Outcome.fs`, `App.fs`); `Ref`, `STM`, `Stream`, and `Schedule` are no longer guarded and compile in the Fable gate.
- [x] Document unsupported modules per package and runtime (`docs/15-notes/01-packages-and-platforms.md`).
- [ ] Add trimming analyzer warnings as build failures for the `net8.0` target.
- [x] Add product-scoped NativeAOT probes for Validation, Schema, and Flow (`examples/Axial.*.AotProbe`).
- [ ] Audit reflection usage in builders, tests, hosting, telemetry, and DI integration.
- [ ] Document unsupported dynamic patterns where trimming cannot be made safe.

## 9. v1.0 Documentation and Examples

- [ ] Update README/docs to explain Axial's target model: .NET baseline, Fable JavaScript, NativeAOT/trimming.
- [x] Add user-facing examples and guides for environments/layers, resource safety, fibers, cancellation and execution outcomes, retry/timeout schedules, validation, explicit services, provider boundaries, and base-runtime construction.
- [ ] Add or expand a realistic hosting example that ties those pieces together in an end-user application; topic guides alone do not complete the hosting example requirement.
- [ ] Add migration notes as runtime semantics become richer.
- [ ] Keep links back to the external ZIO reference corpus for parity rationale, not platform promises.

## 10. Post-v1.0 Fiber Runtime

- [x] Fiber-local state similar to FiberRef/FiberRefs: done in 0.11.
- [x] Add supervision hooks for fiber start/end/failure/interruption (`FiberObserver` with `OnStart`/`OnEnd`/`OnUnobservedDefect`, installed via `Flow.withFiberObserver`; interruption is reported through `OnEnd` status; unobserved defects are detected at race/timeout discard sites, scope close, and a GC net).
- [x] Add `Flow.supervise` restart-on-defect combinator (`SupervisePolicy`, fresh child scope per attempt) and `Flow.forkDetached` for explicit fire-and-forget.
- [ ] Add runtime flags and execution strategy where they materially affect .NET behavior. T7 (2026-11-27): no evidence in gitkay, LogDug or FsLiveDocs.
- [x] Add structured fiber dumps and richer runtime diagnostics: enriched `FiberDump` (name, annotations, settle time), `Flow.forkNamed`, `FiberRegistry` live-fiber tree dumps, `FiberMetrics` on the `Axial` meter, and `FiberDumpTelemetry.record` for dump events on traces.

## 11. Post-v1.0 STM Expansion

- [ ] Replace or extend the current global-lock STM with a design that can scale while preserving correctness. T7 (2026-11-27): none of gitkay, LogDug or FsLiveDocs uses STM.
- [x] Add `TRef.modify`, `getAndSet`, `getAndUpdate`, and `updateAndGet` (`src/Axial/State.fs`).
- [x] Add the transactional collections with concrete demand: `TQueue` (bounded/unbounded offer/take with retry), `TSemaphore`, and `TPromise` (`succeed`/`fail`/`await`/`poll`).
- [ ] Add the remaining transactional collections on demand: array, map, set, priority queue, hub, random, and reentrant lock. T7 (2026-11-27): none of gitkay, LogDug or FsLiveDocs uses STM.
- [ ] Strengthen `retry` and `orElse` semantics with tests for wakeups, lost notifications, and concurrent commits.
- [ ] Add STM interop tests with fibers and cancellation.

## 12. Post-v1.0 Streams, Sinks, Channels, and Pipelines

- [x] Decide against a chunked pull model: `FlowStream` stays value-by-value; .NET streaming interop is `FlowStream.ofAsyncEnumerable` (which also covers `ChannelReader.ReadAllAsync`), not a public `Chunk` type.
- [x] Add core stream constructors: `empty`, `singleton`, `fromSeq`, `fromFlow`, `unfoldFlow`.
- [x] Add queue-backed and resource-owning constructors: `fromDequeue`, `repeatFlow`, and `using` (a stream that owns a `Resource` until consumption ends). A range is `fromSeq [a..b]`.
- [ ] Add an async-callback constructor (events pushed into a stream) if pushing into a `Queue` and using `fromDequeue` proves awkward. T7 (2026-11-27): not awkward in practice; gitkay pushes search results through `Inbox`, LogDug through `Hub`.
- [x] Add stream combinators: `map`, `mapError`, `mapFlow`, `mapFlowPar`, `mapFlowParUsing`, `tapFlow`, `filter`, `choose`, `take`/`skip`/`takeWhile`/`skipWhile`, `chunkBySize`, `groupedWithin`, `throttle`, `debounce`, `switchMapFlow`, `indexed`, `scan`, `distinctUntilChangedBy`, `append`, `collect`, `zip`.
- [ ] Add remaining combinators only on demand: retry, timeout/timeoutBetween. (`mergePar`, `buffer`, `fromSchedule`, `fromHub`, `runIntoQueue`, and `runIntoHub` exist.) **Retry has demand (T7, 2026-11-27):** gitkay restarts a failed `Files.watch` stream by counting failures in its model (`WatchFailures`/`WatchRestarts`, at most 3 in a row); a stream `retry` taking a `Schedule` that resets after a success would replace it.
- [x] Add sinks: `runFold`, `runCollect`, `runDrain`, `runForEach`, `runForEachFlow`, `runTryHead`, `runTryLast`, `runCount`.
- [ ] Add `runExactlyOne` and failure capture on demand. T7 (2026-11-27): no evidence in gitkay, LogDug or FsLiveDocs.
- [ ] Add pipelines for text encoding/decoding and compression with the transport packages (`current-ideas/flow-transport-packages.md`). T7 (2026-11-27): weak evidence only; LogDug decodes whole archives in memory (`Archive.decode` under `Flow.attemptBlocking`).
- [ ] Add channel internals only when needed to support stream correctness and composition. T7 (2026-11-27): no evidence in gitkay, LogDug or FsLiveDocs.
- [x] Add stream tests for backpressure, interruption, finalizers, failures, and chunk boundaries.
- [x] Run stream behavior tests under Fable, not only a compile check (`tests/Axial.Fable.Tests` via `scripts/run-fable-tests.sh`, in CI).

## 13. Post-v1.0 Collections and Internal Infrastructure

- [x] Decide not to add chunk and non-empty chunk types; the chunked pull model was rejected.
- [ ] Add differ/patch support if reloadable services or environment updates require it. T7 (2026-11-27): no evidence in gitkay, LogDug or FsLiveDocs.
- [x] Add internal ring-buffer and queue strategies for stream/hub performance (`QueueStrategy`: back-pressure, dropping, sliding, unbounded).
- [ ] Keep these internals hidden until a public API has a clear user story.

## 14. Post-v1.0 ZIO Parity Work

- [x] Add `Hub` pub-sub with per-subscription strategies, scope-owned subscriptions, and draining shutdown (`src/Axial/Hub.fs`).
- [ ] Add latch, barrier, async mutex, reentrant lock, and concurrent map/set helpers where they compose with `Flow` cancellation and failure. T7 (2026-11-27): no evidence; the apps' concurrent collections are memo caches and one worker queue that `Flow.forEachParUsing` covers.
- [x] Add metrics primitives: `Metrics.counter`/`gauge`/`histogram` over `System.Diagnostics.Metrics`, with `Metrics.add`/`record` to emit values from a workflow.
- [ ] Add labels (tagged measurements), metric listeners, and runtime connectors on demand. T7 (2026-11-27): no evidence in gitkay, LogDug or FsLiveDocs.
- [ ] Add tracing/source-location model adapted to F# and .NET stack traces. T7 (2026-11-27): FsLiveDocs hand-rolls a phase tracer (`Timing.fs`: global lock, `Stopwatch`); check whether `Axial.Telemetry` spans with a local sink already cover it before building anything.
- [ ] Add source-generator or build-time codegen equivalents for accessor and reloadable-service ergonomics. T7 (2026-11-27): no evidence; each app has 4 or 5 hand-written environment interface implementations.
- [ ] Use the local ZIO JS files only as behavior and platform-constraint references.
- [ ] Use the local ZIO Native files only as compatibility-lens references.

## 15. Gaps Found by T7 (gitkay, LogDug, FsLiveDocs; 2026-11-27)

Evidence in `reassessment/{gitkay,logdug,fslivedocs}.md`. The work-application reports may add to or reorder these.

- [x] Process line framing ends a line at a bare CR, as `StreamReader.ReadLine` does, and `ProcessOutput.Ending` says how each line ended (0.17.0). gitkay's C# `GitRunner` existed to show `git --progress` redraws; it can move to `Axial.Process`.
- [ ] Run a Flow from C# UI code: a `Task<Result>`-returning or callback call on `ElmishRuntime` that is still a named, interruptible command fiber. gitkay wrote it as `UiFlow.run` (`Host.fs`).
- [ ] A synchronous host start for `ElmishRuntime.startLayer`: gitkay and LogDug both block on it before the UI starts, spelled two different ways (`Async.RunSynchronously`; `Flow.fromAsyncResult |> Flow.run |> Exit.getOrThrow`).
- [ ] A console progress/status fiber in `Axial.Console` that runs beside the work, stops with its scope, and writes through `IConsole`. FsLiveDocs runs a spinner on `Task.Run` with `Thread.Sleep` (`Actions.fs`).
- [ ] Desktop services (clipboard, folder picker) as capabilities with fakes, only together with an Avalonia package. LogDug's two remaining raw effects, both in view code.
- [x] Decided that memo caches for pure functions are not an Axial gap: remembering a pure function's results is not an effect (as with Elm's `Html.lazy`), and any LRU serves. An effectful lookup belongs in a `Cache` built in a layer and held in the environment, so it lives as long as the runtime and each test gets its own; gitkay's `commitImageCache` (repository blobs in a process-wide global) is that case and moves into `GitEnv`.

