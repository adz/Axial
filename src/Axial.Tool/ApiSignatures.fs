/// DLL metadata reading and F# signature formatting for `axial api`.
module internal Axial.Tool.ApiSignatures
open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open Axial.Tool.ApiPackages
type TypeRef =
    | Prim of string | Named of ns: string * name: string * args: TypeRef list | Var of name: string * index: int
    | Array of TypeRef | ByRef of TypeRef | Ptr of TypeRef | Tuple of TypeRef list
type GenContext = { TypeParams: string[]; MethodParams: string[] }
type EntryKind = ModuleFunction | ModuleValue | MemberMethod | MemberProperty | UnionCase | Field
type Entry =
    { PackageId: string; Version: string; Kind: EntryKind; FullName: string; ContainerFullName: string
      CompiledContainer: string; MemberName: string; DisplayName: string; Signature: string option; Doc: DocInfo option }
type ContainerKind = Module | Union | Object | Record | Interface
type Container =
    { PackageId: string; Version: string; CompiledName: string; FullName: string; ShortName: string; Kind: ContainerKind
      Signature: string option; Doc: DocInfo option; Cases: Entry list; Members: Entry list }
type Model = { Containers: Container list; Entries: Entry list; Source: SourceInfo }
let private primitiveName = function
    | PrimitiveTypeCode.Void -> "unit" | PrimitiveTypeCode.Boolean -> "bool" | PrimitiveTypeCode.Char -> "char"
    | PrimitiveTypeCode.SByte -> "sbyte" | PrimitiveTypeCode.Byte -> "byte" | PrimitiveTypeCode.Int16 -> "int16"
    | PrimitiveTypeCode.UInt16 -> "uint16" | PrimitiveTypeCode.Int32 -> "int" | PrimitiveTypeCode.UInt32 -> "uint32"
    | PrimitiveTypeCode.Int64 -> "int64" | PrimitiveTypeCode.UInt64 -> "uint64" | PrimitiveTypeCode.Single -> "single"
    | PrimitiveTypeCode.Double -> "float" | PrimitiveTypeCode.String -> "string" | PrimitiveTypeCode.Object -> "obj"
    | PrimitiveTypeCode.IntPtr -> "nativeint" | PrimitiveTypeCode.UIntPtr -> "unativeint"
    | PrimitiveTypeCode.TypedReference -> "TypedReference" | _ -> "obj"
let splitGenericName (name: string) =
    match name.IndexOf '`' with
    | -1 -> name, 0
    | index ->
        let arity = match Int32.TryParse(name.Substring(index + 1)) with true, n -> n | _ -> 0
        name.Substring(0, index), arity
type private TypeProvider() =
    static member decodeType reader (context: GenContext) (handle: EntityHandle) =
        let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
        match handle.Kind with
        | HandleKind.TypeDefinition -> provider.GetTypeFromDefinition(reader, TypeDefinitionHandle.op_Explicit handle, 0uy)
        | HandleKind.TypeReference -> provider.GetTypeFromReference(reader, TypeReferenceHandle.op_Explicit handle, 0uy)
        | HandleKind.TypeSpecification -> provider.GetTypeFromSpecification(reader, context, TypeSpecificationHandle.op_Explicit handle, 0uy)
        | _ -> Prim "obj"
    interface ISimpleTypeProvider<TypeRef> with
        member _.GetPrimitiveType code = Prim(primitiveName code)
        member _.GetTypeFromDefinition(reader, handle, _) = let d = reader.GetTypeDefinition handle in Named(reader.GetString d.Namespace, reader.GetString d.Name, [])
        member _.GetTypeFromReference(reader, handle, _) = let r = reader.GetTypeReference handle in Named(reader.GetString r.Namespace, reader.GetString r.Name, [])
    interface IConstructedTypeProvider<TypeRef> with
        member _.GetSZArrayType element = Array element
        member _.GetArrayType(element, _) = Array element
        member _.GetByReferenceType element = ByRef element
        member _.GetPointerType element = Ptr element
        member _.GetGenericInstantiation(genericType, arguments) =
            match genericType with Named(ns, name, _) -> Named(ns, name, arguments |> Seq.toList) | other -> other
    interface ISignatureTypeProvider<TypeRef, GenContext> with
        member this.GetTypeFromSpecification(reader, context, handle, _) =
            reader.GetTypeSpecification(handle).DecodeSignature(this :> ISignatureTypeProvider<TypeRef, GenContext>, context)
        member _.GetPinnedType element = element
        member _.GetModifiedType(_, unmodified, _) = unmodified
        member _.GetGenericTypeParameter(context, index) =
            Var((if index >= 0 && index < context.TypeParams.Length then context.TypeParams[index] else $"T{index}"), index)
        member _.GetGenericMethodParameter(context, index) =
            Var((if index >= 0 && index < context.MethodParams.Length then context.MethodParams[index] else $"M{index}"), index)
        member _.GetFunctionPointerType _ = Prim "nativeint"
