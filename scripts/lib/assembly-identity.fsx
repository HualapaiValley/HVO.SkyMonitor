// Prints one JSON object for a managed assembly: {"mvid","configuration",
// "informationalVersion"}. Reads metadata only; the assembly is never loaded. A
// missing or null attribute is an empty string. Duplicates are ambiguous.
// Pass -- before a path beginning with '-' or '@' to stop FSI option processing.
//
// Used by assemble:cameraagent-final-head-535 for testAssemblies[]. It is a script
// rather than a project so the identity of the reader is the hash of this file and
// nothing else, and so a Release build of the solution is not a prerequisite of
// reading a Release assembly's identity.
open System
open System.Collections.Generic
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text
open System.Text.Json

let configuration = nameof Reflection.AssemblyConfigurationAttribute
let informational = nameof Reflection.AssemblyInformationalVersionAttribute
let utf8 = UTF8Encoding(false, true)
let invalid message = raise (BadImageFormatException(message))

let readValue (md: MetadataReader) name (ctorName: StringHandle) (ctorSignature: BlobHandle) (valueHandle: BlobHandle) =
    // Both framework attributes have just one constructor: instance void .ctor(string).
    let mutable signature = md.GetBlobReader(ctorSignature)
    if not (md.StringComparer.Equals(ctorName, ".ctor"))
       || signature.ReadSignatureHeader().RawValue <> byte SignatureAttributes.Instance
       || signature.ReadCompressedInteger() <> 1
       || signature.ReadSignatureTypeCode() <> SignatureTypeCode.Void
       || signature.ReadSignatureTypeCode() <> SignatureTypeCode.String
       || signature.RemainingBytes <> 0 then
        invalid $"Invalid {name} constructor."

    let mutable blob = md.GetBlobReader(valueHandle)
    if blob.ReadUInt16() <> 1us then invalid $"Invalid {name} prolog."
    // SerString is either a byte count followed by UTF-8, or the null marker 0xff.
    // ReadSerializedString silently replaces invalid UTF-8 with a different value.
    let mutable length = 0
    let value =
        if blob.TryReadCompressedInteger(&length) then
            if length > blob.RemainingBytes then invalid $"Truncated {name} string."
            utf8.GetString(blob.ReadBytes(length))
        elif blob.ReadByte() = 0xffuy then ""
        else invalid $"Invalid {name} string length."
    // Neither type has writable named arguments. The blob ends at their zero count.
    if blob.ReadUInt16() <> 0us || blob.RemainingBytes <> 0 then invalid $"Invalid {name} named arguments."
    value

let readIdentity path =
    use stream = File.OpenRead(path)
    use pe = new PEReader(stream)
    if not pe.HasMetadata then invalid "PE image has no managed metadata."
    let md = pe.GetMetadataReader()
    if not md.IsAssembly then invalid "Managed metadata has no assembly manifest."
    let mvid = md.GetGuid(md.GetModuleDefinition().Mvid)
    if mvid = Guid.Empty then invalid "Assembly manifest has no MVID."
    let values = Dictionary<string, string>()
    let addAttribute (declaringNamespace: StringHandle) (declaringName: StringHandle) ctorName ctorSignature valueHandle =
        if md.StringComparer.Equals(declaringNamespace, "System.Reflection") then
            let name = md.GetString(declaringName)
            if name = configuration || name = informational then
                let value = readValue md name ctorName ctorSignature valueHandle
                if not (values.TryAdd(name, value)) then invalid $"Duplicate {name}."

    for handle in md.GetAssemblyDefinition().GetCustomAttributes() do
        let attribute = md.GetCustomAttribute(handle)
        match attribute.Constructor.Kind with
        | HandleKind.MemberReference ->
            let ctor = md.GetMemberReference(MemberReferenceHandle.op_Explicit attribute.Constructor)
            if ctor.Parent.Kind = HandleKind.TypeReference then
                let declaringType = md.GetTypeReference(TypeReferenceHandle.op_Explicit ctor.Parent)
                if declaringType.ResolutionScope.Kind = HandleKind.AssemblyReference then
                    addAttribute declaringType.Namespace declaringType.Name ctor.Name ctor.Signature attribute.Value
        | HandleKind.MethodDefinition ->
            let ctor = md.GetMethodDefinition(MethodDefinitionHandle.op_Explicit attribute.Constructor)
            let declaringType = md.GetTypeDefinition(ctor.GetDeclaringType())
            if not declaringType.IsNested then
                addAttribute declaringType.Namespace declaringType.Name ctor.Name ctor.Signature attribute.Value
        | _ -> ()
    dict [ "mvid", mvid.ToString("D")
           "configuration", values.GetValueOrDefault(configuration, "")
           "informationalVersion", values.GetValueOrDefault(informational, "") ]

match fsi.CommandLineArgs with
| [| _; path |] when path <> "" ->
    try
        printfn "%s" (JsonSerializer.Serialize(readIdentity path))
    with ex ->
        eprintfn "assembly-identity: %s: %s" path ex.Message
        exit 1
| _ ->
    eprintfn "Usage: dotnet fsi --quiet --exec assembly-identity.fsx [--] <assembly-path>"
    exit 2
