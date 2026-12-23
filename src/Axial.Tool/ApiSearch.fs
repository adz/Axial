/// Lookup, near names, stem twins and ranked search for `axial api`.
module internal Axial.Tool.ApiSearch
open System
open Axial.Tool.ApiSignatures
let normalizeQuery (query: string) = query.Trim().Trim('`').TrimStart('.')
let private ignoreModuleSuffix (name: string) =
    if name.EndsWith("Module", StringComparison.Ordinal) then name.Substring(0, name.Length - 6) else name
let matchContainer (model: Model) (query: string) =
    let normalized = normalizeQuery query
    let normalizedIgnoreModule = ignoreModuleSuffix normalized
    model.Containers
    |> List.filter (fun c ->
        c.FullName.Equals(normalized, StringComparison.OrdinalIgnoreCase) || c.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)
        || c.ShortName.Equals(normalized, StringComparison.OrdinalIgnoreCase)
        || c.FullName.Equals(normalizedIgnoreModule, StringComparison.OrdinalIgnoreCase)
        || ignoreModuleSuffix c.FullName = normalizedIgnoreModule)
    |> List.sortBy (fun c -> match c.Kind with Union -> 0 | Module -> 1 | _ -> 2)
let private editDistance (a: string) (b: string) =
    let a, b = a.ToLowerInvariant(), b.ToLowerInvariant()
    let d = Array2D.init (a.Length + 1) (b.Length + 1) (fun i j -> if i = 0 then j elif j = 0 then i else 0)
    for i in 1 .. a.Length do
        for j in 1 .. b.Length do
            let cost = if a[i - 1] = b[j - 1] then 0 else 1
            d[i, j] <- min (min (d[i - 1, j] + 1) (d[i, j - 1] + 1)) (d[i - 1, j - 1] + cost)
    d[a.Length, b.Length]
let nearestNames (model: Model) (query: string) =
    let candidates =
        match query.LastIndexOf '.' with
        | -1 -> model.Entries |> List.map (fun e -> e.FullName, query, e.DisplayName)
        | index ->
            let containerQuery, memberQuery = query.Substring(0, index), query.Substring(index + 1)
            match matchContainer model containerQuery with
            | container :: _ when not container.Members.IsEmpty || not container.Cases.IsEmpty ->
                (container.Cases @ container.Members) |> List.map (fun e -> e.FullName, memberQuery, e.DisplayName)
            | _ -> model.Entries |> List.map (fun e -> e.FullName, query, e.DisplayName)
    if candidates.IsEmpty then [] else
    let scored = candidates |> List.map (fun (full, target, display) -> full, editDistance target display) |> List.sortBy snd
    let best = scored |> List.head |> snd
    scored |> List.filter (fun (_, d) -> d <= best + 1) |> List.truncate 5 |> List.map fst |> List.distinct
let private commonPrefixLength (a: string) (b: string) =
    let a, b = a.ToLowerInvariant(), b.ToLowerInvariant()
    let mutable i = 0
    while i < min a.Length b.Length && a[i] = b[i] do i <- i + 1
    i
let nearTwins (entry: Entry) (entries: Entry list) =
    entries
    |> List.filter (fun other ->
        other.CompiledContainer = entry.CompiledContainer && other.FullName <> entry.FullName
        && commonPrefixLength entry.DisplayName other.DisplayName >= max 3 (min entry.DisplayName.Length other.DisplayName.Length * 3 / 5))
    |> List.sortByDescending (fun other -> commonPrefixLength entry.DisplayName other.DisplayName, other.DisplayName.Length)
    |> List.truncate 5
let private synonymGroups =
    [ [ "deadline"; "timeout" ]; [ "safely"; "safe"; "atomic"; "atomically" ]
      [ "parallel"; "concurrent"; "concurrently"; "concurrency" ]; [ "retry"; "retries"; "again" ]
      [ "stop"; "cancel"; "cancels"; "cancelled"; "interrupt"; "interrupts"; "interruption" ] ]
let private stem (token: string) =
    if token.Length > 3 && token.EndsWith("s", StringComparison.Ordinal) then token.Substring(0, token.Length - 1) else token