let private aliasName (ns: string) (name: string) =
    match (if ns = "" then splitGenericName name |> fst else ns + "." + (splitGenericName name |> fst)) with
    | "System.Boolean" -> Some "bool" | "System.Char" -> Some "char" | "System.SByte" -> Some "sbyte"
    | "System.Byte" -> Some "byte" | "System.Int16" -> Some "int16" | "System.UInt16" -> Some "uint16"
    | "System.Int32" -> Some "int" | "System.UInt32" -> Some "uint32" | "System.Int64" -> Some "int64"
    | "System.UInt64" -> Some "uint64" | "System.Single" -> Some "single" | "System.Double" -> Some "float"
    | "System.String" -> Some "string" | "System.Object" -> Some "obj" | "System.IntPtr" -> Some "nativeint"
    | "System.UIntPtr" -> Some "unativeint" | "System.Exception" -> Some "exn" | "System.Decimal" -> Some "decimal"
    | "Microsoft.FSharp.Core.Unit" -> Some "unit" | _ -> None
let private isFunctionType t =
    match t with Named(ns, name, args) -> (ns + "." + name).Contains("FSharpFunc") && args.Length = 2 | _ -> false
/// The items of a tuple. .NET keeps at most seven beside each other, and the rest in a tuple in the eighth place.
let rec private tupleItems t =
    match t with
    | Named("System", "Tuple`8", args) -> List.take 7 args @ tupleItems (List.item 7 args)
    | Named("System", name, args) when name.StartsWith("Tuple`", StringComparison.Ordinal) -> args
    | other -> [ other ]

let private isTupleLike t =
    match t with
    | Tuple _ -> true
    | Named(ns, name, args) -> (ns + "." + name).StartsWith("System.Tuple`", StringComparison.Ordinal) && args.Length > 1
    | _ -> false
let rec formatType (t: TypeRef) : string =
    let formatArg t =
        if isFunctionType t || isTupleLike t then "(" + formatType t + ")" else formatType t
    match t with
    | Prim name -> name
    | Var(name, _) -> if name.StartsWith "'" then name else "'" + name
    | Array element -> formatArg element + " array"
    | ByRef element -> "byref<" + formatType element + ">"
    | Ptr element -> "nativeptr<" + formatType element + ">"
    | Tuple elements -> elements |> List.map formatArg |> String.concat " * "
    | Named(ns, name, args) ->
        let full = if ns = "" then name else ns + "." + name
        match aliasName ns name with
        | Some alias -> alias
        | None ->
            match full, args with
            | "Microsoft.FSharp.Core.FSharpFunc`2", [ argument; result ] -> formatArg argument + " -> " + formatType result
            | "Microsoft.FSharp.Core.FSharpOption`1", [ value ] -> formatArg value + " option"
            | "Microsoft.FSharp.Core.FSharpValueOption`1", [ value ] -> formatArg value + " voption"
            | "Microsoft.FSharp.Collections.FSharpList`1", [ value ] -> formatArg value + " list"
            | "Microsoft.FSharp.Collections.FSharpMap`2", [ key; value ] -> $"Map<{formatType key}, {formatType value}>"
            | "Microsoft.FSharp.Collections.FSharpSet`1", [ value ] -> $"Set<{formatType value}>"
            | "Microsoft.FSharp.Core.FSharpResult`2", [ ok; error ] | "Microsoft.FSharp.Core.Result`2", [ ok; error ] -> $"Result<{formatType ok}, {formatType error}>"
            | "Microsoft.FSharp.Core.FSharpChoice`2", [ a; b ] -> $"Choice<{formatType a}, {formatType b}>"
            | "Microsoft.FSharp.Control.FSharpAsync`1", [ value ] -> $"Async<{formatType value}>"
            | "System.Collections.Generic.IEnumerable`1", [ value ] -> $"seq<{formatType value}>"
            | "System.Threading.Tasks.Task`1", [ value ] -> $"Task<{formatType value}>"
            | "System.Threading.Tasks.ValueTask`1", [ value ] -> $"ValueTask<{formatType value}>"
            | _ when isTupleLike t -> tupleItems t |> List.map formatArg |> String.concat " * "
            | _ ->
                let baseName = splitGenericName name |> fst
                let short = match baseName.LastIndexOf '+' with -1 -> baseName | index -> baseName.Substring(index + 1)
                if args.IsEmpty then short else short + "<" + (args |> List.map formatType |> String.concat ", ") + ">"
