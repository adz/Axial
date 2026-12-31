namespace Axial.Telemetry

open System.Diagnostics
open Axial
open Axial.Telemetry.Shared

/// The `Activity` adapter for the shared span vocabulary in `Axial.Telemetry.Shared`.
module internal Tags =
    let setAttribute (activity: Activity) (attribute: Attribute) =
        let value: obj =
            match attribute.AttributeValue with
            | AttributeValue.StringValue value -> box value
            | AttributeValue.BooleanValue value -> box value
            | AttributeValue.IntegerValue value -> box value
            | AttributeValue.FloatValue value -> box value
            | AttributeValue.StringValues value -> box (List.toArray value)
            | AttributeValue.BooleanValues value -> box (List.toArray value)
            | AttributeValue.IntegerValues value -> box (List.toArray value)
            | AttributeValue.FloatValues value -> box (List.toArray value)

        activity.SetTag(attribute.Key, value) |> ignore

    let writer (activity: Activity) : SpanWriter =
        { SetTag = fun name value -> activity.SetTag(name, value) |> ignore
          SetStatus =
            function
            | SpanStatusOutcome.Ok -> activity.SetStatus(ActivityStatusCode.Ok) |> ignore
            | SpanStatusOutcome.Error "" -> activity.SetStatus(ActivityStatusCode.Error) |> ignore
            | SpanStatusOutcome.Error message -> activity.SetStatus(ActivityStatusCode.Error, message) |> ignore
          DefectTypeName = fun defect -> defect.GetType().FullName }

    let tagDefect (activity: Activity) (defect: exn) =
        SpanConventions.tagDefect (writer activity) defect

    let stampExit (renderError: 'error -> string) (activity: Activity) (exit: Exit<'value, 'error>) =
        SpanConventions.stampExit renderError (writer activity) exit

/// <summary>
/// Captures an application-owned <c>ActivitySource</c> so application code can trace its own workflows without
/// repeating the source at every call site. The only way to obtain a value of this type is
/// <c>ActivityTracer.create</c>, so there is no code path that traces without an assigned application source.
/// </summary>
[<Sealed>]
type ActivityTracer internal (source: ActivitySource) =
    /// <summary>The application-owned activity source this tracer emits from.</summary>
    member _.Source = source

[<RequireQualifiedAccess>]
module Activity =
    /// <summary>The activity source for Axial's own runtime spans (fiber lifecycle, defects, and metrics).</summary>
    /// <remarks>Application workflows should trace through an <c>ActivityTracer</c> built from their own
    /// <c>ActivitySource</c>, not this one; see <c>ActivityTracer.create</c>.</remarks>
    let runtimeSource = new ActivitySource("Axial")

    /// <summary>
    /// Wraps a flow in a new activity from the supplied application-owned source, exports the ambient telemetry
    /// context, and stamps the final exit onto the span.
    /// </summary>
    /// <remarks>
    /// The activity stops when the workflow settles, so span duration covers asynchronous work. On settle the
    /// span receives <c>ActivityStatusCode</c> from the exit, <c>axial.flow.outcome</c>
    /// (<c>success</c>/<c>fail</c>/<c>die</c>/<c>interrupt</c>), <c>axial.flow.error</c> for typed errors,
    /// OpenTelemetry <c>exception.*</c> tags for defects, <c>axial.flow.interrupted</c> for cancellation, and
    /// <c>axial.flow.cause</c> with the pretty-printed tree for composite causes. Register the source name with
    /// the host's OpenTelemetry tracing pipeline. Axial's automatic fiber spans continue to use the
    /// <c>Axial</c> source because they describe Axial runtime behavior.
    /// </remarks>
    /// <param name="activitySource">The application-owned activity source that emits the span.</param>
    /// <param name="renderError">Renders typed errors for the <c>axial.flow.error</c> attribute.</param>
    /// <param name="name">The name of the activity.</param>
    /// <param name="sourceFlow">The flow to trace.</param>
    /// <returns>A flow that executes within the activity span.</returns>
    let traceWithSource
        (activitySource: ActivitySource)
        (renderError: 'error -> string)
        (name: string)
        (sourceFlow: Flow<'env, 'error, 'value>)
        : Flow<'env, 'error, 'value> =
        Flow(fun env cancellationToken ->
            let previous = System.Diagnostics.Activity.Current
            let activity = activitySource.StartActivity(name)

            if not (isNull activity) then
                RuntimeState.current().TelemetryContext
                |> Context.toSeq
                |> Seq.iter (Tags.setAttribute activity)

            let tracedFlow =
                let sourceWithExistingAnnotations =
                    flow {
                        let! fiberId = Flow.fiberId
                        let! annotations = Flow.annotations

                        if not (isNull activity) then
                            activity.SetTag("axial.flow.fiber.id", string fiberId.Value) |> ignore

                            for KeyValue(name, value) in annotations do
                                activity.SetTag($"axial.flow.annotation.{name}", value) |> ignore

                        return! sourceFlow
                    }

                if isNull activity then
                    sourceWithExistingAnnotations
                else
                    sourceWithExistingAnnotations
                    |> Flow.addAnnotationSink (fun name value ->
                        activity.SetTag($"axial.flow.annotation.{name}", value) |> ignore)
                    |> Context.addSink (Tags.setAttribute activity)

            let operation = FlowInternal.invoke tracedFlow

            if isNull activity then
                operation env cancellationToken
            else
                // The activity must stop when the execution settles, not when it starts: stamp the
                // exit (or thrown error) onto the span, then dispose so durations cover async work.
                let settle (exit: Exit<'value, 'error>) =
                    Tags.stampExit renderError activity exit
                    activity.Dispose()

                try
                    Platform.tryExecution
                        (fun () ->
                            operation env cancellationToken
                            |> Execution.fold
                                (fun value ->
                                    settle (Exit.Success value)
                                    Execution.ofValue value)
                                (fun cause ->
                                    settle (Exit.Failure cause)
                                    Execution.ofCause cause))
                        (fun error ->
                            settle (Exit.Failure(Platform.causeOfThrown cancellationToken error))
                            raise error)
                finally
                    // Work that still runs took the activity along as its current one. The caller goes on without it:
                    // ending the activity later, in the context of that work, cannot take it away here.
                    System.Diagnostics.Activity.Current <- previous)

    /// <summary>Wraps a flow in an application-owned activity source, rendering typed errors without reflection.</summary>
    /// <remarks>Errors are rendered with their own <c>ToString</c>, or by type name when that ToString needs reflection NativeAOT removed. Use <c>traceWith</c> to supply a renderer.</remarks>
    /// <param name="activitySource">The application-owned activity source that emits the span.</param>
    /// <param name="name">The name of the activity.</param>
    /// <param name="sourceFlow">The flow to trace.</param>
    /// <returns>A flow that executes within the activity span.</returns>
    let traceOn
        (activitySource: ActivitySource)
        (name: string)
        (sourceFlow: Flow<'env, 'error, 'value>)
        : Flow<'env, 'error, 'value> =
        traceWithSource activitySource (fun error -> OutcomeText.plain (box error)) name sourceFlow

    /// <summary>
    /// Installs an application-owned <see cref="T:Axial.Telemetry.ActivityTracer" /> as the ambient tracer for the
    /// scope of <paramref name="sourceFlow" />. <c>trace</c> and <c>traceWith</c> read this ambient tracer; child
    /// fibers forked within the scope inherit it.
    /// </summary>
    /// <param name="tracer">The application-owned tracer to install.</param>
    /// <param name="sourceFlow">The flow to run with the tracer installed.</param>
    let withTracer (tracer: ActivityTracer) (sourceFlow: Flow<'env, 'error, 'value>) : Flow<'env, 'error, 'value> =
        Flow(fun environment cancellationToken ->
            let runtime = RuntimeState.current() |> RuntimeContext.withTracer (box tracer.Source)
            RuntimeState.withRuntime runtime (fun () -> FlowInternal.invoke sourceFlow environment cancellationToken))

    let private ambientSource () : ActivitySource =
        match RuntimeState.current().Tracer with
        | Some source -> unbox<ActivitySource> source
        | None ->
            invalidOp
                "Activity.trace/traceWith requires an ambient tracer. Call Activity.withTracer with a tracer from \
                 ActivityTracer.create, or use Activity.traceOn/traceWithSource with an explicit ActivitySource."

    /// <summary>
    /// Wraps a flow in the ambient application tracer installed by <c>withTracer</c>, using the supplied typed-error
    /// renderer. Throws if no ambient tracer is installed. Use <c>traceWithSource</c> to supply a source explicitly
    /// instead of relying on the ambient one.
    /// </summary>
    let traceWith
        (renderError: 'error -> string)
        (name: string)
        (sourceFlow: Flow<'env, 'error, 'value>)
        : Flow<'env, 'error, 'value> =
        // The ambient tracer is only known once the flow actually runs (withTracer installs it during
        // execution), so it must be read lazily inside this wrapper, not eagerly when composing the flow.
        Flow(fun env cancellationToken ->
            let operation = FlowInternal.invoke (traceWithSource (ambientSource ()) renderError name sourceFlow)
            operation env cancellationToken)

    /// <summary>
    /// Wraps a flow in the ambient application tracer installed by <c>withTracer</c>, and renders typed errors with
    /// <c>string</c>. Throws if no ambient tracer is installed. Use <c>traceOn</c> to supply a source explicitly
    /// instead of relying on the ambient one.
    /// </summary>
    let trace (name: string) (sourceFlow: Flow<'env, 'error, 'value>) : Flow<'env, 'error, 'value> =
        Flow(fun env cancellationToken ->
            let operation = FlowInternal.invoke (traceOn (ambientSource ()) name sourceFlow)
            operation env cancellationToken)

/// <summary>Creates <see cref="T:Axial.Telemetry.ActivityTracer" /> values.</summary>
[<RequireQualifiedAccess>]
module ActivityTracer =
    /// <summary>Captures an application-owned activity source.</summary>
    /// <param name="source">The application-owned activity source that emits application spans.</param>
    let create (source: ActivitySource) : ActivityTracer = ActivityTracer(source)

type ActivityTracer with
    /// <summary>Wraps a flow in a span from this tracer's activity source, rendering typed errors with <c>string</c>.</summary>
    /// <param name="name">The name of the activity.</param>
    member this.Trace(name: string) : Flow<'env, 'error, 'value> -> Flow<'env, 'error, 'value> =
        fun sourceFlow -> Activity.traceOn this.Source name sourceFlow

    /// <summary>Wraps a flow in a span from this tracer's activity source, using the supplied typed-error renderer.</summary>
    /// <param name="renderError">Renders typed errors for the <c>axial.flow.error</c> attribute.</param>
    /// <param name="name">The name of the activity.</param>
    member this.TraceWith(renderError: 'error -> string, name: string) : Flow<'env, 'error, 'value> -> Flow<'env, 'error, 'value> =
        fun sourceFlow -> Activity.traceWithSource this.Source renderError name sourceFlow

/// <summary>Telemetry wiring for runtime fiber-lifecycle observation.</summary>
[<RequireQualifiedAccess>]
module FiberTelemetry =
    let private tagMetadata (activity: Activity) (metadata: FiberMetadata) =
        activity.SetTag("axial.flow.fiber.id", string metadata.Id.Value) |> ignore

        match metadata.Name with
        | Some name -> activity.SetTag("axial.flow.fiber.name", name) |> ignore
        | None -> ()

        match metadata.ParentId with
        | Some parentId -> activity.SetTag("axial.flow.fiber.parent_id", string parentId.Value) |> ignore
        | None -> ()

        activity.SetTag("axial.flow.fiber.started_at", metadata.StartedAt.ToString "O") |> ignore
        activity.SetTag("axial.flow.fiber.status", string metadata.Status) |> ignore

        for KeyValue(name, value) in metadata.Annotations do
            activity.SetTag($"axial.flow.annotation.{name}", value) |> ignore

    /// <summary>
    /// A fiber observer that records fiber defects on the <c>Axial</c> activity source: every fiber that
    /// settles with a defect produces an <c>axial.flow.fiber.defect</c> error span, and every defect the
    /// runtime proves unobservable (a discarded fork handle, or a race/timeout loser) produces an
    /// <c>axial.flow.fiber.unobserved_defect</c> error span.
    /// </summary>
    let observer : FiberObserver =
        { FiberObserver.none with
            OnEnd =
                fun metadata defect ->
                    match defect with
                    | Some exn ->
                        use activity = Activity.runtimeSource.StartActivity("axial.flow.fiber.defect")

                        if not (isNull activity) then
                            tagMetadata activity metadata
                            Tags.tagDefect activity exn
                    | None -> ()
            OnUnobservedDefect =
                fun metadata defect ->
                    use activity = Activity.runtimeSource.StartActivity("axial.flow.fiber.unobserved_defect")

                    if not (isNull activity) then
                        metadata |> Option.iter (tagMetadata activity)
                        Tags.tagDefect activity defect }

    /// <summary>Installs the telemetry fiber observer on a flow, typically once at the application edge.</summary>
    /// <param name="flow">The source flow.</param>
    /// <returns>A flow whose forked fibers report defects through the <c>Axial</c> activity source.</returns>
    let observe (flow: Flow<'env, 'error, 'value>) : Flow<'env, 'error, 'value> =
        Flow.withFiberObserver observer flow

    // Fiber spans opened at fork and closed at settle. Keyed weakly by the fiber's metadata record,
    // which both hooks receive; entries become collectable with the fiber itself.
    let private fiberSpans =
        System.Runtime.CompilerServices.ConditionalWeakTable<FiberMetadata, Activity>()

    /// <summary>
    /// A fiber observer that gives every forked fiber a real <c>axial.flow.fiber</c> span: opened at the fork
    /// site (so the parent is the workflow span that forked it), closed when the fiber settles, and stamped
    /// with the fiber's status and any defect. Unobservable defects still produce a linked
    /// <c>axial.flow.fiber.unobserved_defect</c> span.
    /// </summary>
    /// <remarks>
    /// Span-per-fiber is opt-in: a hot path forking many fibers can stay on <c>observer</c>, which records
    /// defect spans only. The forking workflow's ambient activity is restored immediately after the fiber
    /// span is opened, so code inside the fiber parents to the workflow span, not the fiber span.
    /// </remarks>
    let observerWithSpans : FiberObserver =
        { FiberObserver.none with
            OnStart =
                fun metadata ->
                    let previous = System.Diagnostics.Activity.Current
                    let activity = Activity.runtimeSource.StartActivity("axial.flow.fiber")
                    System.Diagnostics.Activity.Current <- previous

                    if not (isNull activity) then
                        tagMetadata activity metadata

                        metadata.Name
                        |> Option.iter (fun name -> activity.DisplayName <- $"axial.flow.fiber {name}")

                        fiberSpans.Add(metadata, activity)
            OnEnd =
                fun metadata defect ->
                    match fiberSpans.TryGetValue metadata with
                    | true, activity ->
                        SpanConventions.stampFiberEnd (Tags.writer activity) metadata.Status defect
                        activity.Dispose()
                    | _ -> ()
            OnUnobservedDefect =
                fun metadata defect ->
                    let links =
                        match metadata with
                        | Some m ->
                            match fiberSpans.TryGetValue m with
                            | true, fiberActivity -> [ ActivityLink fiberActivity.Context ]
                            | _ -> []
                        | None -> []

                    use activity =
                        Activity.runtimeSource.StartActivity(
                            "axial.flow.fiber.unobserved_defect",
                            ActivityKind.Internal,
                            ActivityContext(),
                            links = links)

                    if not (isNull activity) then
                        metadata |> Option.iter (tagMetadata activity)
                        Tags.tagDefect activity defect
        }

    /// <summary>
    /// Installs the span-per-fiber telemetry observer on a flow: every forked fiber becomes an
    /// <c>axial.flow.fiber</c> span covering fork to settle. See <c>observerWithSpans</c>.
    /// </summary>
    /// <param name="flow">The source flow.</param>
    /// <returns>A flow whose forked fibers each produce a span on the <c>Axial</c> activity source.</returns>
    let observeWithSpans (flow: Flow<'env, 'error, 'value>) : Flow<'env, 'error, 'value> =
        Flow.withFiberObserver observerWithSpans flow

/// <summary>OpenTelemetry-compatible fiber runtime metrics on the <c>Axial</c> meter.</summary>
/// <remarks>
/// Register the meter with your OpenTelemetry pipeline (<c>AddMeter("Axial")</c>) and every metric
/// appears in any OTLP backend, including the Aspire dashboard's metrics view. Instruments:
/// <c>axial.flow.fibers.started</c> and <c>axial.flow.fibers.settled</c> (counters; settled is tagged with
/// <c>axial.flow.fiber.status</c>), <c>axial.flow.fibers.live</c> (up-down counter),
/// <c>axial.flow.fiber.duration</c> (histogram, seconds, tagged with status), and
/// <c>axial.flow.fibers.unobserved_defects</c> (counter).
/// </remarks>
[<RequireQualifiedAccess>]
module FiberMetrics =
    /// <summary>The meter for Axial Flow fiber runtime metrics. Register its name with your metrics pipeline.</summary>
    let meter = new System.Diagnostics.Metrics.Meter("Axial")

    let private started =
        meter.CreateCounter<int64>("axial.flow.fibers.started", description = "Fibers forked.")

    let private live =
        meter.CreateUpDownCounter<int64>("axial.flow.fibers.live", description = "Fibers currently running.")

    let private settled =
        meter.CreateCounter<int64>(
            "axial.flow.fibers.settled",
            description = "Fibers settled, tagged with axial.flow.fiber.status.")

    let private duration =
        meter.CreateHistogram<float>(
            "axial.flow.fiber.duration",
            unit = "s",
            description = "Fiber lifetime from fork to settle, tagged with axial.flow.fiber.status.")

    let private unobservedDefects =
        meter.CreateCounter<int64>(
            "axial.flow.fibers.unobserved_defects",
            description = "Defects the runtime proved no code could observe.")

    let private statusTag (metadata: FiberMetadata) =
        System.Collections.Generic.KeyValuePair("axial.flow.fiber.status", box (string metadata.Status))

    /// <summary>A fiber observer that records the runtime metrics above. Compose it with other observers.</summary>
    let observer : FiberObserver =
        { FiberObserver.none with
            OnStart =
                fun _ ->
                    started.Add 1L
                    live.Add 1L
            OnEnd =
                fun metadata _ ->
                    live.Add -1L
                    settled.Add(1L, statusTag metadata)

                    match metadata.SettledTick with
                    | Some settledTick ->
                        duration.Record(max 0.0 (settledTick - metadata.StartedTick).TotalSeconds, statusTag metadata)
                    | None -> ()
            OnUnobservedDefect = fun _ _ -> unobservedDefects.Add 1L
        }

    /// <summary>
    /// Installs the metrics fiber observer on a flow, composing with any observer already installed,
    /// typically once at the application edge, stacked with <c>FiberTelemetry.observe</c> or a
    /// <c>FiberRegistry</c>.
    /// </summary>
    /// <param name="flow">The source flow.</param>
    /// <returns>A flow whose forked fibers report runtime metrics on the <c>Axial</c> meter.</returns>
    let observe (flow: Flow<'env, 'error, 'value>) : Flow<'env, 'error, 'value> =
        Flow.addFiberObserver observer flow

/// <summary>OpenTelemetry-compatible queue and hub-subscription metrics on the <c>Axial</c> meter.</summary>
/// <remarks>
/// <para>
/// Register a queue, or a hub subscription, under a name with <c>QueueMetrics.observe</c>. Its figures are read only
/// when the metrics pipeline collects, so observing a queue adds no cost to offers and takes. Every measurement is tagged
/// with <c>axial.queue.name</c>. Instruments: <c>axial.queue.size</c>, <c>axial.queue.capacity</c> (bounded queues
/// only), <c>axial.queue.waiting_takers</c>, and <c>axial.queue.waiting_offerers</c> (gauges); and
/// <c>axial.queue.accepted</c>, <c>axial.queue.dropped</c>, and <c>axial.queue.evicted</c> (counters).
/// </para>
/// <para>
/// Alert on <c>axial.queue.size</c> approaching <c>axial.queue.capacity</c> for a lossless subscriber, before it fills and
/// holds up the publisher, and on the rate of <c>axial.queue.dropped</c> or <c>axial.queue.evicted</c> for a lossy one.
/// </para>
/// </remarks>
[<RequireQualifiedAccess>]
module QueueMetrics =
    let private gate = obj ()
    let private sources = ResizeArray<string * (unit -> QueueStats)>()

    let private measure (select: QueueStats -> int64 option) () : System.Diagnostics.Metrics.Measurement<int64> seq =
        let snapshot = lock gate (fun () -> sources.ToArray())

        [ for name, read in snapshot do
              match select (read ()) with
              | Some value ->
                  System.Diagnostics.Metrics.Measurement<int64>(
                      value,
                      System.Collections.Generic.KeyValuePair("axial.queue.name", box name)
                  )
              | None -> () ]

    let private gauge name description select =
        FiberMetrics.meter.CreateObservableGauge<int64>(name, (fun () -> measure select ()), description = description)
        |> ignore

    let private counter name description select =
        FiberMetrics.meter.CreateObservableCounter<int64>(name, (fun () -> measure select ()), description = description)
        |> ignore

    do
        gauge "axial.queue.size" "Values buffered in the queue." (fun stats -> Some(int64 stats.Size))
        gauge "axial.queue.capacity" "The queue's capacity; not reported for unbounded queues." (fun stats -> stats.Capacity |> Option.map int64)
        gauge "axial.queue.waiting_takers" "Fibers suspended waiting to take." (fun stats -> Some(int64 stats.WaitingTakers))
        gauge "axial.queue.waiting_offerers" "Fibers suspended waiting to offer into a full queue." (fun stats -> Some(int64 stats.WaitingOfferers))
        counter "axial.queue.accepted" "Values that entered the queue." (fun stats -> Some stats.Accepted)
        counter "axial.queue.dropped" "Values a full dropping queue discarded." (fun stats -> Some stats.Dropped)
        counter "axial.queue.evicted" "Values a full sliding queue evicted." (fun stats -> Some stats.Evicted)

    /// <summary>Reports a queue's metrics under <paramref name="name" /> until the current scope closes.</summary>
    /// <remarks>
    /// Works for a <c>Queue</c> and for a hub subscription, which is a <c>Dequeue</c>. Run it in the scope that owns the
    /// queue, such as the fiber that consumes a subscription, so the queue stops being reported when that scope ends.
    /// </remarks>
    /// <param name="name">The value of the <c>axial.queue.name</c> tag.</param>
    /// <param name="queue">The queue or subscription to report.</param>
    /// <example>
    /// <code>
    /// flow {
    ///     let! history = readings |&gt; Hub.subscribe (QueueStrategy.BackPressure 10_000)
    ///     do! history |&gt; QueueMetrics.observe "historian"
    ///     do! history |&gt; FlowStream.fromDequeue |&gt; FlowStream.runForEachFlow record
    /// }
    /// </code>
    /// </example>
    let observe (name: string) (queue: Dequeue<'a>) : Flow<'env, 'error, unit> =
        Flow(fun _ _ ->
            let entry = name, (fun () -> QueueCore.stats queue)
            lock gate (fun () -> sources.Add entry)

            RuntimeState.current().Scope.AddFinalizer(fun _ ->
                lock gate (fun () -> sources.Remove entry |> ignore)
                Platform.completedDeed ())

            Execution.ofValue ())

/// <summary>Exports structured fiber dumps into traces.</summary>
[<RequireQualifiedAccess>]
module FiberDumpTelemetry =
    /// <summary>
    /// Records the registry's current live-fiber tree on the active trace: as an
    /// <c>axial.flow.fiber.dump</c> event on the current activity when one exists, otherwise as a standalone
    /// <c>axial.flow.fiber.dump</c> span. The event carries <c>axial.flow.fibers.live</c> and the rendered
    /// tree in <c>axial.flow.fiber.dump.tree</c>, so dumps land next to the traces they explain in any OTLP
    /// backend, including the Aspire dashboard.
    /// </summary>
    /// <param name="registry">The registry to snapshot.</param>
    let record (clock: IClock) (registry: FiberRegistry) : unit =
        let tags = ActivityTagsCollection()
        tags["axial.flow.fibers.live"] <- registry.LiveFiberCount
        tags["axial.flow.fiber.dump.tree"] <- registry.DumpAt(clock)

        match System.Diagnostics.Activity.Current with
        | null ->
            use activity = Activity.runtimeSource.StartActivity("axial.flow.fiber.dump")

            if not (isNull activity) then
                for KeyValue(name, value) in tags do
                    activity.SetTag(name, value) |> ignore
        | current -> current.AddEvent(ActivityEvent("axial.flow.fiber.dump", tags = tags)) |> ignore

/// <summary>Flow-native helpers for application-defined metrics over <see cref="T:System.Diagnostics.Metrics.Meter" />.</summary>
[<RequireQualifiedAccess>]
module Metrics =
    /// <summary>Creates a meter for application metrics.</summary>
    let meter (name: string) : System.Diagnostics.Metrics.Meter = new System.Diagnostics.Metrics.Meter(name)

    /// <summary>Creates a monotonic counter on the supplied meter.</summary>
    let counter (meter: System.Diagnostics.Metrics.Meter) (name: string) : System.Diagnostics.Metrics.Counter<int64> =
        meter.CreateCounter<int64>(name)

    /// <summary>Creates a histogram on the supplied meter.</summary>
    let histogram (meter: System.Diagnostics.Metrics.Meter) (name: string) : System.Diagnostics.Metrics.Histogram<float> =
        meter.CreateHistogram<float>(name)

    /// <summary>Creates an observable gauge whose value is read on collection.</summary>
    let gauge
        (meter: System.Diagnostics.Metrics.Meter)
        (name: string)
        (measure: unit -> float)
        : System.Diagnostics.Metrics.ObservableGauge<float> =
        meter.CreateObservableGauge<float>(name, System.Func<float>(measure))

    /// <summary>Records an increment on a counter.</summary>
    let add (counter: System.Diagnostics.Metrics.Counter<int64>) (value: int64) : Flow<'env, 'error, unit> =
        Flow.delay (fun () ->
            counter.Add value
            Flow.succeed ())

    /// <summary>Records a value on a histogram.</summary>
    let record (histogram: System.Diagnostics.Metrics.Histogram<float>) (value: float) : Flow<'env, 'error, unit> =
        Flow.delay (fun () ->
            histogram.Record value
            Flow.succeed ())
