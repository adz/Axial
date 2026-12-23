/// `axial api` reads XML docs and compiled metadata of restored packages; it never loads or runs them.
module Axial.Tool.Api
open System
open System.Text.Encodings.Web
open Axial.Tool.ApiPackages
open Axial.Tool.ApiSignatures
open Axial.Tool.ApiSearch
type ApiEntryInfo =
    { FullName: string; Signature: string option; Kind: string; ContainerFullName: string; MemberName: string; DisplayName: string }
type ApiContainerInfo =
    { FullName: string; CompiledName: string; Arity: int; Kind: string; Members: ApiEntryInfo list; Cases: ApiEntryInfo list }
let private entryInfo (entry: Entry) =
    { FullName = entry.FullName; Signature = entry.Signature
      Kind = (match entry.Kind with ModuleFunction -> "ModuleFunction" | ModuleValue -> "ModuleValue" | MemberMethod -> "MemberMethod" | MemberProperty -> "MemberProperty" | UnionCase -> "UnionCase" | Field -> "Field")
      ContainerFullName = entry.ContainerFullName; MemberName = entry.MemberName; DisplayName = entry.DisplayName }
/// Read-only inventory used by the compiler-comparison test.
let inventory (cacheRoot: string) =
    match fromCache cacheRoot with
    | Error error -> failwith error
    | Ok source ->
        let model = loadModel source
        let entries = model.Entries |> List.map entryInfo
        let containers =
            model.Containers |> List.map (fun c ->
                let _, arity = splitGenericName c.CompiledName
                { FullName = c.FullName; CompiledName = c.CompiledName; Arity = arity
                  Kind = (match c.Kind with Module -> "Module" | Union -> "Union" | Object -> "Object" | Record -> "Record" | Interface -> "Interface")
                  Members = c.Members |> List.map entryInfo; Cases = c.Cases |> List.map entryInfo })
        entries, containers
let private jsonString (value: string) = "\"" + JavaScriptEncoder.Default.Encode(value) + "\""
let private jsonOption value = match value with Some(v: string) -> jsonString v | None -> "null"
let private firstSentence (text: string) =
    let text = text.Trim()
    let mutable index, cut = 0, -1
    while index < text.Length && cut < 0 do
        if text[index] = '.' && (index + 1 = text.Length || Char.IsWhiteSpace text[index + 1]) then cut <- index
        index <- index + 1
    if cut >= 0 then text.Substring(0, cut + 1) elif text = "" then "" else text
let private firstSentences (count: int) (text: string) =
    let mutable rest = text.Trim()
    let result = ResizeArray<string>()
    let mutable done' = false
    while not done' && result.Count < count && rest <> "" do
        let mutable index, cut = 0, -1
        while index < rest.Length && cut < 0 do
            if rest[index] = '.' && (index + 1 = rest.Length || Char.IsWhiteSpace rest[index + 1]) then cut <- index
            index <- index + 1
        if cut >= 0 then result.Add(rest.Substring(0, cut + 1).Trim()); rest <- rest.Substring(cut + 1).Trim()
        else result.Add rest; done' <- true
    String.concat " " (Seq.toList result)
let private wrap (width: int) (text: string) =
    let lines = ResizeArray<string>()
    for paragraph in text.Split('\n') do
        let paragraph = paragraph.Trim()
        if paragraph = "" then lines.Add "" else
        let current = Text.StringBuilder()
        for word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries) do
            if current.Length > 0 && current.Length + 1 + word.Length > width then
                lines.Add(current.ToString()); current.Clear() |> ignore
            if current.Length > 0 then current.Append(' ') |> ignore
            current.Append(word) |> ignore
        if current.Length > 0 then lines.Add(current.ToString())
    Seq.toList lines
let private limitColumn (width: int) (line: string) =
    if line.Length <= width then line else line.Substring(0, width - 1).TrimEnd() + "…"
let private entryLine (entry: Entry) =
    let signature = entry.Signature |> Option.defaultValue "(signature unknown: metadata cannot tell a value from a unit function)"
    let summary = entry.Doc |> Option.map (fun d -> firstSentence d.Summary) |> Option.defaultValue ""
    limitColumn 150 (if summary = "" then $"{entry.FullName} : {signature}" else $"{entry.FullName} : {signature} — {summary}")
let private stemKey (name: string) =
    let mutable index = 1
    while index < name.Length && Char.IsLower name[index] do index <- index + 1
    name.Substring(0, index).ToLowerInvariant()