let private genericParamsArray (reader: MetadataReader) (handles: GenericParameterHandleCollection) =
    let arr = Array.zeroCreate<string> handles.Count
    for handle in handles do
        let gp = reader.GetGenericParameter handle
        if gp.Index >= 0 && gp.Index < arr.Length then arr[gp.Index] <- reader.GetString gp.Name
    arr
let private constraintsFor (reader: MetadataReader) (context: GenContext) (handles: GenericParameterHandleCollection) =
    [ for handle in handles do
        let gp = reader.GetGenericParameter handle
        let name, attrs = reader.GetString gp.Name, int gp.Attributes
        let valueType = (attrs &&& int GenericParameterAttributes.NotNullableValueTypeConstraint) <> 0
        let pieces = ResizeArray<string>()
        if valueType then pieces.Add($"'{name} : struct")
        if (attrs &&& int GenericParameterAttributes.ReferenceTypeConstraint) <> 0 then pieces.Add($"'{name} : not struct")
        if not valueType && (attrs &&& int GenericParameterAttributes.DefaultConstructorConstraint) <> 0 then pieces.Add($"'{name} : (new : unit -> '{name})")
        for constraintHandle in gp.GetConstraints() do
            let formatted = formatType (TypeProvider.decodeType reader context (reader.GetGenericParameterConstraint(constraintHandle).Type))
            if formatted <> "" && formatted <> "obj" && formatted <> "ValueType" && not (formatted.EndsWith("ISupportsByRefLike")) then
                pieces.Add($"'{name} :> {formatted}")
        for piece in pieces |> Seq.distinct do yield piece ] |> List.distinct
let private attrName (reader: MetadataReader) (handle: CustomAttributeHandle) =
    try
        let attribute = reader.GetCustomAttribute handle
        match attribute.Constructor.Kind with
        | HandleKind.MethodDefinition ->
            let m = reader.GetMethodDefinition(MethodDefinitionHandle.op_Explicit attribute.Constructor)
            reader.GetString (reader.GetTypeDefinition(m.GetDeclaringType())).Name
        | HandleKind.MemberReference ->
            let r = reader.GetMemberReference(MemberReferenceHandle.op_Explicit attribute.Constructor)
            match r.Parent.Kind with
            | HandleKind.TypeReference -> reader.GetString (reader.GetTypeReference(TypeReferenceHandle.op_Explicit r.Parent)).Name
            | HandleKind.TypeDefinition -> reader.GetString (reader.GetTypeDefinition(TypeDefinitionHandle.op_Explicit r.Parent)).Name
            | _ -> ""
        | _ -> ""
    with _ -> ""
let private hasAttribute (reader: MetadataReader) handles name = handles |> Seq.exists (fun h -> attrName reader h = name)
let private compilationMapping (reader: MetadataReader) (handles: CustomAttributeHandleCollection) =
    handles |> Seq.tryFind (fun h -> attrName reader h = "CompilationMappingAttribute")
    |> Option.bind (fun handle ->
        try let blob = reader.GetBlobReader(reader.GetCustomAttribute(handle).Value) in if blob.ReadUInt16() <> 1us then None else Some(blob.ReadInt32())
        with _ -> None)
