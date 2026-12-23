/// Package discovery and XML documentation reading for `axial api`.
module internal Axial.Tool.ApiPackages
open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Xml.Linq
type PackageRef = { Id: string; Version: string; Root: string; Dll: string; Xml: string option }
type SourceInfo = { Packages: PackageRef list; FromCache: bool; Notice: string }
type DocInfo = { Summary: string; Remarks: string; Params: (string * string) list; Returns: string option; Example: string option }
type RawDoc = { Kind: char; NameWithoutParams: string; ParamCount: int; Info: DocInfo }
/// The one place that decides which restored packages `axial api` exposes.
let isSelectedPackage (id: string) =
    id.Equals("Axial", StringComparison.OrdinalIgnoreCase) || id.StartsWith("Axial.", StringComparison.OrdinalIgnoreCase)
let defaultPackageRoot () =
    match Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
    | null | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".nuget", "packages")
    | path -> path
let private tryParseVersion (text: string) =
    let main, pre = match text.IndexOf '-' with -1 -> text, "" | i -> text.Substring(0, i), text.Substring(i + 1)
    let parts = main.Split('.')
    let parsed = parts |> Array.map (fun p -> match Int32.TryParse p with true, n -> Some n | _ -> None)
    if parts.Length < 2 || parsed |> Array.exists Option.isNone then None else
    let nums = parsed |> Array.map Option.get
    let padded = Array.init 3 (fun i -> if i < nums.Length then nums[i] else 0)
    Some(padded[0], padded[1], padded[2], pre)
let private comparePre (a: string) (b: string) =
    match a = "", b = "" with
    | true, true -> 0
    | true, false -> 1
    | false, true -> -1
    | false, false ->
        let ap, bp = a.Split('.'), b.Split('.')
        let mutable result, i = 0, 0
        while result = 0 && i < max ap.Length bp.Length do
            let x = if i < ap.Length then ap[i] else ""
            let y = if i < bp.Length then bp[i] else ""
            result <- match Int32.TryParse x, Int32.TryParse y with
                      | (true, xn), (true, yn) -> Operators.compare xn yn
                      | (true, _), _ -> 1 | _, (true, _) -> -1 | _ -> String.CompareOrdinal(x, y)
            i <- i + 1
        result
let compareVersion (a: string) (b: string) =
    match tryParseVersion a, tryParseVersion b with
    | Some(amaj, amin, apat, apre), Some(bmaj, bmin, bpat, bpre) ->
        let first = Operators.compare (amaj, amin, apat) (bmaj, bmin, bpat)
        if first <> 0 then first else comparePre apre bpre
    | Some _, None -> 1 | None, Some _ -> -1 | None, None -> String.CompareOrdinal(a, b)
let private assetRank (path: string) =
    if path.Contains("net8.0") then 0 elif path.Contains("net9.0") || path.Contains("net10.0") then 1
    elif path.Contains("netstandard2.1") then 2 elif path.Contains("netstandard2.0") then 3 else 4
let private packageAt (root: string) (id: string) (version: string) (assetPaths: string list) =
    let candidates =
        [ Path.Combine(root, id.ToLowerInvariant(), version.ToLowerInvariant()); Path.Combine(root, id, version)
          Path.Combine(root, id.ToLowerInvariant(), version); Path.Combine(root, id, version.ToLowerInvariant()) ]
    match candidates |> List.filter Directory.Exists |> List.tryHead with
    | None -> None
    | Some folder ->
        assetPaths |> List.sortBy assetRank |> List.tryPick (fun relative ->
            let full = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar))
            if File.Exists full then Some full else None)
        |> Option.map (fun path ->
            let xml = Path.ChangeExtension(path, ".xml")
            { Id = id; Version = version; Root = folder; Dll = path; Xml = if File.Exists xml then Some xml else None })
let private findProjectFile (root: string) =
    let projects = Array.append (Directory.GetFiles(root, "*.fsproj")) (Directory.GetFiles(root, "*.csproj")) |> Array.distinct
    if projects.Length = 1 then Some projects[0]
    elif projects.Length = 0 then None
    else failwithf "More than one project found in %s; pass --project <path>." root