let private groupedListing (header: string list) (entries: Entry list) =
    let groups = entries |> List.sortBy (fun e -> e.DisplayName.ToLowerInvariant(), e.FullName) |> List.groupBy (fun e -> stemKey e.DisplayName)
    let lines = ResizeArray<string>()
    for key, group in groups do
        let names = group |> List.map _.FullName
        let mutable line = key + ": "
        for name in names do
            let piece = if line.EndsWith(": ", StringComparison.Ordinal) then name else ", " + name
            if line.Length + piece.Length > 118 then lines.Add(line); line <- "  " + name else line <- line + piece
        lines.Add line
    header @ Seq.toList lines
let private unionLines (container: Container) (full: bool) =
    let lines = ResizeArray<string>()
    lines.Add($"{container.FullName} ({container.PackageId} {container.Version})")
    lines.Add(container.Signature |> Option.defaultValue $"type {container.FullName}")
    match container.Doc with
    | Some doc ->
        if doc.Summary <> "" then lines.Add(""); lines.AddRange(wrap 96 doc.Summary)
        if doc.Remarks <> "" then
            lines.Add(""); lines.AddRange(wrap 96 (if full then doc.Remarks else firstSentences 3 doc.Remarks))
    | None -> lines.Add("No XML documentation for this member in the package.")
    if not container.Cases.IsEmpty then
        lines.Add("")
        for c in container.Cases do
            let summary = c.Doc |> Option.map (fun d -> " — " + d.Summary) |> Option.defaultValue ""
            lines.Add(limitColumn 120 ((c.Signature |> Option.defaultValue c.DisplayName) + summary))
    if full then Seq.toList lines else lines |> Seq.truncate 25 |> Seq.toList
let private detailLines (entry: Entry) (model: Model) (full: bool) =
    let lines = ResizeArray<string>()
    lines.Add($"{entry.FullName} ({entry.PackageId} {entry.Version})")
    lines.Add(entry.Signature |> Option.defaultValue "Signature not shown: compiled metadata cannot tell whether this parameterless member is a value or takes unit.")
    if full && entry.Signature |> Option.exists (fun signature -> signature.Contains "'") then
        lines.Add("Constraints note: F# equality/comparison and static constraints are unknown from compiled metadata.")
    match entry.Doc with
    | Some doc ->
        if doc.Summary <> "" then lines.Add(""); lines.AddRange(wrap 96 doc.Summary)
        match doc.Example with
        | Some example ->
            lines.Add(""); lines.Add("Example:")
            for line in example.Split('\n') do lines.Add(limitColumn 120 line)
        | None -> ()
        if doc.Remarks <> "" then
            lines.Add(""); lines.AddRange(wrap 96 (if full then doc.Remarks else firstSentences 3 doc.Remarks))
        match doc.Returns with Some returns -> lines.Add(limitColumn 120 $"Returns: {returns}") | None -> ()
    | None -> lines.Add(""); lines.Add("No XML documentation for this member in the package.")
    let twins = nearTwins entry model.Entries
    if not twins.IsEmpty then
        lines.Add(""); lines.Add("Near twins:")
        for twin in twins do
            let signature = twin.Signature |> Option.defaultValue ""
            let summary = twin.Doc |> Option.map (fun d -> firstSentence d.Summary) |> Option.defaultValue ""
            let baseLine = $"  {twin.FullName} : {signature}"
            lines.Add(limitColumn 120 (if summary = "" then baseLine else baseLine + " — " + summary))
    if full then Seq.toList lines else lines |> Seq.truncate 25 |> Seq.toList
let private containerDetail (container: Container) (full: bool) =
    match container.Kind with
    | Union -> unionLines container full
    | _ ->
        let header = [ $"{container.FullName} ({container.PackageId} {container.Version})"; match container.Doc with Some d when d.Summary <> "" -> d.Summary | _ -> () ]
        groupedListing header container.Members
let private memberLookup (model: Model) (query: string) =
    let direct = model.Entries |> List.tryFind (fun e -> e.FullName.Equals(normalizeQuery query, StringComparison.OrdinalIgnoreCase))
    match direct with
    | Some entry -> Some entry
    | None ->
        match query.LastIndexOf '.' with
        | -1 -> None
        | index ->
            let containerQuery, memberQuery = query.Substring(0, index), query.Substring(index + 1)
            matchContainer model containerQuery
            |> List.tryPick (fun container ->
                (container.Cases @ container.Members) |> List.tryFind (fun e ->
                    e.MemberName.Equals(memberQuery, StringComparison.OrdinalIgnoreCase)
                    || e.DisplayName.Equals(memberQuery, StringComparison.OrdinalIgnoreCase)
                    || e.DisplayName.Trim('(', ')').Equals(memberQuery.Trim('(', ')'), StringComparison.OrdinalIgnoreCase)))