let private attrArgCounts (reader: MetadataReader) (handles: CustomAttributeHandleCollection) =
    handles |> Seq.tryFind (fun h -> attrName reader h = "CompilationArgumentCountsAttribute")
    |> Option.bind (fun handle ->
        try
            let blob = reader.GetBlobReader(reader.GetCustomAttribute(handle).Value)
            if blob.ReadUInt16() <> 1us then None else Some [ for _ in 1 .. blob.ReadInt32() -> blob.ReadInt32() ]
        with _ -> None)
let private operatorDisplay (name: string) =
    if not (name.StartsWith("op_", StringComparison.Ordinal)) then name else
    let rest = name.Substring 3
    let symbols =
        [ "Greater", ">"; "Less", "<"; "Equals", "="; "Bang", "!"; "Multiply", "*"; "Plus", "+"; "Minus", "-"
          "Hat", "^"; "At", "@"; "Percent", "%"; "Amp", "&"; "Bar", "|"; "Twiddle", "~"; "Dollar", "$"
          "Colon", ":"; "Question", "?"; "Comma", ","; "Dot", "."; "Slash", "/" ]
    let builder = StringBuilder()
    let mutable index, ok = 0, true
    while index < rest.Length && ok do
        match symbols |> List.tryFind (fun (word, _) -> rest.Substring(index).StartsWith(word, StringComparison.Ordinal)) with
        | Some(word, symbol) -> builder.Append(symbol) |> ignore; index <- index + word.Length
        | None -> ok <- false
    if ok && builder.Length > 0 then "(" + builder.ToString() + ")" else name
let private sourceContainerName (ns: string) (compiledName: string) =
    let baseName, arity = splitGenericName compiledName
    let baseName = if baseName.EndsWith("Module", StringComparison.Ordinal) then baseName.Substring(0, baseName.Length - 6) else baseName
    (if ns = "" then baseName else ns + "." + baseName), arity
let private formatParam (name: string, t: TypeRef) =
    if t = Prim "unit" || (match t with Named(_, "Unit", _) -> true | _ -> false) then "unit" else
    let rendered = if isFunctionType t || isTupleLike t then "(" + formatType t + ")" else formatType t
    if name = "" || name.StartsWith("<>") then rendered else name + ": " + rendered
let private formatArguments (containerKind: ContainerKind) (parameters: (string * TypeRef) list) (counts: int list option) (returnType: TypeRef) (isValue: bool) =
    let ret = formatType returnType
    let tupleText (group: (string * TypeRef) list) =
        if group.Length = 1 then formatParam group[0] else "(" + (group |> List.map formatParam |> String.concat " * ") + ")"
    let arrowed (groups: (string * TypeRef) list list) = (groups |> List.map tupleText |> String.concat " -> ") + " -> " + ret
    match parameters with
    | [] -> if isValue then ret else "unit -> " + ret
    | [ one ] when fst one = "" || (fst one).StartsWith("<>") ->
        if (match snd one with Prim "unit" | Named(_, "Unit", _) -> true | _ -> false) then "unit -> " + ret else formatParam one + " -> " + ret
    | _ ->
        match counts with
        | Some groups when groups.Length > 1 && (groups |> List.sum) = parameters.Length ->
            let mutable rest = parameters
            let grouped = groups |> List.map (fun count -> let taken = List.take count rest in rest <- List.skip count rest; taken)
            arrowed grouped
        | Some [ count ] when count = parameters.Length && parameters.Length > 1 && (containerKind = Module || containerKind = Union) -> tupleText parameters + " -> " + ret
        | _ when containerKind = Module || containerKind = Union -> arrowed (parameters |> List.map List.singleton)
        | _ -> tupleText parameters + " -> " + ret
let private formatConstraintSuffix (constraints: string list) =
    if constraints.IsEmpty then "" else " when " + String.concat " and " constraints
/// Newer F# compilers mark a generic value, such as `Clock.now`, which older ones compile like a function that takes
/// unit. Where one is marked all are, so a member without the mark is a function.
let private marksValues =
    let known = System.Runtime.CompilerServices.ConditionalWeakTable<MetadataReader, obj>()
    let looksMarked (reader: MetadataReader) =
        reader.MethodDefinitions |> Seq.exists (fun handle ->
            let methodDef = reader.GetMethodDefinition handle
            methodDef.GetGenericParameters().Count > 0
            && compilationMapping reader (methodDef.GetCustomAttributes()) = Some 9)
    fun reader -> known.GetValue(reader, fun reader -> box (looksMarked reader)) :?> bool
