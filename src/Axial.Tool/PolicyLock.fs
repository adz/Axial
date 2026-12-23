namespace Axial.Tool

open System
open System.IO
open System.Diagnostics
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open Axial.Guardrails.Policy

module PolicyLock =
    [<Literal>]
    let ConfigName = "Axial.Guardrails.toml"
    [<Literal>]
    let DefaultBaseline = "Axial.Guardrails.baseline"
    [<Literal>]
    let LockName = "Axial.Guardrails.lock"

    type BaselineEntry = { Rule: string; File: string; Fingerprint: string; Count: int }
    /// What a capability definition contributes to policy strength: its level and the APIs it covers.
    type Definition = { Level: string; Replaces: Set<string> }
    type Snapshot =
        { Version: int; BaselinePath: string; Hashes: Map<string,string>; Baseline: BaselineEntry list; BaselineRoles: Map<string,Set<string>>
          Rules: Map<string,string>; Capabilities: Set<string>; Boundaries: Set<string>; Suppressions: Set<string>
          /// Capability definitions in the repository's `.capability.toml` files, by name.
          Definitions: Map<string, Definition>
          /// The files each project claims for each capability (`AxialCapability` metadata on Compile items).
          Claims: Map<string * string, Set<string>> }
    type ChangeSummary =
        { RulesDowngraded: string list; BaselineAdded: BaselineEntry list; SuppressionsAdded: string list
          BoundariesAdded: string list; CapabilitiesLoosened: string list; ProtectedChanged: string list }
    type Approval = Normal | BaselineRule of string

    let knownRules = set [
        "effects.ambient"; "domain.async-return"; "domain.whole-environment"; "domain.service-provider"; "test.integrity"; "test.wait-for-facts"
        "blocking.async"; "blocking.get-result"; "blocking.get-result-outside"; "blocking.get-result-unit"; "blocking.get-result-unit-outside"
        "blocking.task-result"; "blocking.task-result-outside"; "blocking.task-wait"; "blocking.value-task-result"; "clock.datetime"
        "clock.datetimeoffset"; "clock.local-timezone"; "clock.stopwatch"; "clock.task-delay"; "clock.tick-count"; "console.any"; "console.printf"; "console.streams"; "environment.processor-count"
        "environment.state"; "filesystem.directory"; "filesystem.file"; "filesystem.watcher"; "guid.new"; "http.new-client"
        "network.pipe-client"; "network.pipe-server"; "network.socket"; "network.tcp-client"; "network.tcp-listener"; "network.udp-client"
        "process.start"; "random.cryptographic"; "random.new"; "scope.run"; "sleep.thread"; "websocket.new-client" ]

    let private relative root path = Path.GetRelativePath(root, path).Replace('\\','/')
    let internal repositoryFiles root =
        // Bounded: a hung git fails this check instead of hanging every build that runs it.
        let code, output, _ = Command.run root "git" [ "ls-files"; "-z"; "--cached"; "--others"; "--exclude-standard" ] 120000 false
        if code = 0 then
            output.Split('\000',StringSplitOptions.RemoveEmptyEntries) |> Array.map(fun path -> Path.Combine(root,path)) |> Array.filter File.Exists
        else
            let skipped = set [ ".git"; ".livedocs"; ".fsdocs"; "node_modules"; "artifacts"; "bin"; "obj"; "output" ]
            let rec walk directory = seq {
                yield! Directory.EnumerateFiles(directory)
                for child in Directory.EnumerateDirectories(directory) do
                    // Enumeration is not permission to follow a link: a directory symlink can escape or cycle.
                    if not(skipped.Contains(Path.GetFileName child)) && not(DirectoryInfo(child).Attributes.HasFlag FileAttributes.ReparsePoint) then yield! walk child }
            walk root |> Seq.toArray
    let private sha256 path =
        use stream = File.OpenRead path
        SHA256.HashData(stream) |> Convert.ToHexString |> fun x -> x.ToLowerInvariant()

    let internal baselineEntries path =
        if not (File.Exists path) then [] else
        File.ReadLines path |> Seq.choose (fun line ->
            let line = line.Trim()
            if line = "" || line.StartsWith("#") then None else
            let parts = line.Split('\t')
            if parts.Length < 3 then failwith $"malformed baseline entry: {line}"
            let m = Regex.Match(parts[2], "^(.*?)(?: x([0-9]+))?$")
            Some { Rule=parts[0]; File=parts[1]; Fingerprint=m.Groups[1].Value; Count=if m.Groups[2].Success then int m.Groups[2].Value else 1 })
        |> Seq.sortBy (fun x -> x.Rule,x.File,x.Fingerprint) |> Seq.toList

    let private policyRules (config: Config) =
        config.Rules |> Seq.collect (fun roleRules -> roleRules.Value |> Seq.map (fun rule ->
            let role = match roleRules.Key with Domain->"domain"|Capabilities->"capabilities"|Services->"services"|Host->"host"|Test->"test"
            let level = match rule.Value with Allow->"allow"|Warn->"warn"|Deny->"deny"|Forbid->"forbid"
            $"{role}/{rule.Key}", level)) |> Map.ofSeq

    let private sourceFilesForProject root (project: string) =
        let directory = Path.GetDirectoryName project
        let contain (path: string) =
            let full = if Path.IsPathRooted path then Path.GetFullPath path else Path.GetFullPath(Path.Combine(directory,path))
            if Axial.Guardrails.Policy.isRepositorySource root full then Some full else None
        let explicitFiles = Regex.Matches(File.ReadAllText project, "Compile\\s+Include=\"([^\"]+\\.fs)\"") |> Seq.cast<Match> |> Seq.choose (fun m -> contain m.Groups[1].Value) |> Seq.filter File.Exists |> Seq.toArray
        if explicitFiles.Length > 0 then explicitFiles else Directory.GetFiles(directory,"*.fs",SearchOption.TopDirectoryOnly) |> Array.choose contain

    /// Each ordinary `//` comment in a source file, from its `//` to the end of the line. Strings, XML docs (`///`)
    /// and block comments are skipped, as the analyzer skips them, so a directive quoted in a message or a doc is
    /// not an allowance. The lock snapshot and policy review both read comments through it.
    let ordinaryLineComments (text: string) =
        let mutable depth = 0
        let mutable triple = false
        let mutable verbatim = false
        [ for line in text.Replace("\r\n", "\n").Split('\n') do
            let mutable i = 0
            let mutable quoted = false
            while i < line.Length do
                let at (value: string) = line.IndexOf(value, i, StringComparison.Ordinal) = i
                if depth > 0 then
                    if at "(*" then depth <- depth + 1; i <- i + 2
                    elif at "*)" then depth <- depth - 1; i <- i + 2
                    else i <- i + 1
                elif triple then
                    if at "\"\"\"" then triple <- false; i <- i + 3 else i <- i + 1
                elif verbatim then
                    if at "\"\"" then i <- i + 2
                    elif at "\"" then verbatim <- false; i <- i + 1
                    else i <- i + 1
                elif quoted then
                    if at "\\" then i <- min line.Length (i + 2)
                    elif at "\"" then quoted <- false; i <- i + 1
                    else i <- i + 1
                elif at "///" then i <- line.Length
                elif at "//" then
                    yield line.Substring(i).Trim()
                    i <- line.Length
                elif at "(*" then depth <- 1; i <- i + 2
                elif at "\"\"\"" then triple <- true; i <- i + 3
                elif at "@\"" then verbatim <- true; i <- i + 2
                elif at "\"" then quoted <- true; i <- i + 1
                else i <- i + 1 ]

    /// A recorded allowance or note with its rule named: `// axial-allow-AXG001: …` (before 0.16) reads as
    /// `// axial-allow-raw-effect: …`, so a lock or a commit from before 0.16 compares with the current one.
    let namedSuppression (value: string) =
        Regex.Replace(value, @"(axial-allow-(?:file-)?|axial-note\s+)(AXG[0-9]{3})\b",
                      (fun (m: Match) -> m.Groups[1].Value + Axial.Guardrails.RuleNames.nameOf m.Groups[2].Value), RegexOptions.IgnoreCase)

    let private suppressions root ignores (files: string array) =
        files |> Seq.filter (fun p ->
            p.EndsWith(".fs",StringComparison.Ordinal)
            && Axial.Guardrails.Policy.isRepositorySource root p
            && not (ignores |> List.exists (fun pattern -> matchesGlob pattern (relative root p))))
        |> Seq.collect (fun path ->
            File.ReadAllText path
            |> ordinaryLineComments
            |> Seq.choose (fun text ->
                let matched=Regex.Match(text,"//\\s*(axial-allow-(?:file-)?[A-Za-z][A-Za-z0-9-]*[A-Za-z0-9]|axial-note\\s+[A-Za-z][A-Za-z0-9-]*[A-Za-z0-9])\\s*:(.*)$", RegexOptions.IgnoreCase)
                if matched.Success then Some(namedSuppression $"// {matched.Groups[1].Value}:{matched.Groups[2].Value.Trim()}") else None)
            |> Seq.countBy id
            |> Seq.collect (fun (text,count) ->
                seq { for occurrence in 1..count -> $"{relative root path}\t{occurrence}\t{text}" }))
        |> Set.ofSeq

    let private mandatoryPaths root (files: string array) baseline config =
        let relativeFiles = files |> Array.map(relative root)
        seq {
            yield ConfigName; yield baseline
            yield! relativeFiles |> Seq.filter(fun p ->
                let name=Path.GetFileName p
                name=".editorconfig" || name.EndsWith(".globalconfig",StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Directory.Build.",StringComparison.Ordinal)
                || p.EndsWith(".props",StringComparison.Ordinal) || p.EndsWith(".targets",StringComparison.Ordinal))
            for pattern in config.Protected do
                let rx = "^" + Regex.Escape(pattern).Replace("\\*\\*",".*").Replace("\\*","[^/]*").Replace("\\?","[^/]") + "$"
                yield! files |> Seq.map (relative root) |> Seq.filter (fun p -> Regex.IsMatch(p,rx)) }
        |> Seq.distinct |> Seq.filter ((<>) LockName)
        |> Seq.filter (fun path -> Axial.Guardrails.Policy.isRepositorySource root (Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))))
        |> Seq.sort |> Seq.toList

    /// Capability definitions in the repository: every `.capability.toml` file, parsed as the analyzers parse it.
    let private definitions root (files: string array) =
        files
        |> Array.filter (fun path -> path.EndsWith(".capability.toml", StringComparison.OrdinalIgnoreCase))
        |> Array.map (fun path ->
            match Axial.Guardrails.EffectCatalog.parseDefinition (File.ReadAllText path) with
            | Ok(capability, rules) ->
                let level = match capability.Level with Axial.Guardrails.EffectCatalog.Guide -> "guide" | Axial.Guardrails.EffectCatalog.Enforce -> "enforce"
                capability.Name, { Level = level; Replaces = rules |> List.map (fun rule -> Axial.Guardrails.EffectCatalog.formatMatch rule.Match) |> Set.ofList }
            | Error error -> failwith $"capability definition {relative root path}: {error}")
        |> Map.ofArray

    /// The files each project claims per capability, read from the project files as written: AxialCapability metadata
    /// (an attribute or a child element) on Compile items, each naming one or more files and capabilities.
    let private claims root (files: string array) =
        files
        |> Seq.filter (fun path -> path.EndsWith(".fsproj", StringComparison.Ordinal))
        |> Seq.collect (fun project ->
            let document = try Some(System.Xml.Linq.XDocument.Load project) with _ -> None
            match document with
            | None -> Seq.empty
            | Some document ->
                document.Descendants()
                |> Seq.filter (fun element -> element.Name.LocalName = "Compile")
                |> Seq.collect (fun item ->
                    let attribute name = item.Attribute(System.Xml.Linq.XName.Get name) |> Option.ofObj |> Option.map _.Value
                    let child = item.Elements() |> Seq.tryFind (fun element -> element.Name.LocalName = "AxialCapability") |> Option.map _.Value
                    let split (value: string) = value.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                    match attribute "Include", attribute "AxialCapability" |> Option.orElse child with
                    | Some included, Some names ->
                        let directory = Path.GetDirectoryName project
                        seq {
                            for file in split included do
                                for name in split names do
                                    let full = Path.GetFullPath(Path.Combine(directory, file.Replace('\\', Path.DirectorySeparatorChar)))
                                    yield (relative root project, name), relative root full }
                    | _ -> Seq.empty))
        |> Seq.groupBy fst
        |> Seq.map (fun (key, entries) -> key, entries |> Seq.map snd |> Set.ofSeq)
        |> Map.ofSeq

    /// How capabilities moved between two snapshots: loosening needs review, tightening does not. Removing a definition,
    /// one of its `replaces` entries, or lowering it to `guide` loosens; so does a project claiming a capability for more
    /// files than before. Renaming or moving a claimed file keeps the count, so it is neither.
    let capabilityChanges old current =
        let loosened = ResizeArray<string>()
        let tightened = ResizeArray<string>()
        for KeyValue(name, before) in old.Definitions do
            match current.Definitions.TryFind name with
            | None -> loosened.Add $"{name}: definition removed"
            | Some after ->
                if before.Level = "enforce" && after.Level = "guide" then loosened.Add $"{name}: level enforce -> guide"
                elif before.Level = "guide" && after.Level = "enforce" then tightened.Add $"{name}: level guide -> enforce"
                for entry in Set.difference before.Replaces after.Replaces do loosened.Add $"{name}: no longer replaces {entry}"
                for entry in Set.difference after.Replaces before.Replaces do tightened.Add $"{name}: replaces {entry}"
        for KeyValue(name, _) in current.Definitions do
            if not (old.Definitions.ContainsKey name) then tightened.Add $"{name}: defined"
        for key in Set.union (old.Claims.Keys |> Set.ofSeq) (current.Claims.Keys |> Set.ofSeq) do
            let project, capability = key
            let before = old.Claims.TryFind key |> Option.defaultValue Set.empty
            let after = current.Claims.TryFind key |> Option.defaultValue Set.empty
            let files = if after.IsEmpty then "no files" else String.concat ", " after
            if after.Count > before.Count then loosened.Add $"{project}: {capability} claimed by {files} (was {before.Count})"
            elif after.Count < before.Count then tightened.Add $"{project}: {capability} claimed by {files} (was {before.Count})"
        List.ofSeq loosened, List.ofSeq tightened

    let inspect root =
        try
            let configPath = Path.Combine(root,ConfigName)
            if not(File.Exists configPath) then Error $"{ConfigName} not found; run 'axial init'" else
            if not (Axial.Guardrails.Policy.isRepositorySource root configPath) then Error $"{ConfigName} resolves outside the repository root" else
            match Axial.Guardrails.Policy.parse root knownRules (File.ReadAllText configPath) with
            | Error errors -> Error(String.concat Environment.NewLine errors)
            | Ok config ->
                let baseline = defaultArg config.Baseline DefaultBaseline
                let baselinePath = Path.Combine(root, baseline)
                if not (Axial.Guardrails.Policy.isRepositorySource root baselinePath) then
                    Error $"baseline path '{baseline}' resolves outside the repository root"
                else
                let files = repositoryFiles root |> Array.filter (Axial.Guardrails.Policy.isRepositorySource root)
                let protectedPaths = mandatoryPaths root files baseline config
                let missing = protectedPaths |> List.filter (fun p -> not(File.Exists(Path.Combine(root,p))))
                if not missing.IsEmpty then Error $"protected file not found: {missing.Head}" else
                let hashes = protectedPaths |> Seq.map (fun p -> p,sha256(Path.Combine(root,p))) |> Map.ofSeq
                let capabilities = config.Files |> List.filter (fun x -> x.Role=Capabilities) |> List.collect _.Patterns |> Set.ofList
                // `[boundaries]` and `[runtime]` are gone: claims (recorded below) took their place.
                let boundaries = Set.empty
                let baselineEntries = baselineEntries baselinePath
                let sourceProjects =
                    files
                    |> Seq.filter (fun path -> path.EndsWith(".fsproj",StringComparison.Ordinal))
                    |> Seq.collect (fun project -> sourceFilesForProject root project |> Seq.map (fun source -> relative root source, relative root project))
                    |> Seq.groupBy fst
                    |> Seq.map(fun (source, entries) -> source, entries |> Seq.map snd |> Set.ofSeq)
                    |> Map.ofSeq
                let baselineRoles =
                    baselineEntries
                    |> Seq.choose(fun entry ->
                        sourceProjects.TryFind entry.File
                        |> Option.map(fun projects ->
                            entry.File,
                            projects
                            |> Seq.choose(fun project -> resolve config project entry.File |> Result.toOption)
                            |> Seq.map(fun resolved -> roleName resolved.Role)
                            |> Set.ofSeq))
                    |> Map.ofSeq
                Ok { Version=2; BaselinePath=baseline; Hashes=hashes; Baseline=baselineEntries; BaselineRoles=baselineRoles; Rules=policyRules config; Capabilities=capabilities; Boundaries=boundaries; Suppressions=suppressions root config.SuppressionIgnores files
                     Definitions=definitions root files; Claims=claims root files }
        with ex -> Error ex.Message

    let serialize snapshot =
        seq {
            yield "version = 2"
            yield $"BASELINE_PATH  {snapshot.BaselinePath}"
            for KeyValue(path,hash) in snapshot.Hashes do yield $"SHA256  {hash}  {path}"
            for x in snapshot.Baseline do yield $"BASELINE  {x.Rule}\t{x.File}\t{x.Fingerprint}\t{x.Count}"
            for KeyValue(file,roles) in snapshot.BaselineRoles do
                for role in roles do yield $"BASELINE_ROLE  {file}\t{role}"
            for KeyValue(rule,level) in snapshot.Rules do yield $"POLICY  {rule}\t{level}"
            for x in snapshot.Capabilities do yield $"CAPABILITY  {x}"
            for x in snapshot.Boundaries do yield $"BOUNDARY  {x}"
            for KeyValue(name,definition) in snapshot.Definitions do
                let replaces = String.concat "|" definition.Replaces
                yield $"DEFINITION  {name}\t{definition.Level}\t{replaces}"
            for KeyValue((project,capability),files) in snapshot.Claims do
                let claimed = String.concat ";" files
                yield $"CLAIM  {project}\t{capability}\t{claimed}"
            for x in snapshot.Suppressions do yield $"SUPPRESSION  {x}" }
        |> String.concat "\n" |> fun x -> x+"\n"

    let parseLock path =
        try
            if not(File.Exists path) then Error $"{LockName} not found. Run 'axial init' to create missing policy artifacts without overwriting the TOML; then have a human review and run 'axial policy approve'." else
            let lines=File.ReadAllLines path
            let fail line message = failwith $"{path}:{line}: {message}; regenerate the lock with 'axial policy approve' after review"
            if lines.Length=0 || not (set ["version = 1"; "version = 2"] |> Set.contains lines[0]) then fail 1 "the first record must be exactly 'version = 1' or 'version = 2'"
            let mutable reviewedPointSeen=false
            let mutable baselinePathSeen=false
            let mutable s={ Version=(if lines[0]="version = 1" then 1 else 2); BaselinePath=DefaultBaseline; Hashes=Map.empty; Baseline=[]; BaselineRoles=Map.empty; Rules=Map.empty; Capabilities=Set.empty; Boundaries=Set.empty; Suppressions=Set.empty; Definitions=Map.empty; Claims=Map.empty }
            let unique line kind key exists = if exists then fail line $"duplicate {kind} record '{key}'"
            for index in 1..lines.Length-1 do
                let lineNumber=index+1
                let line=lines[index]
                if line="version = 1" || line.StartsWith("version = ") then fail lineNumber "duplicate or unsupported version record"
                elif line.StartsWith("REVIEWED_POINT  ") then
                    let value = line.Substring(16)
                    if not (Regex.IsMatch(value, "^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$")) then fail lineNumber "REVIEWED_POINT requires a commit SHA"
                    unique lineNumber "REVIEWED_POINT" value reviewedPointSeen
                    reviewedPointSeen <- true
                elif line.StartsWith("BASELINE_PATH  ") then
                    let value=line.Substring(15)
                    if String.IsNullOrWhiteSpace value then fail lineNumber "BASELINE_PATH requires a non-empty path"
                    unique lineNumber "BASELINE_PATH" value baselinePathSeen
                    baselinePathSeen <- true
                    s <- {s with BaselinePath=value}
                elif line.StartsWith("SHA256  ") then
                    let p=line.Split("  ",StringSplitOptions.None)
                    if p.Length<>3 || p[1].Length<>64 || String.IsNullOrWhiteSpace p[2] || p[1] |> Seq.exists(fun c->not(Uri.IsHexDigit c)) then fail lineNumber "SHA256 requires exactly a 64-hex hash and non-empty path"
                    unique lineNumber "SHA256" p[2] (s.Hashes.ContainsKey p[2]); s <- {s with Hashes=s.Hashes.Add(p[2],p[1])}
                elif line.StartsWith("BASELINE  ") then
                    let p=line.Substring(10).Split('\t')
                    if p.Length<>4 || p[0..2] |> Array.exists String.IsNullOrWhiteSpace then fail lineNumber "BASELINE requires non-empty rule, file, fingerprint, and count fields"
                    let ok,count=Int32.TryParse p[3]
                    if not ok || count<1 then fail lineNumber "BASELINE count must be a positive integer"
                    unique lineNumber "BASELINE" (String.concat "/" p[0..2]) (s.Baseline|>List.exists(fun x->x.Rule=p[0]&&x.File=p[1]&&x.Fingerprint=p[2])); s <- {s with Baseline={Rule=p[0];File=p[1];Fingerprint=p[2];Count=count}::s.Baseline}
                elif line.StartsWith("BASELINE_ROLE  ") then
                    let p=line.Substring(15).Split('\t')
                    if p.Length<>2 || String.IsNullOrWhiteSpace p[0] || not(set["domain";"capabilities";"services";"host";"test"] |> Set.contains p[1]) then fail lineNumber "BASELINE_ROLE requires a non-empty file and valid role"
                    let roles=s.BaselineRoles.TryFind p[0] |> Option.defaultValue Set.empty
                    unique lineNumber "BASELINE_ROLE" (p[0]+"/"+p[1]) (roles.Contains p[1])
                    s <- {s with BaselineRoles=s.BaselineRoles.Add(p[0],roles.Add p[1])}
                elif line.StartsWith("POLICY  ") then
                    let p=line.Substring(8).Split('\t')
                    if p.Length<>2 || String.IsNullOrWhiteSpace p[0] || not(set["allow";"warn";"deny";"forbid"]|>Set.contains p[1]) then fail lineNumber "POLICY requires a non-empty rule and allow/warn/deny/forbid field"
                    unique lineNumber "POLICY" p[0] (s.Rules.ContainsKey p[0]); s <- {s with Rules=s.Rules.Add(p[0],p[1])}
                elif line.StartsWith("CAPABILITY  ") then
                    let value=line.Substring(12)
                    if String.IsNullOrWhiteSpace value then fail lineNumber "CAPABILITY requires a non-empty value"
                    unique lineNumber "CAPABILITY" value (s.Capabilities.Contains value)
                    s <- {s with Capabilities=s.Capabilities.Add value}
                elif line.StartsWith("BOUNDARY  ") then
                    let value=line.Substring(10)
                    if String.IsNullOrWhiteSpace value then fail lineNumber "BOUNDARY requires a non-empty value"
                    unique lineNumber "BOUNDARY" value (s.Boundaries.Contains value)
                    s <- {s with Boundaries=s.Boundaries.Add value}
                elif line.StartsWith("DEFINITION  ") then
                    let p=line.Substring(12).Split('\t')
                    if p.Length<>3 || String.IsNullOrWhiteSpace p[0] || not(set["enforce";"guide"]|>Set.contains p[1]) then fail lineNumber "DEFINITION requires a name, enforce/guide, and its replaces entries"
                    unique lineNumber "DEFINITION" p[0] (s.Definitions.ContainsKey p[0])
                    s <- {s with Definitions=s.Definitions.Add(p[0], { Level=p[1]; Replaces=p[2].Split('|',StringSplitOptions.RemoveEmptyEntries) |> Set.ofArray })}
                elif line.StartsWith("CLAIM  ") then
                    let p=line.Substring(7).Split('\t')
                    if p.Length<>3 || p |> Array.exists String.IsNullOrWhiteSpace then fail lineNumber "CLAIM requires a project, a capability and its files"
                    unique lineNumber "CLAIM" (p[0]+"/"+p[1]) (s.Claims.ContainsKey(p[0],p[1]))
                    s <- {s with Claims=s.Claims.Add((p[0],p[1]), p[2].Split(';',StringSplitOptions.RemoveEmptyEntries) |> Set.ofArray)}
                elif line.StartsWith("SUPPRESSION  ") then
                    let value=line.Substring(13)
                    if String.IsNullOrWhiteSpace value then fail lineNumber "SUPPRESSION requires a non-empty value"
                    let value = namedSuppression value
                    unique lineNumber "SUPPRESSION" value (s.Suppressions.Contains value)
                    s <- {s with Suppressions=s.Suppressions.Add value}
                elif line.Trim()<>"" then fail lineNumber "unknown or malformed lock record"
            Ok {s with Baseline=List.sortBy (fun x->x.Rule,x.File,x.Fingerprint) s.Baseline}
        with ex -> Error ex.Message

    let diff old current =
        let rank = function "allow"->0|"warn"->1|"deny"->2|"forbid"->3|_-> -1
        let downgraded = old.Rules |> Seq.choose(fun x -> current.Rules.TryFind x.Key |> Option.filter(fun n -> rank n < rank x.Value) |> Option.map(fun n -> $"{x.Key}: {x.Value} -> {n}")) |> Seq.toList
        let oldBase=old.Baseline |> Seq.map(fun x -> (x.Rule,x.File,x.Fingerprint),x.Count) |> Map.ofSeq
        let baselineAdded=current.Baseline |> List.filter(fun x -> x.Count > (oldBase.TryFind(x.Rule,x.File,x.Fingerprint) |> Option.defaultValue 0))
        let capabilitiesLoosened, _ = capabilityChanges old current
        { RulesDowngraded=downgraded; BaselineAdded=baselineAdded; SuppressionsAdded=Set.difference current.Suppressions old.Suppressions|>Set.toList
          BoundariesAdded=Set.union (Set.difference current.Capabilities old.Capabilities) (Set.difference current.Boundaries old.Boundaries)|>Set.toList
          CapabilitiesLoosened=capabilitiesLoosened
          ProtectedChanged=(Set.union (old.Hashes |> Map.keys |> Set.ofSeq) (current.Hashes |> Map.keys |> Set.ofSeq)
              |> Set.filter(fun p ->
                  old.Hashes.TryFind p<>current.Hashes.TryFind p
                  && not (p=old.BaselinePath && p=current.BaselinePath && old.Baseline<>current.Baseline && baselineAdded.IsEmpty))
              |> Set.toList)
              @ (if old.Version=2 && downgraded.IsEmpty && baselineAdded.IsEmpty && Set.isSubset current.Suppressions old.Suppressions && old.Capabilities=current.Capabilities && old.Boundaries=current.Boundaries && capabilitiesLoosened.IsEmpty then [] else [LockName]) }

    /// An AXG001 or AXG009 allowance: a raw effect or raw concurrency outside any capability. These are rare, so review
    /// shows them first.
    let isEffectAllowance (value: string) = Regex.IsMatch(value, @"axial-allow-(file-)?(raw-effect|raw-concurrency|AXG00[19])\b", RegexOptions.IgnoreCase)

    let isEmpty x = x.RulesDowngraded.IsEmpty && x.BaselineAdded.IsEmpty && x.SuppressionsAdded.IsEmpty && x.BoundariesAdded.IsEmpty && x.CapabilitiesLoosened.IsEmpty && x.ProtectedChanged.IsEmpty
    let formatJsonSummary x =
        let show label values =
            let joined = String.concat "; " values
            if List.isEmpty values then $"  {label,-24} none" else $"  {label,-24} {joined}"
        [ "AXIAL GUARDRAILS POLICY CHANGED"
          show "rules downgraded:" x.RulesDowngraded
          show "baseline entries added:" (x.BaselineAdded|>List.map(fun b -> $"{b.Rule}/{b.File}/{b.Fingerprint} x{b.Count}"))
          show "suppressions added:" x.SuppressionsAdded; show "boundaries added:" x.BoundariesAdded
          show "capabilities loosened:" x.CapabilitiesLoosened
          show "protected files changed:" x.ProtectedChanged ] |> String.concat Environment.NewLine

    let formatSummary x =
        let show label values =
            if List.isEmpty values then [$"  {label,-24} none"]
            else ("  " + label) :: (values |> List.map (fun value -> "    " + value))
        let grouped label values =
            if List.isEmpty values then show label []
            else
                ("  " + label) ::
                    (values |> List.groupBy fst |> List.collect (fun (file, entries) ->
                        ("    " + file) :: (entries |> List.map (fun (_, value) -> "      " + value))))
        let suppression (value: string) =
            match value.Split([|'\t'|], 3) with
            | [|file; occurrence; comment|] -> file, $"#{occurrence}  {comment}"
            | _ -> value, value
        let allowances, suppressions = x.SuppressionsAdded |> List.partition isEffectAllowance
        [ ["AXIAL GUARDRAILS POLICY CHANGED"]
          (if allowances.IsEmpty then []
           else grouped "EFFECT ALLOWANCES ADDED (raw effects or concurrency outside a capability; read each one):" (allowances |> List.map suppression))
          show "rules downgraded:" x.RulesDowngraded
          grouped "baseline entries added:" (x.BaselineAdded |> List.map (fun b -> b.File, $"{b.Rule}/{b.Fingerprint} x{b.Count}"))
          grouped "suppressions added:" (suppressions |> List.map suppression)
          show "boundaries added:" x.BoundariesAdded
          show "capabilities loosened:" x.CapabilitiesLoosened
          show "protected files changed:" x.ProtectedChanged ]
        |> List.concat |> String.concat Environment.NewLine

    let baselineDiagnostic rule =
        match rule with
        | "effects.ambient" -> Some "AXG001"
        | value when Regex.IsMatch(value, "^AXG00[1-8]$") -> Some value
        | _ -> None

    let validateApproval approval old current changes =
        if not changes.BaselineAdded.IsEmpty then
            match approval with
            | BaselineRule selected ->
                // A rule may be given by name (raw-effect) or number (AXG001).
                let selected = Axial.Guardrails.RuleNames.idOf selected |> Option.defaultValue selected
                let rule = if selected = "AXG001" then "effects.ambient" else selected
                let diagnostic = baselineDiagnostic rule |> Option.defaultValue rule
                let reporting = function "warn"|"deny"|"forbid" -> true | _ -> false
                let entryNewlyEnabled entry =
                    match current.BaselineRoles.TryFind entry.File with
                    | Some roles when not roles.IsEmpty ->
                        roles |> Set.forall(fun role ->
                            let before=old.Rules.TryFind($"{role}/{rule}") |> Option.exists reporting
                            let after=current.Rules.TryFind($"{role}/{rule}") |> Option.exists reporting
                            not before && after)
                    | _ -> false
                if changes.BaselineAdded |> List.exists(fun x->x.Rule<>rule && x.Rule<>diagnostic) then Error "baseline growth refused: entries exist outside the selected rule"
                elif changes.BaselineAdded |> List.exists(entryNewlyEnabled >> not) then Error $"baseline growth refused: rule '{rule}' was not newly enabled for every affected file's effective role"
                else Ok()
            | _ -> Error "baseline growth refused; a human must review then use 'axial policy approve --baseline-rule <id>' only for a newly enabled rule"
        else Ok()

    let writeAtomic path text =
        let temp=path+"."+Guid.NewGuid().ToString("N")+".tmp"
        File.WriteAllText(temp,text,new UTF8Encoding(false)); File.Move(temp,path,true)

    /// Create a file without replacing a concurrently created artifact. Returns the I/O error instead of
    /// overwriting someone else's file.
    let writeNew path text =
        let temp=path+"."+Guid.NewGuid().ToString("N")+".tmp"
        try
            File.WriteAllText(temp,text,new UTF8Encoding(false))
            File.Move(temp,path,false)
            Ok ()
        with error ->
            try File.Delete temp with _ -> ()
            Error error.Message
