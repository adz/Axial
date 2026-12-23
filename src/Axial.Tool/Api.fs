/// `axial api` reads the XML docs and compiled metadata of the restored Axial packages. It never loads or runs them.
module Axial.Tool.Api

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.IO.Compression
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Xml.Linq

// ---------- Package discovery ----------

type private PackageRef =
    { Id: string
      Version: string
      Root: string
      Dll: string
      Xml: string option }

type private SourceInfo =
    { Packages: PackageRef list
      FromCache: bool
      Notice: string }

let private defaultPackageRoot () =
    match Environment.GetEnvironmentVariable "NUGET_PACKAGES" with
    | null | "" -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".nuget", "packages")
    | path -> path

let private isAxialId (id: string) =
    id.Equals("Axial", StringComparison.OrdinalIgnoreCase)
    || id.StartsWith("Axial.", StringComparison.OrdinalIgnoreCase)

let private tryParseVersion (text: string) =
    let main, pre =
        match text.IndexOf '-' with
        | -1 -> text, ""
        | index -> text.Substring(0, index), text.Substring(index + 1)
    let parts = main.Split('.')
    if parts.Length < 2 then None
    else
        match parts |> Array.map (fun p -> match Int32.TryParse p with true, n -> Some n | _ -> None) with
        | all when all |> Array.forall Option.isSome ->
            let nums = all |> Array.map Option.get
            let padded = Array.init 3 (fun i -> if i < nums.Length then nums[i] else 0)
            Some(padded[0], padded[1], padded[2], pre)
        | _ -> None

let private compareVersion (a: string) (b: string) =
    match tryParseVersion a, tryParseVersion b with
    | Some(amaj, amin, apat, apre), Some(bmaj, bmin, bpat, bpre) ->
        let c = compare amaj bmaj
        if c <> 0 then c
        else
            let c = compare amin bmin
            if c <> 0 then c
            else
                let c = compare apat bpat
                if c <> 0 then c
                else
                    match apre = "", bpre = "" with
                    | true, true -> 0
                    | true, false -> 1
                    | false, true -> -1
                    | false, false ->
                        let split (s: string) = s.Split('.')
                        let ap, bp = split apre, split bpre
                        let len = max ap.Length bp.Length
                        let mutable result = 0
                        let mutable i = 0
                        while result = 0 && i < len do
                            let x = if i < ap.Length then ap[i] else ""
                            let y = if i < bp.Length then bp[i] else ""
                            result <-
                                match Int32.TryParse x, Int32.TryParse y with
                                | (true, xn), (true, yn) -> compare xn yn
                                | (true, _), _ -> 1
                                | _, (true, _) -> -1
                                | _ -> String.CompareOrdinal(x, y)
                            i <- i + 1
                        result
    | Some _, None -> 1
    | None, Some _ -> -1
    | None, None -> String.CompareOrdinal(a, b)

let private pickAssetDll (root: string) (paths: string list) =
    let tries =
        paths
        |> List.sortBy (fun path ->
            if path.Contains("net8.0") then 0
            elif path.Contains("net9.0") || path.Contains("net10.0") then 1
            elif path.Contains("netstandard2.1") then 2
            elif path.Contains("netstandard2.0") then 3
            else 4)
    tries |> List.tryFind (fun relative ->
        let full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))
        File.Exists full)

let private packageAt (root: string) (id: string) (version: string) (assetPaths: string list) =
    let candidates =
        [ Path.Combine(root, id.ToLowerInvariant(), version.ToLowerInvariant())
          Path.Combine(root, id, version)
          Path.Combine(root, id.ToLowerInvariant(), version)
          Path.Combine(root, id, version.ToLowerInvariant()) ]
        |> List.distinct
    match candidates |> List.tryFind Directory.Exists with
    | None -> None
    | Some folder ->
        match pickAssetDll folder assetPaths with
        | None -> None
        | Some relative ->
            let dll = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar))
            let xml = Path.ChangeExtension(dll, ".xml")
            Some { Id = id; Version = version; Root = folder; Dll = dll; Xml = if File.Exists xml then Some xml else None }

let private findProjectFile (root: string) =
    let projects =
        Array.append (Directory.GetFiles(root, "*.fsproj")) (Directory.GetFiles(root, "*.csproj"))
        |> Array.distinct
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
            let folders =
                match root.TryGetProperty "packageFolders" with
                | true, folders ->
                    [ for property in folders.EnumerateObject() -> property.Name ]
                | _ -> [ defaultPackageRoot () ]
            let mutable found = []
            match root.TryGetProperty "targets" with
            | true, targets ->
                for target in targets.EnumerateObject() do
                    for library in target.Value.EnumerateObject() do
                        let parts = library.Name.Split('/')
                        if parts.Length = 2 && isAxialId parts[0] then
                            let id, version = parts[0], parts[1]
                            let paths = ResizeArray<string>()
                            for section in [ "compile"; "runtime" ] do
                                match library.Value.TryGetProperty section with
                                | true, assets ->
                                    for asset in assets.EnumerateObject() do
                                        if asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) then paths.Add asset.Name
                                | _ -> ()
                            for folder in folders do
                                for path in paths do
                                    if found |> List.exists (fun (p: PackageRef) -> p.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && p.Version = version) |> not then
                                        match packageAt folder id version [ path ] with
                                        | Some package -> found <- package :: found
                                        | None -> ()
            | _ -> ()
            match found |> List.distinctBy (fun p -> p.Id.ToLowerInvariant(), p.Version) with
            | [] -> Error $"No restored Axial packages found in {assetsPath}; looked for Axial and Axial.* in targets."
            | packages ->
                let packages = packages |> List.sortBy (fun p -> p.Id.ToLowerInvariant())
                Ok { Packages = packages; FromCache = false; Notice = "" }
        with error -> Error $"Could not read {assetsPath}: {error.Message}"

let private canonicalAssemblyName (xmlPath: string) =
    try
        let doc = XDocument.Load xmlPath
        doc.Descendants(XName.Get "assembly") |> Seq.tryHead
        |> Option.bind (fun assembly -> assembly.Elements(XName.Get "name") |> Seq.tryHead)
        |> Option.map (fun name -> name.Value.Trim())
        |> Option.filter ((<>) "")
    with _ -> None

let private newestInCache (cacheRoot: string) =
    if not (Directory.Exists cacheRoot) then
        Error $"No project found in this folder, and the NuGet cache does not exist at {cacheRoot}; looked for a project (*.fsproj or *.csproj), obj/project.assets.json, and Axial packages there."
    else
        let packages =
            try
                Directory.GetDirectories cacheRoot
                |> Array.filter (fun dir ->
                    let name = Path.GetFileName dir
                    isAxialId name && Directory.Exists dir)
                |> Array.choose (fun packageDir ->
                    let id = Path.GetFileName packageDir
                    let versions =
                        Directory.GetDirectories packageDir
                        |> Array.choose (fun versionDir ->
                            let version = Path.GetFileName versionDir
                            let lib = Path.Combine(versionDir, "lib")
                            let xmls =
                                if Directory.Exists lib then
                                    Directory.GetFiles(lib, "*.xml", SearchOption.AllDirectories)
                                    |> Array.filter (fun p -> not (p.EndsWith(".deps.xml", StringComparison.Ordinal)))
                                else [||]
                            if xmls.Length = 0 then None
                            else
                                let dll = Path.ChangeExtension(xmls[0], ".dll")
                                if File.Exists dll then
                                    let id = canonicalAssemblyName xmls[0] |> Option.defaultValue id
                                    Some { Id = id; Version = version; Root = versionDir; Dll = dll; Xml = Some xmls[0] }
                                else None)
                        |> Array.sortWith (fun a b -> compareVersion b.Version a.Version)
                    versions |> Array.tryHead)
                |> Array.toList
                |> List.sortBy (fun p -> p.Id.ToLowerInvariant())
            with _ -> []
        match packages with
        | [] -> Error $"No Axial packages found in the NuGet cache at {cacheRoot}; looked for axial*/<version>/lib/*/*.xml."
        | packages ->
            Ok { Packages = packages; FromCache = true; Notice = $"No project found; using the newest Axial packages in the NuGet cache ({cacheRoot})." }