let formatSignature (containerKind: ContainerKind) (displayName: string) (methodDef: MethodDefinition)
    (reader: MetadataReader) (signature: MethodSignature<TypeRef>) (parameters: (string * TypeRef) list)
    (_context: GenContext) (constraints: string list) =
    let counts = attrArgCounts reader (methodDef.GetCustomAttributes())
    let mappedValue = (compilationMapping reader (methodDef.GetCustomAttributes())).IsSome
    if parameters.IsEmpty && not mappedValue && containerKind = Module && not (marksValues reader) then None else
    let args = formatArguments containerKind parameters counts signature.ReturnType mappedValue
    Some((if containerKind = Module then $"val {displayName} : {args}" else $"member {displayName} : {args}") + formatConstraintSuffix constraints)
let private decodeMethod (reader: MetadataReader) (typeDefHandle: TypeDefinitionHandle) (methodHandle: MethodDefinitionHandle) =
    let methodDef = reader.GetMethodDefinition methodHandle
    let typeNames = genericParamsArray reader (reader.GetTypeDefinition(typeDefHandle).GetGenericParameters())
    let methodNames = genericParamsArray reader (methodDef.GetGenericParameters())
    let context = { TypeParams = typeNames; MethodParams = methodNames }
    let signature = methodDef.DecodeSignature(TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>, context)
    let names = Dictionary<int, string>()
    for handle in methodDef.GetParameters() do
        let p = reader.GetParameter handle
        if p.SequenceNumber > 0 then names[p.SequenceNumber - 1] <- reader.GetString p.Name
    let parameters = signature.ParameterTypes |> Seq.mapi (fun i t -> ((if names.ContainsKey i then names[i] else ""), t)) |> Seq.toList
    methodDef, signature, parameters, context, methodNames
let private typeDocName (reader: MetadataReader) (typeDef: TypeDefinition) =
    let ns, name = reader.GetString typeDef.Namespace, reader.GetString typeDef.Name
    if ns = "" then name else ns + "." + name