let private emitError asJson code message exitCode =
    if asJson then Console.WriteLine($"{{\"schema\":\"axial.api.v1\",\"command\":\"api\",\"status\":\"error\",\"errorCode\":{jsonString code},\"message\":{jsonString message}}}")
    else eprintfn "%s" message
    exitCode
let private emitText asJson text extra exitCode =
    if asJson then Console.WriteLine($"{{\"schema\":\"axial.api.v1\",\"command\":\"api\",\"status\":\"ok\",\"errorCode\":null,\"message\":{jsonString text}{extra}}}")
    else printfn "%s" text
    exitCode
let private handleFind (model: Model) (source: SourceInfo) (query: string) asJson =
    let hits = findHits model query |> List.map entryLine
    if hits.IsEmpty then
        let nearest = nearestNames model query
        emitError asJson "AXIAL_API_UNKNOWN" ($"No API matches '{query}'." + (if nearest.IsEmpty then "" else " Nearest: " + String.concat ", " nearest)) 1
    else
        let text = (if source.FromCache then source.Notice + "\n" else "") + String.concat "\n" hits
        let extra = ",\"hits\":[" + (hits |> List.map jsonString |> String.concat ",") + "],\"source\":" + jsonString (if source.FromCache then "cache" else "project")
        emitText asJson text extra 0
let private handleQuery (model: Model) (source: SourceInfo) (query: string) (full: bool) asJson =
    match memberLookup model query with
    | Some entry ->
        let text = (if source.FromCache then source.Notice + "\n" else "") + String.concat "\n" (detailLines entry model full)
        let extra =
            ",\"name\":" + jsonString entry.FullName + ",\"package\":" + jsonString entry.PackageId
            + ",\"version\":" + jsonString entry.Version + ",\"signature\":" + jsonOption entry.Signature
            + ",\"summary\":" + jsonOption (entry.Doc |> Option.map _.Summary)
            + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
        emitText asJson text extra 0
    | None ->
        match source.Packages |> List.tryFind (fun p -> p.Id.Equals(normalizeQuery query, StringComparison.OrdinalIgnoreCase)) with
        | Some pkg ->
            let entries = model.Entries |> List.filter (fun e -> e.PackageId.Equals(pkg.Id, StringComparison.OrdinalIgnoreCase) && e.Version = pkg.Version)
            let text = String.concat "\n" (groupedListing [ $"{pkg.Id} {pkg.Version}"; if source.FromCache then source.Notice ] entries)
            let extra = ",\"package\":" + jsonString pkg.Id + ",\"version\":" + jsonString pkg.Version + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
            emitText asJson text extra 0
        | None ->
            match matchContainer model query with
            | container :: _ ->
                let text = String.concat "\n" (containerDetail container full)
                let extra = ",\"name\":" + jsonString container.FullName + ",\"package\":" + jsonString container.PackageId + ",\"version\":" + jsonString container.Version + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
                emitText asJson text extra 0
            | [] ->
                let nearest = nearestNames model query
                emitError asJson "AXIAL_API_UNKNOWN" ($"No API matches '{query}'." + (if nearest.IsEmpty then "" else " Nearest: " + String.concat ", " nearest)) 1
let private parseArgs (args: string list) =
    let rec loop (name: string option) (find: string option) (project: string option) (full: bool) = function
        | [] -> Ok(name, find, project, full)
        | "--find"::query::rest -> loop name (Some query) project full rest
        | "--project"::path::rest -> loop name find (Some path) full rest
        | "--full"::rest -> loop name find project true rest
        | "--json"::rest -> loop name find project full rest
        | argument::rest when not (argument.StartsWith("--", StringComparison.Ordinal)) && name.IsNone -> loop (Some argument) find project full rest
        | _ -> Error "Usage: axial api <name> | axial api --find <text> | axial api --project <path> <name> [--full] [--json]"
    loop None None None false args
let private run (root: string) (asJson: bool) (args: string list) =
    let usage = "Usage: axial api <name> | axial api --find <text> | axial api --project <path> <name> [--full] [--json]"
    match parseArgs args with
    | Error usage -> emitError asJson "AXIAL_USAGE" usage 1
    | Ok(name, find, project, full) ->
        match discover root project with
        | Error message -> emitError asJson "AXIAL_API_NOT_FOUND" message 2
        | Ok source ->
            let model = loadModel source
            if model.Containers.IsEmpty && model.Entries.IsEmpty then
                emitError asJson "AXIAL_API_NOT_FOUND" "Selected packages were found, but no API metadata could be read." 2
            else match find, name with
                 | Some query, _ when query.Trim() <> "" -> handleFind model source query asJson
                 | _, Some query -> handleQuery model source query full asJson
                 | _ -> emitError asJson "AXIAL_USAGE" usage 1
let internal command (root: string) (asJson: bool) (args: string list) = run root asJson args