let private discover (root: string) (projectOption: string option) =
    let project =
        match projectOption with
        | Some path ->
            let full = Path.GetFullPath(Path.Combine(root, path))
            if Directory.Exists full then findProjectFile full else Some full
        | None -> findProjectFile root
    match project with
    | Some project ->
        if not (File.Exists project) then Error $"Project not found: {project}; looked for a .fsproj or .csproj there."
        else fromAssets project
    | None -> newestInCache (defaultPackageRoot ())

// ---------- XML documentation ----------

type private DocInfo =
    { Summary: string
      Remarks: string
      Params: (string * string) list
      Returns: string option
      Example: string option }

type private RawDoc =
    { DocId: string
      Kind: char
      NameWithoutParams: string
      ParamCount: int
      Info: DocInfo }

let private normalizeSpace (text: string) =
    let builder = StringBuilder()
    let mutable space = false
    for ch in text do
        if Char.IsWhiteSpace ch then
            if not space && builder.Length > 0 then builder.Append(' ') |> ignore
            space <- true
        else
            builder.Append(ch) |> ignore
            space <- false
    builder.ToString().Trim()

let private inlineText (element: XElement) =
    let builder = StringBuilder()
    let rec walk (node: XNode) =
        match node with
        | :? XText as text -> builder.Append(text.Value) |> ignore
        | :? XElement as child ->
            match child.Name.LocalName with
            | "c" -> builder.Append('`').Append(child.Value).Append('`') |> ignore
            | "code" -> builder.Append(child.Value) |> ignore
            | "para" ->
                if builder.Length > 0 then builder.AppendLine() |> ignore
                for n in child.Nodes() do walk n
                builder.AppendLine() |> ignore
            | "br" -> builder.AppendLine() |> ignore
            | "see" | "seealso" ->
                match child.Attribute(XName.Get "cref") with
                | null ->
                    let inner = child.Value.Trim()
                    if inner <> "" then builder.Append(inner) |> ignore
                | cref ->
                    let value = cref.Value
                    let name = value.Substring(value.IndexOf(':') + 1)
                    let short = name.Split('.') |> Array.last
                    let short = short.Split('`').[0]
                    builder.Append(short) |> ignore
            | "paramref" | "typeparamref" ->
                match child.Attribute(XName.Get "name") with
                | null -> ()
                | name ->
                    if child.Name.LocalName = "typeparamref" then builder.Append('\'') |> ignore
                    builder.Append(name.Value) |> ignore
            | _ ->
                for n in child.Nodes() do walk n
        | _ -> ()
    for node in element.Nodes() do walk node
    builder.ToString()

let private docText (members: XElement) =
    let child name = members.Elements(XName.Get name) |> Seq.tryHead
    let textOf name = child name |> Option.map inlineText |> Option.defaultValue ""
    let summary = normalizeSpace (textOf "summary")
    let remarks =
        child "remarks"
        |> Option.map (fun e -> inlineText e |> fun s -> s.Split('\n') |> Array.map normalizeSpace |> Array.filter (String.IsNullOrWhiteSpace >> not) |> String.concat "\n")
        |> Option.defaultValue ""
    let example =
        child "example"
        |> Option.map (fun e ->
            let lines =
                // Keep <code> blocks on their own lines.
                let codeTexts = e.Elements(XName.Get "code") |> Seq.map (fun c -> c.Value.Trim('\r', '\n')) |> Seq.toList
                if not codeTexts.IsEmpty then codeTexts
                else [ inlineText e ]
            lines |> String.concat "\n" |> fun s -> s.Split('\n') |> Array.map (fun line -> line.TrimEnd()) |> String.concat "\n")
    let parameters =
        members.Elements(XName.Get "param")
        |> Seq.choose (fun p ->
            let name = p.Attribute(XName.Get "name")
            if isNull name then None else Some(name.Value, normalizeSpace (inlineText p)))
        |> Seq.toList
    let returns = child "returns" |> Option.map (inlineText >> normalizeSpace) |> Option.filter ((<>) "")
    { Summary = summary; Remarks = remarks; Params = parameters; Returns = returns; Example = example |> Option.filter ((<>) "") }

let private parseDocId (docId: string) =
    let kind = docId[0]
    let rest = docId.Substring(2)
    let name, parameters =
        match rest.IndexOf '(' with
        | -1 -> rest, ""
        | index ->
            let close = rest.LastIndexOf ')'
            rest.Substring(0, index), (if close > index then rest.Substring(index + 1, close - index - 1) else "")
    let paramCount =
        let trimmed = parameters.Trim()
        if trimmed = "" || trimmed = "()" then 0
        else
            let mutable depth = 0
            let mutable count = 1
            for ch in trimmed do
                match ch with
                | '{' | '[' | '(' -> depth <- depth + 1
                | '}' | ']' | ')' -> depth <- depth - 1
                | ',' when depth = 0 -> count <- count + 1
                | _ -> ()
            count
    { DocId = docId; Kind = kind; NameWithoutParams = name; ParamCount = paramCount; Info = Unchecked.defaultof<DocInfo> }

let private loadDocs (path: string) =
    try
        let document = XDocument.Load path
        let members = document.Descendants(XName.Get "member") |> Seq.toList
        let docs =
            members
            |> List.map (fun element ->
                let name = element.Attribute(XName.Get "name")
                if isNull name then None
                else
                    let parsed = parseDocId name.Value
                    let info = docText element
                    Some { parsed with Info = info })
            |> List.choose id
        docs
    with _ -> []

// ---------- Metadata signatures ----------

type private TypeRef =
    | Prim of string
    | Named of ns: string * name: string * args: TypeRef list
    | Var of name: string * isMethod: bool * index: int
    | Array of TypeRef
    | ByRef of TypeRef
    | Ptr of TypeRef
    | Tuple of TypeRef list

type private GenContext =
    { TypeParams: string[]
      MethodParams: string[] }

let private emptyContext = { TypeParams = [||]; MethodParams = [||] }

let private primitiveName code =
    match code with
    | PrimitiveTypeCode.Void -> "unit"
    | PrimitiveTypeCode.Boolean -> "bool"
    | PrimitiveTypeCode.Char -> "char"
    | PrimitiveTypeCode.SByte -> "sbyte"
    | PrimitiveTypeCode.Byte -> "byte"
    | PrimitiveTypeCode.Int16 -> "int16"
    | PrimitiveTypeCode.UInt16 -> "uint16"
    | PrimitiveTypeCode.Int32 -> "int"
    | PrimitiveTypeCode.UInt32 -> "uint32"
    | PrimitiveTypeCode.Int64 -> "int64"
    | PrimitiveTypeCode.UInt64 -> "uint64"
    | PrimitiveTypeCode.Single -> "single"
    | PrimitiveTypeCode.Double -> "float"
    | PrimitiveTypeCode.String -> "string"
    | PrimitiveTypeCode.Object -> "obj"
    | PrimitiveTypeCode.IntPtr -> "nativeint"
    | PrimitiveTypeCode.UIntPtr -> "unativeint"
    | PrimitiveTypeCode.TypedReference -> "TypedReference"
    | _ -> "obj"

let private splitGenericName (name: string) =
    match name.IndexOf '`' with
    | -1 -> name, 0
    | index ->
        let parsed = match Int32.TryParse (name.Substring(index + 1)) with true, n -> n | _ -> 0
        name.Substring(0, index), parsed