let private unionCaseEntry (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (typeDef: TypeDefinition) (nestedHandle: TypeDefinitionHandle) (fullName: string) (compiledFull: string)
    (typeContext: GenContext) (parentCompiledName: string) =
    let nested = reader.GetTypeDefinition nestedHandle
    let nestedName = reader.GetString nested.Name
    let baseName =
        match nested.BaseType.Kind with
        | HandleKind.TypeDefinition -> Some(reader.GetString (reader.GetTypeDefinition(TypeDefinitionHandle.op_Explicit nested.BaseType)).Name)
        | HandleKind.TypeReference -> Some(reader.GetString (reader.GetTypeReference(TypeReferenceHandle.op_Explicit nested.BaseType)).Name)
        | HandleKind.TypeSpecification -> match TypeProvider.decodeType reader typeContext nested.BaseType with Named(_, n, _) -> Some n | _ -> None
        | _ -> None
    if nestedName = "Tags" || nestedName.StartsWith("<", StringComparison.Ordinal) || baseName <> Some parentCompiledName then None else
    let provider = TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>
    let fields =
        [ for propertyHandle in nested.GetProperties() do
            let property = reader.GetPropertyDefinition propertyHandle
            let name = reader.GetString property.Name
            match name with
            | "Tag" -> ()
            | "Item" -> yield ("", property.DecodeSignature(provider, typeContext).ReturnType)
            | name when name.StartsWith("Is", StringComparison.Ordinal) -> ()
            | name -> yield (name, property.DecodeSignature(provider, typeContext).ReturnType) ]
    let caseSignature =
        if fields.IsEmpty then $"| {nestedName}"
        else $"| {nestedName} of " + (fields |> List.map (fun (n, t) -> if n = "" then formatType t else n + ": " + formatType t) |> String.concat " * ")
    let doc = findDoc docs 'T' (typeDocName reader typeDef + "." + nestedName) 0 |> Option.map _.Info
    Some { PackageId = package.Id; Version = package.Version; Kind = UnionCase; FullName = fullName + "." + nestedName
           ContainerFullName = fullName; CompiledContainer = compiledFull; MemberName = nestedName; DisplayName = nestedName
           Signature = Some caseSignature; Doc = doc }
let private readUnionCases (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (typeDefHandle: TypeDefinitionHandle) (fullName: string) (compiledFull: string) (typeContext: GenContext) =
    let typeDef = reader.GetTypeDefinition typeDefHandle
    let parent = reader.GetString typeDef.Name
    [ for nestedHandle in typeDef.GetNestedTypes() do
        match unionCaseEntry reader package docs typeDef nestedHandle fullName compiledFull typeContext parent with Some e -> yield e | None -> () ]
let private memberDocName (containerDocName: string) (name: string) (methodArity: int) =
    containerDocName + "." + name + (if methodArity > 0 then "``" + string methodArity else "")
let private methodEntry (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (typeDefHandle: TypeDefinitionHandle) (containerKind: ContainerKind) (fullName: string)
    (compiledFull: string) (containerDocName: string) (methodHandle: MethodDefinitionHandle) =
    let methodDef, signature, parameters, context, methodNames = decodeMethod reader typeDefHandle methodHandle
    let name = reader.GetString methodDef.Name
    let display = operatorDisplay name
    let constraints = constraintsFor reader context (methodDef.GetGenericParameters())
    let doc = findDoc docs 'M' (memberDocName containerDocName name methodNames.Length) signature.ParameterTypes.Length
    let kind = if containerKind = Module then ModuleFunction else MemberMethod
    { PackageId = package.Id; Version = package.Version; Kind = kind; FullName = fullName + "." + display
      ContainerFullName = fullName; CompiledContainer = compiledFull; MemberName = name; DisplayName = display
      Signature = formatSignature containerKind display methodDef reader signature parameters context constraints; Doc = doc |> Option.map _.Info }
let private shouldSkipMethod (reader: MetadataReader) (methodDef: MethodDefinition) (kind: ContainerKind) =
    let name = reader.GetString methodDef.Name
    let publicMethod = (methodDef.Attributes &&& MethodAttributes.MemberAccessMask) = MethodAttributes.Public
    not publicMethod || hasAttribute reader (methodDef.GetCustomAttributes()) "CompilerGeneratedAttribute"
    || name.StartsWith("<", StringComparison.Ordinal) || name = ".ctor" || name = ".cctor" || name.Contains("@")
    || name.EndsWith("$W", StringComparison.Ordinal) || name.StartsWith("get_", StringComparison.Ordinal)
    || name.StartsWith("set_", StringComparison.Ordinal) || name.StartsWith("add_", StringComparison.Ordinal)
    || name.StartsWith("remove_", StringComparison.Ordinal)
    || (kind <> Module && (name = "Equals" || name = "GetHashCode" || name = "CompareTo" || name = "ToString"))
let private readMethods (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (typeDefHandle: TypeDefinitionHandle) (kind: ContainerKind) (fullName: string) (compiledFull: string) (containerDocName: string) =
    [ for methodHandle in reader.GetTypeDefinition(typeDefHandle).GetMethods() do
        if not (shouldSkipMethod reader (reader.GetMethodDefinition methodHandle) kind) then
            yield methodEntry reader package docs typeDefHandle kind fullName compiledFull containerDocName methodHandle ]
let private propertyEntry (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (kind: ContainerKind) (fullName: string) (compiledFull: string) (containerDocName: string)
    (typeContext: GenContext) (propertyHandle: PropertyDefinitionHandle) =
    let property = reader.GetPropertyDefinition propertyHandle
    let name = reader.GetString property.Name
    let accessors = property.GetAccessors()
    let getterPublic =
        not accessors.Getter.IsNil &&
        (reader.GetMethodDefinition(accessors.Getter).Attributes &&& MethodAttributes.MemberAccessMask) = MethodAttributes.Public
    if not getterPublic || name.StartsWith("<", StringComparison.Ordinal) || name = "DebuggerDisplay" then None else
    let sigInfo = property.DecodeSignature(TypeProvider() :> ISignatureTypeProvider<TypeRef, GenContext>, typeContext)
    let display = operatorDisplay name
    let doc = findDoc docs 'P' (containerDocName + "." + name) 0
    let sigText = (if kind = Module then "val " else "member ") + display + " : " + formatType sigInfo.ReturnType
    Some { PackageId = package.Id; Version = package.Version; Kind = (if kind = Module then ModuleValue else MemberProperty)
           FullName = fullName + "." + display; ContainerFullName = fullName; CompiledContainer = compiledFull
           MemberName = name; DisplayName = display; Signature = Some sigText; Doc = doc |> Option.map _.Info }
let private readProperties (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list)
    (typeDef: TypeDefinition) (kind: ContainerKind) (fullName: string) (compiledFull: string)
    (containerDocName: string) (typeContext: GenContext) =
    [ for propertyHandle in typeDef.GetProperties() do
        match propertyEntry reader package docs kind fullName compiledFull containerDocName typeContext propertyHandle with Some e -> yield e | None -> () ]
let private classifyType (attrs: TypeAttributes) (mapping: int option) =
    match mapping with
    | Some 7 -> Module | Some 1 -> Union | Some 2 -> Record | Some 3 -> if attrs.HasFlag TypeAttributes.Interface then Interface else Object
    | _ -> if attrs.HasFlag TypeAttributes.Interface then Interface elif attrs.HasFlag TypeAttributes.Abstract && attrs.HasFlag TypeAttributes.Sealed then Module else Object
let private typeSignatureText (kind: ContainerKind) (fullName: string) (names: string[]) =
    let short = fullName.Split('.') |> Array.last
    let header = if names.Length = 0 then short else short + "<" + (names |> Array.map (fun n -> "'" + n) |> String.concat ", ") + ">"
    if kind = Module then None else Some($"type {header}")
let private addType (reader: MetadataReader) (package: PackageRef) (docs: RawDoc list) (containers: ResizeArray<Container>) (typeDefHandle: TypeDefinitionHandle) =
    let typeDef = reader.GetTypeDefinition typeDefHandle
    let ns, compiledName = reader.GetString typeDef.Namespace, reader.GetString typeDef.Name
    let publicType = (typeDef.Attributes &&& TypeAttributes.VisibilityMask) = TypeAttributes.Public
    if publicType && not (compiledName.StartsWith("<", StringComparison.Ordinal) || compiledName.Contains("@") || compiledName.Contains("DebugTypeProxy")) then
        let kind = classifyType typeDef.Attributes (compilationMapping reader (typeDef.GetCustomAttributes()))
        let fullName, _ = sourceContainerName ns compiledName
        let compiledFull = if ns = "" then compiledName else ns + "." + compiledName
        let docName = typeDocName reader typeDef
        let typeDoc = findDoc docs 'T' docName 0 |> Option.map _.Info
        let genericNames = genericParamsArray reader (typeDef.GetGenericParameters())
        let context = { TypeParams = genericNames; MethodParams = [||] }
        let cases = if kind = Union then readUnionCases reader package docs typeDefHandle fullName compiledFull context else []
        let members =
            if kind = Union then [] else
                [ yield! readMethods reader package docs typeDefHandle kind fullName compiledFull docName
                  yield! readProperties reader package docs typeDef kind fullName compiledFull docName context ]
        containers.Add { PackageId = package.Id; Version = package.Version; CompiledName = compiledFull; FullName = fullName
                         ShortName = fullName.Split('.') |> Array.last; Kind = kind; Signature = typeSignatureText kind fullName genericNames
                         Doc = typeDoc; Cases = cases; Members = members }
let loadPackage (package: PackageRef) =
    try
        let docs = match package.Xml with Some path -> loadDocs path | None -> []
        use stream = File.OpenRead package.Dll
        use pe = new PEReader(stream)
        if not pe.HasMetadata then [] else
        let reader = pe.GetMetadataReader()
        let containers = ResizeArray<Container>()
        for handle in reader.TypeDefinitions do addType reader package docs containers handle
        containers |> Seq.toList
    with _ -> []
let loadModel (source: SourceInfo) =
    let containers = source.Packages |> List.collect loadPackage
    { Containers = containers; Entries = containers |> List.collect (fun c -> c.Cases @ c.Members); Source = source }