let private synonyms (token: string) =
    let token = stem (token.ToLowerInvariant())
    match synonymGroups |> List.tryFind (List.exists (fun w -> stem w = token)) with
    | Some words -> words |> List.map stem |> Set.ofList
    | None -> Set.singleton token
let private words (text: string) =
    let builder = Text.StringBuilder()
    let result = ResizeArray<string>()
    let flush () =
        if builder.Length > 0 then result.Add(stem (builder.ToString().ToLowerInvariant())); builder.Clear() |> ignore
    for ch in text do
        if Char.IsLetterOrDigit ch || ch = '_' then
            if Char.IsUpper ch && builder.Length > 0 then flush ()
            builder.Append(Char.ToLowerInvariant ch) |> ignore
        else flush ()
    flush ()
    Seq.toList result
let private entryWords (entry: Entry) =
    let name = words (entry.FullName + " " + entry.DisplayName)
    let summary = entry.Doc |> Option.map (fun d -> words d.Summary) |> Option.defaultValue []
    let other =
        entry.Doc
        |> Option.map (fun d -> words (String.concat " " ([ d.Remarks; d.Example |> Option.defaultValue ""; d.Returns |> Option.defaultValue "" ] @ (d.Params |> List.map snd))))
        |> Option.defaultValue []
    Set.ofSeq name, Set.ofSeq summary, Set.ofSeq other
let private collapseTwin (entry: Entry) =
    let name = entry.DisplayName
    let baseName =
        if name.EndsWith("Async", StringComparison.Ordinal) then name.Substring(0, name.Length - 5)
        elif name.EndsWith("With", StringComparison.Ordinal) then name.Substring(0, name.Length - 4)
        else name
    entry.CompiledContainer + "." + baseName.ToLowerInvariant()
let findHits (model: Model) (query: string) =
    let lower = query.ToLowerInvariant().Trim()
    let expanded = lower.Replace("time limit", "timeout").Replace("write file safely", "write file atomic")
    let queryTokens = words expanded
    let docs = model.Entries |> List.map (fun e -> e, entryWords e)
    let total = max 1 docs.Length
    let frequency token =
        docs |> List.filter (fun (_, (n, s, o)) -> Set.contains token n || Set.contains token s || Set.contains token o) |> List.length
    let tokenSets =
        queryTokens |> List.map (fun token ->
            let aliases = synonyms token
            let df = aliases |> Seq.map frequency |> Seq.max |> max 1
            aliases, 1.0 + Math.Log(float total / float (1 + df)))
    let scoreEntry (entry: Entry, (name, summary, other)) =
        let mutable score, matched = 0.0, 0
        for aliases, idf in tokenSets do
            let inSet (set: Set<string>) = aliases |> Set.exists (fun alias -> Set.contains alias set)
            let nameHit, summaryHit, otherHit = inSet name, inSet summary, inSet other
            if nameHit || summaryHit || otherHit then matched <- matched + 1
            if nameHit then score <- score + 12.0 * idf
            if aliases.Contains(stem (entry.DisplayName.ToLowerInvariant())) then score <- score + 18.0 * idf
            if summaryHit then score <- score + 4.0 * idf
            if otherHit then score <- score + 1.2 * idf
        let count = List.length queryTokens
        if count > 0 && matched < count then score <- score * (float matched / float count) * 0.8 + score * 0.2
        if lower <> "" && entry.FullName.ToLowerInvariant().Contains lower then score <- score + 20.0
        entry, score
    docs
    |> List.map scoreEntry
    |> List.filter (fun (_, s) -> s > 0.0)
    |> List.sortWith (fun (l, ls) (r, rs) ->
        let byScore = if rs < ls then -1 elif rs > ls then 1 else 0
        if byScore <> 0 then byScore else String.CompareOrdinal(l.FullName, r.FullName))
    |> List.fold (fun (seen: Set<string>, acc: Entry list) (entry, _) ->
        let key = collapseTwin entry
        if seen.Contains key then seen, acc else seen.Add key, entry :: acc) (Set.empty, [])
    |> snd |> List.rev |> List.truncate 10