type private TypeProvider() =
    static member decodeType (reader: MetadataReader) (context: GenContext) (handle: EntityHandle) : TypeRef =
        let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
        match handle.Kind with
        | HandleKind.TypeDefinition ->
            provider.GetTypeFromDefinition(reader, TypeDefinitionHandle.op_Explicit handle, 0uy)
        | HandleKind.TypeReference ->
            provider.GetTypeFromReference(reader, TypeReferenceHandle.op_Explicit handle, 0uy)
        | HandleKind.TypeSpecification ->
            provider.GetTypeFromSpecification(reader, context, TypeSpecificationHandle.op_Explicit handle, 0uy)
        | _ -> Prim "obj"
    interface ISimpleTypeProvider<TypeRef> with
        member _.GetPrimitiveType code = Prim(primitiveName code)
        member _.GetTypeFromDefinition(reader, handle, _raw) =
            let definition = reader.GetTypeDefinition handle
            let name = reader.GetString definition.Name
            let ns = reader.GetString definition.Namespace
            Named(ns, name, [])
        member _.GetTypeFromReference(reader, handle, _raw) =
            let reference = reader.GetTypeReference handle
            let name = reader.GetString reference.Name
            let ns = reader.GetString reference.Namespace
            Named(ns, name, [])
    interface IConstructedTypeProvider<TypeRef> with
        member _.GetSZArrayType(element) = Array element
        member _.GetArrayType(element, _shape) = Array element
        member _.GetByReferenceType(element) = ByRef element
        member _.GetPointerType(element) = Ptr element
        member _.GetGenericInstantiation(genericType, arguments) =
            match genericType with
            | Named(ns, name, _) -> Named(ns, name, arguments |> Seq.toList)
            | other -> other
    interface ISignatureTypeProvider<TypeRef, GenContext> with
        member this.GetTypeFromSpecification(reader, context, handle, _raw) =
            reader.GetTypeSpecification(handle).DecodeSignature(this :> ISignatureTypeProvider<TypeRef, GenContext>, context)
        member _.GetPinnedType(element) = element
        member _.GetModifiedType(_modifier, unmodified, _required) = unmodified
        member _.GetGenericTypeParameter(context, index) =
            let name = if index >= 0 && index < context.TypeParams.Length then context.TypeParams[index] else $"T{index}"
            Var(name, false, index)
        member _.GetGenericMethodParameter(context, index) =
            let name = if index >= 0 && index < context.MethodParams.Length then context.MethodParams[index] else $"M{index}"
            Var(name, true, index)
        member _.GetFunctionPointerType(_signature) = Prim "nativeint"

let private aliasName (ns: string) (name: string) =
    let name = splitGenericName name |> fst
    let full = if ns = "" then name else ns + "." + name
    match full with
    | "System.Boolean" -> Some "bool"
    | "System.Char" -> Some "char"
    | "System.SByte" -> Some "sbyte"
    | "System.Byte" -> Some "byte"
    | "System.Int16" -> Some "int16"
    | "System.UInt16" -> Some "uint16"
    | "System.Int32" -> Some "int"
    | "System.UInt32" -> Some "uint32"
    | "System.Int64" -> Some "int64"
    | "System.UInt64" -> Some "uint64"
    | "System.Single" -> Some "single"
    | "System.Double" -> Some "float"
    | "System.String" -> Some "string"
    | "System.Object" -> Some "obj"
    | "System.IntPtr" -> Some "nativeint"
    | "System.UIntPtr" -> Some "unativeint"
    | "Microsoft.FSharp.Core.Unit" -> Some "unit"
    | _ -> None

let rec private formatType (t: TypeRef) : string =
    let formatArg (t: TypeRef) =
        match t with
        | Named(ns, name, _) when (ns + "." + name).Contains("FSharpFunc") -> "(" + formatType t + ")"
        | Tuple _ -> "(" + formatType t + ")"
        | _ -> formatType t
    match t with
    | Prim name -> name
    | Var(name, _, _) -> if name.StartsWith "'" then name else "'" + name
    | Array element -> formatArg element + " array"
    | ByRef element -> "byref<" + formatType element + ">"
    | Ptr element -> "nativeptr<" + formatType element + ">"
    | Tuple elements -> elements |> List.map formatType |> String.concat " * " |> fun s -> "(" + s + ")"
    | Named(ns, name, args) ->
        let full = if ns = "" then name else ns + "." + name
        match aliasName ns name with
        | Some alias -> alias
        | None ->
            match full, args with
            | "Microsoft.FSharp.Core.FSharpFunc`2", [ argument; result ] ->
                formatArg argument + " -> " + formatType result
            | "Microsoft.FSharp.Core.FSharpOption`1", [ value ] -> formatArg value + " option"
            | "Microsoft.FSharp.Core.FSharpValueOption`1", [ value ] -> formatArg value + " voption"
            | "Microsoft.FSharp.Collections.FSharpList`1", [ value ] -> formatArg value + " list"
            | "Microsoft.FSharp.Core.FSharpResult`2", [ ok; error ] | "Microsoft.FSharp.Core.Result`2", [ ok; error ] ->
                $"Result<{formatType ok}, {formatType error}>"
            | "Microsoft.FSharp.Control.FSharpAsync`1", [ value ] -> $"Async<{formatType value}>"
            | "System.Collections.Generic.IEnumerable`1", [ value ] -> $"seq<{formatType value}>"
            | "System.Threading.Tasks.Task`1", [ value ] -> $"Task<{formatType value}>"
            | "System.Threading.Tasks.ValueTask`1", [ value ] -> $"ValueTask<{formatType value}>"
            | "System.Tuple`2", [ a; b ] -> $"({formatType a} * {formatType b})"
            | "System.Tuple`3", [ a; b; c ] -> $"({formatType a} * {formatType b} * {formatType c})"
            | "System.Tuple`4", [ a; b; c; d ] -> $"({formatType a} * {formatType b} * {formatType c} * {formatType d})"
            | _ ->
                let baseName = splitGenericName name |> fst
                let short =
                    match baseName.LastIndexOf '+' with
                    | -1 -> baseName
                    | index -> baseName.Substring(index + 1)
                if args.IsEmpty then short
                else short + "<" + (args |> List.map formatType |> String.concat ", ") + ">"

let private typeNameOfHandle (reader: MetadataReader) (handle: EntityHandle) (context: GenContext) =
    TypeProvider.decodeType reader context handle

let private genericParamName (reader: MetadataReader) (handle: GenericParameterHandle) =
    reader.GetString (reader.GetGenericParameter handle).Name

let private genericParamsArray (reader: MetadataReader) (handles: GenericParameterHandleCollection) =
    let arr = Array.zeroCreate<string> handles.Count
    for handle in handles do
        let gp = reader.GetGenericParameter handle
        if gp.Index >= 0 && gp.Index < arr.Length then arr[gp.Index] <- reader.GetString gp.Name
    arr

let private constraintsFor (reader: MetadataReader) (context: GenContext) (handles: GenericParameterHandleCollection) =
    [ for handle in handles do
        let gp = reader.GetGenericParameter handle
        let name = reader.GetString gp.Name
        if name <> "" then
            let pieces = ResizeArray<string>()
            let attrs = gp.Attributes
            let valueType = ((int attrs) &&& int GenericParameterAttributes.NotNullableValueTypeConstraint) <> 0
            if valueType then pieces.Add($"'{name} : struct")
            if ((int attrs) &&& int GenericParameterAttributes.ReferenceTypeConstraint) <> 0 then pieces.Add($"'{name} : not struct")
            if not valueType && ((int attrs) &&& int GenericParameterAttributes.DefaultConstructorConstraint) <> 0 then pieces.Add($"'{name} : (new : unit -> '{name})")
            let mutable hasInterface = false
            for ch in gp.GetConstraints() do
                let constraintType = reader.GetGenericParameterConstraint(ch).Type
                let formatted = formatType (typeNameOfHandle reader constraintType context)
                let plain = formatted.Replace(" ", "")
                if plain <> "obj" && plain <> "ValueType" && not (plain.EndsWith("ISupportsByRefLike")) then
                    if not valueType || not (plain.EndsWith("ValueType")) then
                        pieces.Add($"'{name} :> {formatted}")
                        hasInterface <- true
            yield (name, pieces |> Seq.toList) ]
    |> List.collect (fun (name, pieces) -> pieces |> List.map (fun piece -> name, piece))

let private formatGenericHeader (reader: MetadataReader) (typeContext: string[]) (methodHandles: GenericParameterHandleCollection) (context: GenContext) =
    let names = genericParamsArray reader methodHandles
    if names.Length = 0 then ""
    else
        let constraintPieces =
            (constraintsFor reader context methodHandles)
            |> List.map snd
        let parameters = names |> Array.map (fun n -> "'" + n) |> String.concat ", "
        if constraintPieces.IsEmpty then "<" + parameters + ">"
        else "<" + parameters + " when " + (constraintPieces |> String.concat " and ") + ">"

let private attrName (reader: MetadataReader) (handle: CustomAttributeHandle) =
    try
        let attribute = reader.GetCustomAttribute handle
        match attribute.Constructor.Kind with
        | HandleKind.MethodDefinition ->
            let methodDef = reader.GetMethodDefinition(MethodDefinitionHandle.op_Explicit attribute.Constructor)
            let declaring = reader.GetTypeDefinition(methodDef.GetDeclaringType())
            reader.GetString declaring.Name
        | HandleKind.MemberReference ->
            let memberRef = reader.GetMemberReference(MemberReferenceHandle.op_Explicit attribute.Constructor)
            match memberRef.Parent.Kind with
            | HandleKind.TypeReference -> reader.GetString((reader.GetTypeReference(TypeReferenceHandle.op_Explicit memberRef.Parent)).Name)
            | HandleKind.TypeDefinition -> reader.GetString((reader.GetTypeDefinition(TypeDefinitionHandle.op_Explicit memberRef.Parent)).Name)
            | _ -> ""
        | _ -> ""
    with _ -> ""