let private fromAssets (project: string) =
    let assetsPath = Path.Combine(Path.GetDirectoryName project, "obj", "project.assets.json")
    if not (File.Exists assetsPath) then
        Error $"No restored project assets found at {assetsPath}; run `dotnet restore` first. Looked for obj/project.assets.json beside {project}."
    else
        try
            use doc = JsonDocument.Parse(File.ReadAllText assetsPath)
            let root = doc.RootElement
            let folders = match root.TryGetProperty "packageFolders" with
                          | true, f -> [ for p in f.EnumerateObject() -> p.Name ]
                          | _ -> [ defaultPackageRoot () ]
            let found = ResizeArray<PackageRef>()
            match root.TryGetProperty "targets" with
            | true, targets ->
                for target in targets.EnumerateObject() do
                    for library in target.Value.EnumerateObject() do
                        let parts = library.Name.Split('/')
                        if parts.Length = 2 && isSelectedPackage parts[0] then
                            let id, version = parts[0], parts[1]
                            let paths =
                                [ for section in [ "compile"; "runtime" ] do
                                    match library.Value.TryGetProperty section with
                                    | true, assets ->
                                        for asset in assets.EnumerateObject() do
                                            if asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) then yield asset.Name
                                    | _ -> () ]
                            if not (found |> Seq.exists (fun p -> p.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && p.Version = version)) then
                                for folder in folders do
                                    match packageAt folder id version paths with Some package -> found.Add package | None -> ()
            | _ -> ()
            match found |> Seq.distinctBy (fun p -> p.Id.ToLowerInvariant(), p.Version) |> Seq.toList with
            | [] -> Error $"No restored selected packages found in {assetsPath}; looked for selected packages in targets."
            | packages -> Ok { Packages = packages |> List.sortBy (fun p -> p.Id.ToLowerInvariant()); FromCache = false; Notice = "" }
        with error -> Error $"Could not read {assetsPath}: {error.Message}"
let private canonicalAssemblyName (xmlPath: string) =
    try
        XDocument.Load(xmlPath).Descendants(XName.Get "assembly") |> Seq.tryHead
        |> Option.bind (fun a -> a.Elements(XName.Get "name") |> Seq.tryHead)
        |> Option.map (fun n -> n.Value.Trim()) |> Option.filter ((<>) "")
    with _ -> None
let private packageVersionDirs (packageDir: string) =
    Directory.GetDirectories packageDir |> Array.choose (fun versionDir ->
        let version = Path.GetFileName versionDir
        let lib = Path.Combine(versionDir, "lib")
        let xml =
            if Directory.Exists lib then
                Directory.GetFiles(lib, "*.xml", SearchOption.AllDirectories)
                |> Array.filter (fun p -> not (p.EndsWith(".deps.xml", StringComparison.Ordinal)))
                |> Array.sortBy assetRank |> Array.tryHead
            else None
        match xml with
        | Some xmlPath when File.Exists(Path.ChangeExtension(xmlPath, ".dll")) ->
            Some { Id = Path.GetFileName packageDir; Version = version; Root = versionDir; Dll = Path.ChangeExtension(xmlPath, ".dll"); Xml = Some xmlPath }
        | _ -> None)
let private cachePackages (cacheRoot: string) =
    Directory.GetDirectories cacheRoot
    |> Array.filter (fun dir -> isSelectedPackage (Path.GetFileName dir))
    |> Array.choose (fun packageDir ->
        packageVersionDirs packageDir |> Array.sortWith (fun a b -> compareVersion b.Version a.Version) |> Array.tryHead)
    |> Array.map (fun package ->
        let id = package.Xml |> Option.bind canonicalAssemblyName |> Option.defaultValue package.Id
        { package with Id = id })
    |> Array.sortBy (fun p -> p.Id.ToLowerInvariant()) |> Array.toList
let fromCache (cacheRoot: string) =
    if not (Directory.Exists cacheRoot) then
        Error $"No project found in this folder, and the NuGet cache does not exist at {cacheRoot}; looked for a project (*.fsproj or *.csproj), obj/project.assets.json, and selected packages there."
    else
        match cachePackages cacheRoot with
        | [] -> Error $"No selected packages found in the NuGet cache at {cacheRoot}; looked for selected package folders with lib/*/*.xml."
        | packages -> Ok { Packages = packages; FromCache = true; Notice = $"No project found; using the newest packages in the NuGet cache ({cacheRoot})." }
let discover (root: string) (projectOption: string option) =
    let project =
        match projectOption with
        | Some path ->
            let full = Path.GetFullPath(Path.Combine(root, path))
            if Directory.Exists full then findProjectFile full else Some full
        | None -> findProjectFile root
    match project with
    | Some project when File.Exists project -> fromAssets project
    | Some project -> Error $"Project not found: {project}; looked for a .fsproj or .csproj there."
    | None -> fromCache (defaultPackageRoot ())