let private hasAttribute (reader: MetadataReader) (handle: CustomAttributeHandleCollection) (name: string) =
    handle |> Seq.exists (fun h -> attrName reader h = name)

let private compilationMappingArgs (reader: MetadataReader) (handle: CustomAttributeHandle) =
    try
        let attribute = reader.GetCustomAttribute handle
        let blob = reader.GetBlobReader(attribute.Value)
        if blob.ReadUInt16() <> 1us then None
        else Some(blob.ReadInt32())
    with _ -> None

let private firstCompilationMapping (reader: MetadataReader) (handles: CustomAttributeHandleCollection) =
    handles
    |> Seq.map (fun h -> attrName reader h, h)
    |> Seq.tryFind (fun (name, _) -> name = "CompilationMappingAttribute")
    |> Option.bind (fun (_, h) -> compilationMappingArgs reader h)

let private isCompilerGenerated (reader: MetadataReader) (handles: CustomAttributeHandleCollection) =
    hasAttribute reader handles "CompilerGeneratedAttribute"

let private attrArgCounts (reader: MetadataReader) (handles: CustomAttributeHandleCollection) =
    handles
    |> Seq.tryFind (fun h -> attrName reader h = "CompilationArgumentCountsAttribute")
    |> Option.bind (fun handle ->
        try
            let attribute = reader.GetCustomAttribute handle
            let blob = reader.GetBlobReader(attribute.Value)
            if blob.ReadUInt16() <> 1us then None
            else
                let count = blob.ReadInt32()
                Some [ for _ in 1 .. count -> blob.ReadInt32() ]
        with _ -> None)

// ---------- Model ----------

type private EntryKind =
    | ModuleFunction
    | ModuleValue
    | MemberMethod
    | MemberProperty
    | UnionCase
    | Field

type private Entry =
    { PackageId: string
      Version: string
      Kind: EntryKind
      FullName: string
      ContainerFullName: string
      CompiledContainer: string
      MemberName: string
      DisplayName: string
      Signature: string option
      Doc: DocInfo option
      TypeParams: string list }

type private ContainerKind =
    | Module
    | Union
    | Object
    | Record
    | Interface

type private Container =
    { PackageId: string
      Version: string
      CompiledName: string
      FullName: string
      ShortName: string
      Kind: ContainerKind
      Signature: string option
      Doc: DocInfo option
      Cases: Entry list
      Members: Entry list }

let private docKey (kind: char) (name: string) (paramCount: int) = kind, name, paramCount

let private findDoc (docs: RawDoc list) (kind: char) (name: string) (paramCount: int) =
    docs |> List.tryFind (fun d -> d.Kind = kind && d.NameWithoutParams = name && d.ParamCount = paramCount)

let private unionCaseName (reader: MetadataReader) (typeDef: TypeDefinition) =
    let name = reader.GetString typeDef.Name
    match name.LastIndexOf '+' with
    | -1 -> name
    | index -> name.Substring(index + 1)

let private operatorDisplay (name: string) =
    if not (name.StartsWith("op_", StringComparison.Ordinal)) then name
    else
        let encode =
            name.Substring 3
            |> fun rest ->
                let map =
                    [ "Greater", ">"; "Less", "<"; "Equals", "="; "Bang", "!"; "Multiply", "*"; "Plus", "+"
                      "Minus", "-"; "Hat", "^"; "At", "@"; "Percent", "%"; "Amp", "&"; "Bar", "|"; "Twiddle", "~"
                      "Dollar", "$"; "Colon", ":"; "Question", "?"; "Comma", ","; "Dot", "."; "Slash", "/" ]
                let builder = StringBuilder()
                let mutable index = 0
                let mutable ok = true
                while index < rest.Length && ok do
                    match map |> List.tryFind (fun (word, _) -> rest.Substring(index).StartsWith(word, StringComparison.Ordinal)) with
                    | Some(word, symbol) ->
                        builder.Append(symbol) |> ignore
                        index <- index + word.Length
                    | None -> ok <- false
                if ok && builder.Length > 0 then Some(builder.ToString()) else None
        match encode with
        | Some symbol -> "(" + symbol + ")"
        | None -> name

let private displayMemberName (name: string) = operatorDisplay name

let private docNameForContainer (compiledNamespace: string) (compiledName: string) =
    if compiledNamespace = "" then compiledName else compiledNamespace + "." + compiledName

let private sourceContainerName (namespaceName: string) (compiledName: string) =
    // F# modules with the same name as a type get the Module suffix in CLR metadata.
    let baseName, arity = splitGenericName compiledName
    let withoutModule =
        if baseName.EndsWith("Module", StringComparison.Ordinal) then baseName.Substring(0, baseName.Length - 6) else baseName
    let full = if namespaceName = "" then withoutModule else namespaceName + "." + withoutModule
    full, arity

type private SourceConstraints =
    { FunctionClauses: Map<string, (string * string) list>
      TypeClauses: Map<string, (int * string) list> }

let private parseSourceConstraints (root: string) : SourceConstraints =
    let functions = Dictionary<string, (string * string) list>()
    let types = Dictionary<string, (int * string) list>()
    let fable = Path.Combine(root, "fable")
    if Directory.Exists fable then
        let regex = System.Text.RegularExpressions.Regex(@"^\s*(type|let)\s+(?:(?:rec|inline|private|internal)\s+)*([A-Za-z_][A-Za-z0-9_']*)\s*<([^>]+)>")
        for file in Directory.GetFiles(fable, "*.fs") do
            try
                for line in File.ReadLines file do
                    let matched = regex.Match line
                    if matched.Success then
                        let kind, name, inner = matched.Groups[1].Value, matched.Groups[2].Value, matched.Groups[3].Value
                        let whenIndex = inner.IndexOf(" when ", StringComparison.Ordinal)
                        if whenIndex > 0 then
                            let parameters = inner.Substring(0, whenIndex).Split(',') |> Array.map (fun p -> p.Trim())
                            let constraintText = inner.Substring(whenIndex + 6).Trim()
                            let clauses =
                                constraintText.Split([| " and " |], StringSplitOptions.RemoveEmptyEntries)
                                |> Array.map (fun clause ->
                                    let clause = clause.Trim()
                                    let colon = clause.IndexOf ':'
                                    if colon > 0 then clause.Substring(0, colon).Trim(), clause.Substring(colon).Trim()
                                    else "", clause)
                                |> Array.filter (fun (param, _) -> param <> "")
                            if kind = "let" then
                                functions[name] <- clauses |> Array.toList
                            elif kind = "type" then
                                let indexed =
                                    clauses
                                    |> Array.choose (fun (param, suffix) ->
                                        let index = parameters |> Array.tryFindIndex ((=) param)
                                        index |> Option.map (fun i -> i, suffix))
                                    |> Array.toList
                                types[name] <- indexed
            with _ -> ()
    { FunctionClauses = functions |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq
      TypeClauses = types |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq }

let rec private namedTypes (t: TypeRef) : (string * TypeRef list) list =
    match t with
    | Named(_, name, args) ->
        let name = splitGenericName name |> fst
        (name, args) :: (args |> List.collect namedTypes)
    | Array element | ByRef element | Ptr element -> namedTypes element
    | Tuple elements -> elements |> List.collect namedTypes
    | _ -> []

let private sourceClauses (source: SourceConstraints) (methodName: string) (methodNames: string[]) (signature: MethodSignature<TypeRef>) =
    let result = ResizeArray<string>()
    match source.FunctionClauses.TryFind methodName with
    | Some clauses ->
        for param, suffix in clauses do
            let sourceIndex = param.TrimStart('\'' )
            // The source parameter order matches the metadata generic parameter order; fall back to the name.
            let mutable found = methodNames |> Array.tryFindIndex ((=) sourceIndex)
            if found.IsNone then
                // find by position among the clauses' source names is not available here; use the first matching name
                ()
            match found with
            | Some index when index < methodNames.Length ->
                result.Add("'" + methodNames[index] + suffix)
            | _ -> ()
    | None -> ()
    let seenTypes = HashSet<string>()
    let rec collect t =
        match t with
        | Named(_, name, args) ->
            let baseName = splitGenericName name |> fst
            if seenTypes.Add baseName then
                match source.TypeClauses.TryFind baseName with
                | Some constraints ->
                    for index, suffix in constraints do
                        if index < args.Length then
                            match args[index] with
                            | Var(variableName, _, _) -> result.Add("'" + variableName + suffix)
                            | _ -> ()
                | None -> ()
            for arg in args do collect arg
        | Array element | ByRef element | Ptr element -> collect element
        | Tuple elements -> for element in elements do collect element
        | _ -> ()
    for parameterType in signature.ParameterTypes do collect parameterType
    collect signature.ReturnType
    result |> Seq.distinct |> Seq.filter (fun clause -> clause <> "") |> Seq.toList

let private typeSourceClauses (source: SourceConstraints) (sourceName: string) (names: string[]) =
    match source.TypeClauses.TryFind sourceName with
    | None -> []
    | Some constraints ->
        constraints
        |> List.choose (fun (index, suffix) ->
            if index >= 0 && index < names.Length then Some("'" + names[index] + suffix) else None)
        |> List.distinct