// ---------- XML documentation ----------
let normalizeSpace (text: string) =
    let builder = StringBuilder()
    let mutable space = false
    for ch in text do
        if Char.IsWhiteSpace ch then
            if not space && builder.Length > 0 then builder.Append(' ') |> ignore
            space <- true
        else builder.Append(ch) |> ignore; space <- false
    builder.ToString().Trim()
let inlineText (element: XElement) =
    let builder = StringBuilder()
    let rec walk (node: XNode) =
        match node with
        | :? XText as text -> builder.Append(text.Value) |> ignore
        | :? XElement as child ->
            match child.Name.LocalName with
            | "c" -> builder.Append('`').Append(child.Value).Append('`') |> ignore
            | "code" -> builder.Append(child.Value) |> ignore
            | "para" | "br" ->
                if builder.Length > 0 then builder.AppendLine() |> ignore
                if child.Name.LocalName = "para" then for n in child.Nodes() do walk n
                builder.AppendLine() |> ignore
            | "see" | "seealso" ->
                match child.Attribute(XName.Get "cref") with
                | null -> if child.Value.Trim() <> "" then builder.Append(child.Value.Trim()) |> ignore
                | cref ->
                    let name = cref.Value
                    let name = if name.IndexOf ':' >= 0 then name.Substring(name.IndexOf ':' + 1) else name
                    builder.Append((name.Split('.') |> Array.last).Split('`').[0]) |> ignore
            | "paramref" | "typeparamref" ->
                match child.Attribute(XName.Get "name") with
                | null -> ()
                | name ->
                    if child.Name.LocalName = "typeparamref" then builder.Append('\'') |> ignore
                    builder.Append(name.Value) |> ignore
            | _ -> for n in child.Nodes() do walk n
        | _ -> ()
    for node in element.Nodes() do walk node
    builder.ToString()
let private docText (members: XElement) =
    let child name = members.Elements(XName.Get name) |> Seq.tryHead
    let textOf name = child name |> Option.map inlineText |> Option.defaultValue ""
    let remarks =
        child "remarks"
        |> Option.map (fun e -> inlineText e |> fun s -> s.Split('\n') |> Array.map normalizeSpace |> Array.filter (String.IsNullOrWhiteSpace >> not) |> String.concat "\n")
        |> Option.defaultValue ""
    let example =
        child "example"
        |> Option.map (fun e ->
            let code = e.Elements(XName.Get "code") |> Seq.map (fun c -> c.Value.Trim('\r', '\n')) |> Seq.toList
            let text = if code.IsEmpty then inlineText e else String.concat "\n" code
            text.Split('\n') |> Array.map (fun line -> line.TrimEnd()) |> String.concat "\n")
        |> Option.filter (fun s -> s.Trim() <> "")
    let parameters =
        members.Elements(XName.Get "param") |> Seq.choose (fun p ->
            let name = p.Attribute(XName.Get "name")
            if isNull name then None else Some(name.Value, normalizeSpace (inlineText p))) |> Seq.toList
    let returns = child "returns" |> Option.map (inlineText >> normalizeSpace) |> Option.filter ((<>) "")
    { Summary = normalizeSpace (textOf "summary"); Remarks = remarks; Params = parameters; Returns = returns; Example = example }
let private parseDocId (docId: string) =
    let kind, rest = docId[0], docId.Substring(2)
    let name, parameters =
        match rest.IndexOf '(' with
        | -1 -> rest, ""
        | index ->
            let close = rest.LastIndexOf ')'
            rest.Substring(0, index), (if close > index then rest.Substring(index + 1, close - index - 1) else "")
    let trimmed = parameters.Trim()
    let count =
        if trimmed = "" || trimmed = "()" then 0
        else
            let mutable depth, count = 0, 1
            for ch in trimmed do
                match ch with
                | '{' | '[' | '(' -> depth <- depth + 1
                | '}' | ']' | ')' -> depth <- depth - 1
                | ',' when depth = 0 -> count <- count + 1
                | _ -> ()
            count
    { Kind = kind; NameWithoutParams = name; ParamCount = count; Info = Unchecked.defaultof<DocInfo> }
let loadDocs (path: string) =
    try
        XDocument.Load(path).Descendants(XName.Get "member") |> Seq.choose (fun element ->
            let name = element.Attribute(XName.Get "name")
            if isNull name then None
            else
                let parsed = parseDocId name.Value
                Some { parsed with Info = docText element }) |> Seq.toList
    with _ -> []
let findDoc (docs: RawDoc list) (kind: char) (name: string) (paramCount: int) =
    docs |> List.tryFind (fun d -> d.Kind = kind && d.NameWithoutParams = name && d.ParamCount = paramCount)