let private loadPackage (package: PackageRef) =
    try
        let docs = match package.Xml with Some path -> loadDocs path | None -> []
        let sourceConstraints = parseSourceConstraints package.Root
        use stream = File.OpenRead package.Dll
        use pe = new PEReader(stream)
        if not pe.HasMetadata then [] else
        let reader = pe.GetMetadataReader()
        let containers = ResizeArray<Container>()
        let nestedCases = Dictionary<string, Entry list>()

        let typeContext (typeDefHandle: TypeDefinitionHandle) =
            let typeDef = reader.GetTypeDefinition typeDefHandle
            let names = genericParamsArray reader (typeDef.GetGenericParameters())
            names

        let decodeMethodSig (typeDefHandle: TypeDefinitionHandle) (methodHandle: MethodDefinitionHandle) =
            let methodDef = reader.GetMethodDefinition methodHandle
            let typeNames = typeContext typeDefHandle
            let methodNames = genericParamsArray reader (methodDef.GetGenericParameters())
            let context = { TypeParams = typeNames; MethodParams = methodNames }
            let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
            let signature = methodDef.DecodeSignature(provider, context)
            let paramNames = Dictionary<int, string>()
            for parameterHandle in methodDef.GetParameters() do
                let parameter = reader.GetParameter parameterHandle
                if parameter.SequenceNumber > 0 then paramNames[parameter.SequenceNumber - 1] <- reader.GetString parameter.Name
            let parameterTypes = signature.ParameterTypes |> Seq.toArray
            let parameters =
                parameterTypes
                |> Array.mapi (fun index t -> (if paramNames.ContainsKey index then paramNames[index] else ""), t)
                |> Array.toList
            signature, parameters, context, methodNames

        let formatMethodSignature (containerKind: ContainerKind) (displayName: string) (typeNames: string[]) (methodName: string) (methodDef: MethodDefinition) (signature: MethodSignature<TypeRef>) (parameters: (string * TypeRef) list) (context: GenContext) (methodNames: string[]) =
            let genericHeader =
                let pnames = methodNames
                if pnames.Length = 0 then ""
                else
                    let pieces =
                        let handles = methodDef.GetGenericParameters()
                        (constraintsFor reader context handles |> List.map snd)
                        @ sourceClauses sourceConstraints (reader.GetString methodDef.Name) methodNames signature
                        |> List.distinct
                    let names = pnames |> Array.map (fun n -> "'" + n) |> String.concat ", "
                    if pieces.IsEmpty then "<" + names + ">"
                    else "<" + names + " when " + (pieces |> String.concat " and ") + ">"
            let counts = attrArgCounts reader (methodDef.GetCustomAttributes())
            let isFunctionType = function
                | Named(ns, name, args) -> (ns + "." + name).Contains("FSharpFunc") && args.Length = 2
                | _ -> false
            let paramText (name, t) =
                if t = Prim "unit" || (match t with Named(_, "Unit", _) -> true | _ -> false) then "unit"
                else
                    let rendered = if isFunctionType t then "(" + formatType t + ")" else formatType t
                    if name = "" || name.StartsWith("<>") then rendered
                    else name + ": " + rendered
            let argumentText =
                match counts with
                | Some groups when groups.Length > 0 && (groups |> List.sum) = parameters.Length && parameters.Length > 1 ->
                    let mutable rest = parameters
                    let rendered =
                        groups
                        |> List.map (fun count ->
                            let taken = List.take count rest
                            rest <- List.skip count rest
                            if count = 1 then
                                match taken with
                                | [ one ] -> paramText one
                                | _ -> "unit"
                            else
                                "(" + (taken |> List.map paramText |> String.concat ", ") + ")")
                        |> String.concat " -> "
                    rendered + " -> " + formatType signature.ReturnType
                | _ ->
                    match parameters with
                    | [] -> "unit -> " + formatType signature.ReturnType
                    | [ one ] -> paramText one + " -> " + formatType signature.ReturnType
                    | many ->
                        match containerKind with
                        | Module | Union -> (many |> List.map paramText |> String.concat " -> ") + " -> " + formatType signature.ReturnType
                        | _ -> (many |> List.map paramText |> String.concat " * ") + " -> " + formatType signature.ReturnType
            let returnType = formatType signature.ReturnType
            match containerKind with
            | Module ->
                let name = if displayName.StartsWith("(") then displayName else displayName
                Some $"val {name}{genericHeader} : {argumentText}"
            | _ ->
                let args = parameters |> List.map paramText |> String.concat ", "
                Some $"member {displayName}{genericHeader}({args}) : {returnType}"

        let addType (typeDefHandle: TypeDefinitionHandle) =
            let typeDef = reader.GetTypeDefinition typeDefHandle
            let ns = reader.GetString typeDef.Namespace
            let compiledName = reader.GetString typeDef.Name
            let attrs = typeDef.Attributes
            let isPublic = (attrs &&& TypeAttributes.VisibilityMask) = TypeAttributes.Public
            if isPublic && not (compiledName.StartsWith("<", StringComparison.Ordinal)) && not (compiledName.Contains("@")) && not (compiledName.Contains("DebugTypeProxy")) then
                let custom = typeDef.GetCustomAttributes()
                let mapping = firstCompilationMapping reader custom
                let fullName, arity = sourceContainerName ns compiledName
                let docContainerName = docNameForContainer ns compiledName
                let typeGenericNames = genericParamsArray reader (typeDef.GetGenericParameters())
                let typeContext = { TypeParams = typeGenericNames; MethodParams = [||] }
                let typeDoc = findDoc docs 'T' docContainerName 0
                let kind =
                    match mapping with
                    | Some 7 -> Module
                    | Some 1 -> Union
                    | Some 2 -> Record
                    | Some 3 -> if attrs.HasFlag TypeAttributes.Interface then Interface else Object
                    | _ ->
                        if attrs.HasFlag TypeAttributes.Interface then Interface
                        elif attrs.HasFlag TypeAttributes.Abstract && attrs.HasFlag TypeAttributes.Sealed then Module
                        else Object
                let compiledFull = if ns = "" then compiledName else ns + "." + compiledName
                let members = ResizeArray<Entry>()
                let cases = ResizeArray<Entry>()
                if kind = Union then
                    for nestedHandle in typeDef.GetNestedTypes() do
                        let nested = reader.GetTypeDefinition nestedHandle
                        let nestedName = reader.GetString nested.Name
                        let baseName =
                            match nested.BaseType.Kind with
                            | HandleKind.TypeDefinition -> Some(reader.GetString (reader.GetTypeDefinition(TypeDefinitionHandle.op_Explicit nested.BaseType)).Name)
                            | HandleKind.TypeReference -> Some(reader.GetString (reader.GetTypeReference(TypeReferenceHandle.op_Explicit nested.BaseType)).Name)
                            | HandleKind.TypeSpecification ->
                                match TypeProvider.decodeType reader typeContext nested.BaseType with
                                | Named(_, baseName, _) -> Some baseName
                                | _ -> None
                            | _ -> None
                        let isCase = nestedName <> "Tags" && not (nestedName.StartsWith("<", StringComparison.Ordinal)) && baseName = Some compiledName
                        if isCase then
                            let properties =
                                [ for propertyHandle in nested.GetProperties() do
                                    let property = reader.GetPropertyDefinition propertyHandle
                                    let name = reader.GetString property.Name
                                    let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
                                    let sigInfo = property.DecodeSignature(provider, typeContext)
                                    match name with
                                    | "Tag" -> ()
                                    | "Item" -> yield ("", sigInfo.ReturnType)
                                    | name when name.StartsWith("Is", StringComparison.Ordinal) -> ()
                                    | name -> yield (name, sigInfo.ReturnType) ]
                            let payloadText (name, t) =
                                if name = "" then formatType t else name + ": " + formatType t
                            let caseSignature =
                                if properties.IsEmpty then $"| {nestedName}"
                                else $"| {nestedName} of " + (properties |> List.map payloadText |> String.concat " * ")
                            let caseDocName = docContainerName + "." + nestedName
                            let caseDoc = findDoc docs 'T' caseDocName 0 |> Option.map _.Info
                            let caseEntry =
                                { PackageId = package.Id; Version = package.Version; Kind = UnionCase
                                  FullName = fullName + "." + nestedName; ContainerFullName = fullName; CompiledContainer = compiledFull
                                  MemberName = nestedName; DisplayName = nestedName; Signature = Some caseSignature; Doc = caseDoc; TypeParams = [] }
                            cases.Add caseEntry
                    let typeSignature =
                        let sourceName = splitGenericName compiledName |> fst
                        let short = fullName.Split('.') |> Array.last
                        let typePieces = typeSourceClauses sourceConstraints sourceName typeGenericNames
                        let header =
                            if typeGenericNames.Length = 0 then short
                            else
                                let names = typeGenericNames |> Array.map (fun n -> "'" + n) |> String.concat ", "
                                if typePieces.IsEmpty then short + "<" + names + ">"
                                else short + "<" + names + " when " + (typePieces |> String.concat " and ") + ">"
                        let casesText = cases |> Seq.map (fun c -> c.Signature |> Option.defaultValue "") |> String.concat " "
                        Some $"type {header} = {casesText}"
                    let typeDocInfo = typeDoc |> Option.map _.Info
                    containers.Add { PackageId = package.Id; Version = package.Version; CompiledName = compiledFull; FullName = fullName; ShortName = fullName.Split('.') |> Array.last; Kind = kind; Signature = typeSignature; Doc = typeDocInfo; Cases = cases |> Seq.toList; Members = [] }
                else
                    // Methods
                    for methodHandle in typeDef.GetMethods() do
                        let methodDef = reader.GetMethodDefinition methodHandle
                        let name = reader.GetString methodDef.Name
                        let methodAttrs = methodDef.Attributes
                        let isPublicMethod = (methodAttrs &&& MethodAttributes.MemberAccessMask) = MethodAttributes.Public
                        let custom = methodDef.GetCustomAttributes()
                        let skip =
                            not isPublicMethod
                            || isCompilerGenerated reader custom
                            || name.StartsWith("<", StringComparison.Ordinal)
                            || name = ".ctor" || name = ".cctor"
                            || name.Contains("@")
                            || name.EndsWith("$W", StringComparison.Ordinal)
                            || name.StartsWith("get_", StringComparison.Ordinal)
                            || name.StartsWith("set_", StringComparison.Ordinal)
                            || name.StartsWith("add_", StringComparison.Ordinal)
                            || name.StartsWith("remove_", StringComparison.Ordinal)
                            || (name = "Equals" || name = "GetHashCode" || name = "CompareTo" || name = "ToString") && kind <> Module
                        if not skip then
                            let signature, parameters, context, methodNames = decodeMethodSig typeDefHandle methodHandle
                            let display = displayMemberName name
                            let methodDisplay = if display.StartsWith("(") then display else display
                            let memberDocName =
                                let methodArity = methodNames.Length
                                let containerDoc = if arity > 0 then $"{docContainerName}`{arity}" else docContainerName
                                containerDoc + "." + name + (if methodArity > 0 then $"\u0060\u0060{methodArity}" else "")
                            let doc = findDoc docs 'M' memberDocName (Seq.length signature.ParameterTypes)
                            let sigText =
                                formatMethodSignature kind methodDisplay (genericParamsArray reader (typeDef.GetGenericParameters())) methodDisplay methodDef signature parameters context methodNames
                            let memberKind = if kind = Module then ModuleFunction else MemberMethod
                            let entry =
                                { PackageId = package.Id; Version = package.Version; Kind = memberKind
                                  FullName = fullName + "." + display; ContainerFullName = fullName; CompiledContainer = compiledFull
                                  MemberName = name; DisplayName = display; Signature = sigText; Doc = doc |> Option.map _.Info
                                  TypeParams = methodNames |> Array.toList }
                            members.Add entry
                    // Properties
                    for propertyHandle in typeDef.GetProperties() do
                        let property = reader.GetPropertyDefinition propertyHandle
                        let name = reader.GetString property.Name
                        let accessors = property.GetAccessors()
                        let getterPublic =
                            not accessors.Getter.IsNil &&
                            let getter = reader.GetMethodDefinition accessors.Getter
                            (getter.Attributes &&& MethodAttributes.MemberAccessMask) = MethodAttributes.Public
                        if getterPublic && not (name.StartsWith("<", StringComparison.Ordinal)) && name <> "DebuggerDisplay" then
                            let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
                            let sigInfo = property.DecodeSignature(provider, typeContext)
                            let display = displayMemberName name
                            let doc = findDoc docs 'P' (docContainerName + "." + name) 0
                            let sigText =
                                match kind with
                                | Module -> $"val {display} : {formatType sigInfo.ReturnType}"
                                | _ -> $"member {display} : {formatType sigInfo.ReturnType}"
                            let entry =
                                { PackageId = package.Id; Version = package.Version
                                  Kind = if kind = Module then ModuleValue else MemberProperty
                                  FullName = fullName + "." + display; ContainerFullName = fullName; CompiledContainer = compiledFull
                                  MemberName = name; DisplayName = display; Signature = Some sigText; Doc = doc |> Option.map _.Info; TypeParams = [] }
                            members.Add entry
                    // Records / interfaces / classes: public fields too, mostly for records.
                    for fieldHandle in typeDef.GetFields() do
                        let field = reader.GetFieldDefinition fieldHandle
                        let fieldAttrs = field.Attributes
                        let name = reader.GetString field.Name
                        if (fieldAttrs &&& FieldAttributes.FieldAccessMask) = FieldAttributes.Public && not (name.StartsWith("<", StringComparison.Ordinal)) && not (name.StartsWith("_", StringComparison.Ordinal)) then
                            let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
                            let fieldType = field.DecodeSignature(provider, typeContext)
                            let doc = findDoc docs 'F' (docContainerName + "." + name) 0
                            let entry =
                                { PackageId = package.Id; Version = package.Version; Kind = Field
                                  FullName = fullName + "." + name; ContainerFullName = fullName; CompiledContainer = compiledFull
                                  MemberName = name; DisplayName = name; Signature = Some($"val {name} : {formatType fieldType}"); Doc = doc |> Option.map _.Info; TypeParams = [] }
                            members.Add entry
                    let sigText =
                        let sourceName = splitGenericName compiledName |> fst
                        let short = fullName.Split('.') |> Array.last
                        let typePieces = typeSourceClauses sourceConstraints sourceName typeGenericNames
                        let header =
                            if typeGenericNames.Length = 0 then short
                            else
                                let names = typeGenericNames |> Array.map (fun n -> "'" + n) |> String.concat ", "
                                if typePieces.IsEmpty then short + "<" + names + ">"
                                else short + "<" + names + " when " + (typePieces |> String.concat " and ") + ">"
                        match kind with
                        | Interface -> Some $"type {header}"
                        | Module -> None
                        | _ -> Some $"type {header}"
                    containers.Add { PackageId = package.Id; Version = package.Version; CompiledName = compiledFull; FullName = fullName; ShortName = fullName.Split('.') |> Array.last; Kind = kind; Signature = sigText; Doc = typeDoc |> Option.map _.Info; Cases = []; Members = members |> Seq.toList }

        for handle in reader.TypeDefinitions do addType handle
        // Union case docs are matched inside addType through findDoc on T: nested docs.
        containers |> Seq.toList
    with _ -> []

// ---------- Lookup and output ----------

type private Model =
    { Containers: Container list
      Entries: Entry list
      Source: SourceInfo }

let private loadModel (source: SourceInfo) =
    let containers = source.Packages |> List.collect loadPackage
    let entries = containers |> List.collect (fun c -> c.Cases @ c.Members)
    { Containers = containers; Entries = entries; Source = source }

let private jsonString (value: string) = "\"" + JavaScriptEncoder.Default.Encode(value) + "\""
let private jsonOption value = match value with Some(v: string) -> jsonString v | None -> "null"

let private firstSentence (text: string) =
    let text = text.Trim()
    if text = "" then ""
    else
        let mutable index = 0
        let mutable endIndex = -1
        while index < text.Length && endIndex < 0 do
            if text[index] = '.' && (index + 1 = text.Length || Char.IsWhiteSpace text[index + 1]) then endIndex <- index
            index <- index + 1
        if endIndex >= 0 then text.Substring(0, endIndex + 1) else text

let private wrap (width: int) (text: string) =
    let lines = ResizeArray<string>()
    for paragraph in text.Split('\n') do
        let paragraph = paragraph.Trim()
        if paragraph = "" then lines.Add ""
        else
            let words = paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            let current = StringBuilder()
            for word in words do
                if current.Length > 0 && current.Length + 1 + word.Length > width then
                    lines.Add(current.ToString())
                    current.Clear() |> ignore
                if current.Length > 0 then current.Append(' ') |> ignore
                current.Append(word) |> ignore
            if current.Length > 0 then lines.Add(current.ToString())
    lines |> Seq.toList

let private normalizeQuery (query: string) =
    query.Trim().Trim('`').Replace("Axial.", "").TrimStart('.')
        .Replace("FramingModule.", "Framing.")

let private resolvedName (container: Container) = container.FullName

let private matchContainer (model: Model) (query: string) =
    let normalized = normalizeQuery query
    let exactFull (c: Container) = c.FullName.Equals(normalized, StringComparison.OrdinalIgnoreCase)
    let ignoreModuleSuffix (name: string) =
        if name.EndsWith("Module", StringComparison.Ordinal) then name.Substring(0, name.Length - 6) else name
    let normalizedIgnoreModule = ignoreModuleSuffix normalized
    let candidates =
        model.Containers
        |> List.filter (fun c ->
            exactFull c
            || c.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)
            || c.ShortName.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || c.FullName.Equals(normalizedIgnoreModule, StringComparison.OrdinalIgnoreCase)
            || ignoreModuleSuffix c.FullName = normalizedIgnoreModule)
    candidates |> List.sortBy (fun c ->
        match c.Kind with
        | Union -> 0
        | Module -> 1
        | _ -> 2)

let private editDistance (a: string) (b: string) =
    let a = a.ToLowerInvariant()
    let b = b.ToLowerInvariant()
    let d = Array2D.init (a.Length + 1) (b.Length + 1) (fun i j -> if i = 0 then j elif j = 0 then i else 0)
    for i in 1 .. a.Length do
        for j in 1 .. b.Length do
            let cost = if a[i - 1] = b[j - 1] then 0 else 1
            d[i, j] <- min (min (d[i - 1, j] + 1) (d[i, j - 1] + 1)) (d[i - 1, j - 1] + cost)
    d[a.Length, b.Length]

let private nearestNames (model: Model) (query: string) =
    let allNames =
        (model.Containers |> List.map (fun c -> c.FullName))
        @ (model.Entries |> List.map (fun e -> e.FullName))
        |> List.distinct
    let lower = query.ToLowerInvariant()
    allNames
    |> List.map (fun name ->
        let lname = name.ToLowerInvariant()
        let score =
            if lname.Contains lower then 0
            elif lower.Contains lname then 1
            else 2 + editDistance query name
        name, score)
    |> List.sortBy snd
    |> List.truncate 8
    |> List.map fst

let private entryLine (entry: Entry) =
    let sigText = entry.Signature |> Option.defaultValue "(signature unavailable from metadata)"
    let summary = entry.Doc |> Option.map (fun d -> firstSentence d.Summary) |> Option.defaultValue ""
    if summary = "" then $"{entry.FullName} : {sigText}"
    else $"{entry.FullName} : {sigText} — {summary}"

let private containerDetail (container: Container) =
    match container.Kind with
    | Union ->
        let sigText = container.Signature |> Option.defaultValue $"type {container.FullName}"
        let lines = ResizeArray<string>()
        lines.Add($"{container.FullName} ({container.PackageId} {container.Version})")
        lines.Add(sigText)
        match container.Doc with
        | Some doc ->
            if doc.Summary <> "" then lines.Add(""); for line in wrap 96 doc.Summary do lines.Add line
            if doc.Remarks <> "" then lines.Add(""); for line in wrap 96 doc.Remarks do lines.Add line
        | None -> lines.Add("No XML documentation for this member in the package.")
        if not container.Cases.IsEmpty then
            lines.Add("")
            for c in container.Cases do
                let summary = c.Doc |> Option.map (fun d -> " — " + d.Summary) |> Option.defaultValue ""
                lines.Add((c.Signature |> Option.defaultValue c.DisplayName) + summary)
        lines |> Seq.truncate 40 |> Seq.toList
    | _ ->
        let lines = ResizeArray<string>()
        lines.Add($"{container.FullName} ({container.PackageId} {container.Version})")
        match container.Doc with
        | Some doc when doc.Summary <> "" -> lines.Add(doc.Summary)
        | _ -> ()
        for entry in container.Members do lines.Add(entryLine entry)
        lines |> Seq.toList

let private detailLines (entry: Entry) (model: Model) =
    let lines = ResizeArray<string>()
    lines.Add($"{entry.FullName} ({entry.PackageId} {entry.Version})")
    match entry.Signature with
    | Some signature -> lines.Add(signature)
    | None -> lines.Add("Signature unavailable: the package metadata did not allow a safe F# signature.")
    match entry.Doc with
    | Some doc ->
        if doc.Summary <> "" then
            lines.Add("")
            lines.AddRange(wrap 96 doc.Summary)
        if doc.Remarks <> "" then
            lines.Add("")
            lines.AddRange(wrap 96 doc.Remarks)
        if not doc.Params.IsEmpty then
            lines.Add("")
            for name, text in doc.Params do lines.Add($"  {name}: {text}")
        match doc.Returns with
        | Some returns -> lines.Add($"Returns: {returns}")
        | None -> ()
        match doc.Example with
        | Some example ->
            lines.Add("")
            lines.Add("Example:")
            for line in example.Split('\n') do lines.Add(line.TrimEnd())
        | None -> ()
    | None ->
        lines.Add("")
        lines.Add("No XML documentation for this member in the package.")
    let twins =
        model.Entries
        |> List.filter (fun other -> other.CompiledContainer = entry.CompiledContainer && other.FullName <> entry.FullName)
        |> List.map (fun other ->
            let common =
                let a, b = other.DisplayName.ToLowerInvariant(), entry.DisplayName.ToLowerInvariant()
                let mutable i = 0
                while i < min a.Length b.Length && a[i] = b[i] do i <- i + 1
                i
            let score = editDistance other.DisplayName entry.DisplayName - common
            other, score)
        |> List.sortBy snd
        |> List.truncate 5
        |> List.map fst
    if not twins.IsEmpty then
        lines.Add("")
        lines.Add("Near twins:")
        for twin in twins do
            let sigText = twin.Signature |> Option.defaultValue "(signature unavailable)"
            let summary = twin.Doc |> Option.map (fun d -> firstSentence d.Summary) |> Option.defaultValue ""
            lines.Add((if summary = "" then $"  {twin.FullName} : {sigText}" else $"  {twin.FullName} : {sigText} — {summary}"))
    if lines.Count > 40 then
        let kept = lines |> Seq.truncate 39 |> Seq.toList
        kept @ [ "…" ]
    else lines |> Seq.toList

let private searchText (entry: Entry) =
    let docText =
        match entry.Doc with
        | None -> ""
        | Some d ->
            String.concat " " ([ d.Summary; d.Remarks; d.Example |> Option.defaultValue ""; d.Returns |> Option.defaultValue "" ]
                               @ (d.Params |> List.map (fun (name, text) -> name + " " + text)))
    entry.FullName + " " + entry.DisplayName + " " + docText

let private findHits (model: Model) (query: string) =
    let lowerQuery = query.ToLowerInvariant().Trim()
    let tokens = lowerQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries)
    let score (entry: Entry) =
        let name = entry.FullName.ToLowerInvariant() + " " + entry.DisplayName.ToLowerInvariant()
        let comments = (entry.Doc |> Option.map (fun d -> String.concat " " [ d.Summary; d.Remarks; d.Example |> Option.defaultValue ""; d.Returns |> Option.defaultValue "" ]) |> Option.defaultValue "").ToLowerInvariant()
        let mutable total = 0
        if lowerQuery <> "" then
            if name.Contains lowerQuery then total <- total + 120
            if comments.Contains lowerQuery then total <- total + 35
            for token in tokens do
                if name.Contains token then total <- total + 50
                if entry.DisplayName.ToLowerInvariant().StartsWith token then total <- total + 20
                if comments.Contains token then total <- total + 8
        total
    model.Entries
    |> List.map (fun entry -> entry, score entry)
    |> List.filter (fun (_, score) -> score > 0)
    |> List.sortWith (fun (left, leftScore) (right, rightScore) ->
        let byScore = if rightScore < leftScore then -1 elif rightScore > leftScore then 1 else 0
        if byScore <> 0 then byScore else String.CompareOrdinal(left.FullName, right.FullName))
    |> List.truncate 10
    |> List.map (fun (entry, _) ->
        let summary = entry.Doc |> Option.map (fun d -> firstSentence d.Summary) |> Option.defaultValue ""
        let text = entryLine entry
        if text.Length > 180 then text.Substring(0, 177) + "…" else text)

let private jsonMessage (text: string) = jsonString text

let private emitError (asJson: bool) (code: string) (message: string) (exitCode: int) =
    if asJson then
        Console.WriteLine($"{{\"schema\":\"axial.api.v1\",\"command\":\"api\",\"status\":\"error\",\"errorCode\":{jsonString code},\"message\":{jsonMessage message}}}")
    else
        eprintfn "%s" message
    exitCode

let private emitText (asJson: bool) (text: string) (extraJson: string) (exitCode: int) =
    if asJson then
        Console.WriteLine($"{{\"schema\":\"axial.api.v1\",\"command\":\"api\",\"status\":\"ok\",\"errorCode\":null,\"message\":{jsonMessage text}{extraJson}}}")
    else
        printfn "%s" text
    exitCode

let private run (root: string) (asJson: bool) (args: string list) =
    let rec parse (name: string option) (find: string option) (project: string option) (arguments: string list) =
        match arguments with
        | [] -> Ok(name, find, project)
        | "--find" :: query :: rest -> parse name (Some query) project rest
        | "--project" :: path :: rest -> parse name find (Some path) rest
        | "--json" :: rest -> parse name find project rest
        | argument :: rest when not (argument.StartsWith("--", StringComparison.Ordinal)) && name.IsNone -> parse (Some argument) find project rest
        | _ -> Error "Usage: axial api <name> | axial api --find <text> | axial api --project <path> <name> [--json]"
    match parse None None None args with
    | Error usage -> emitError asJson "AXIAL_USAGE" usage 1
    | Ok(name, find, project) ->
        match discover root project with
        | Error message -> emitError asJson "AXIAL_API_NOT_FOUND" message 2
        | Ok source ->
            let model = loadModel source
            if model.Containers.IsEmpty && model.Entries.IsEmpty then
                let found = source.Packages |> List.map (fun p -> p.Id + " " + p.Version) |> String.concat ", "
                emitError asJson "AXIAL_API_NOT_FOUND" ("Axial packages were found, but no API metadata could be read: " + found + ".") 2
            else
                let prefix =
                    if source.FromCache then source.Notice + "\n" else ""
                match find, name with
                | Some query, _ when query.Trim() <> "" ->
                    let hits = findHits model query
                    if hits.IsEmpty then
                        let nearest = nearestNames model query
                        let message =
                            ($"No API matches '{query}'." + (if nearest.IsEmpty then "" else " Nearest: " + String.concat ", " nearest))
                            + (if source.FromCache then "\n" + source.Notice else "")
                        emitError asJson "AXIAL_API_UNKNOWN" message 1
                    else
                        let text = String.concat "\n" hits + prefix
                        let extra = ",\"hits\":" + "[" + (hits |> List.map jsonString |> String.concat ",") + "]" + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
                        emitText asJson text extra 0
                | _, Some query ->
                    // Package listing when the query names a package.
                    let packageMatch =
                        source.Packages |> List.tryFind (fun p -> p.Id.Equals(normalizeQuery query, StringComparison.OrdinalIgnoreCase) || p.Id.Equals(query, StringComparison.OrdinalIgnoreCase))
                    match packageMatch with
                    | Some package ->
                        let entries = model.Entries |> List.filter (fun e -> e.PackageId.Equals(package.Id, StringComparison.OrdinalIgnoreCase) && e.Version = package.Version)
                        if entries.IsEmpty then
                            emitError asJson "AXIAL_API_UNKNOWN" $"No documented API found for package {package.Id} {package.Version}." 1
                        else
                            let header = $"{package.Id} {package.Version}" + (if source.FromCache then "\n" + source.Notice else "")
                            let lines = entries |> List.map entryLine
                            let text = String.concat "\n" (header :: lines)
                            let extra = ",\"package\":" + jsonString package.Id + ",\"version\":" + jsonString package.Version + ",\"functions\":" + "[" + (entries |> List.map (fun e -> jsonString e.FullName) |> String.concat ",") + "]" + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
                            emitText asJson text extra 0
                    | None ->
                        // Full qualified member or container, then short container/member form.
                        let splitAtLastDot (value: string) =
                            match value.LastIndexOf '.' with
                            | -1 -> None
                            | index -> Some(value.Substring(0, index), value.Substring(index + 1))
                        let memberMatch =
                            let direct = model.Entries |> List.tryFind (fun e -> e.FullName.Equals(normalizeQuery query, StringComparison.OrdinalIgnoreCase) || e.FullName.Equals(query, StringComparison.OrdinalIgnoreCase))
                            match direct with
                            | Some entry -> Some entry
                            | None ->
                                match splitAtLastDot query with
                                | None -> None
                                | Some(containerQuery, memberQuery) ->
                                    let containers = matchContainer model containerQuery
                                    containers
                                    |> List.tryPick (fun container ->
                                        container.Cases @ container.Members
                                        |> List.tryFind (fun e ->
                                            e.MemberName.Equals(memberQuery, StringComparison.OrdinalIgnoreCase)
                                            || e.DisplayName.Equals(memberQuery, StringComparison.OrdinalIgnoreCase)
                                            || e.DisplayName.Trim('(', ')').Equals(memberQuery.Trim('(', ')'), StringComparison.OrdinalIgnoreCase)
                                            || (e.MemberName.StartsWith("op_", StringComparison.Ordinal) && operatorDisplay e.MemberName = memberQuery)))
                        match memberMatch with
                        | Some entry ->
                            let text = prefix + String.concat "\n" (detailLines entry model)
                            let extra = ",\"name\":" + jsonString entry.FullName + ",\"package\":" + jsonString entry.PackageId + ",\"version\":" + jsonString entry.Version
                                        + ",\"signature\":" + jsonOption entry.Signature
                                        + ",\"summary\":" + jsonOption (entry.Doc |> Option.map _.Summary)
                                        + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
                            emitText asJson text extra 0
                        | None ->
                            let containers = matchContainer model query
                            match containers with
                            | container :: _ ->
                                let lines = containerDetail container
                                let text = prefix + String.concat "\n" lines
                                let extra = ",\"name\":" + jsonString container.FullName + ",\"package\":" + jsonString container.PackageId + ",\"version\":" + jsonString container.Version + ",\"source\":" + jsonString (if source.FromCache then "cache" else "project")
                                emitText asJson text extra 0
                            | [] ->
                                let nearest = nearestNames model query
                                let message = $"No API matches '{query}'." + (if nearest.IsEmpty then "" else " Nearest: " + String.concat ", " nearest) + (if source.FromCache then "\n" + source.Notice else "")
                                emitError asJson "AXIAL_API_UNKNOWN" message 1
                | Some _, _ ->
                    emitError asJson "AXIAL_USAGE" "Usage: axial api <name> | axial api --find <text> | axial api --project <path> <name> [--json]" 1
                | None, None ->
                    emitError asJson "AXIAL_USAGE" "Usage: axial api <name> | axial api --find <text> | axial api --project <path> <name> [--json]" 1

let internal command (root: string) (asJson: bool) (args: string list) = run root asJson args
