#:property PublishAot=false
#:property NuGetAudit=false
#:property RestoreSources=.
#:property UseSharedCompilation=false

using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

// Input is one JSON document per line. Only the reviewed reader runs, never code from a module.
try
{
    foreach (string line in ReadLines())
    {
        var item = JsonSerializer.Deserialize<Input>(line)!;
        string? version = null, error = null;
        try { version = ModuleVersion.Read(Convert.FromBase64String(item.Image)); }
        catch (Exception e)
        { error = "Unrecognized module version metadata (" + e.GetType().Name + ")."; }
        Console.WriteLine("MODULE_VERSION " + JsonSerializer.Serialize(new { item.Id, Version = version, Error = error }));
    }
    return 0;
}
catch (Exception error)
{
    try { Console.Error.WriteLine("MODULE_VERSION_READER_FAILED " + error.GetType().Name); }
    catch (Exception) { /* Reporting a failure is best effort when stderr is unavailable. */ }
    return 1;
}

static IEnumerable<string> ReadLines()
{
    // PowerShell can send a UTF-8 preamble even when the native process has an OEM console code page.
    using var input = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
    // Windows PowerShell and its native pipe can each add a preamble to the same JSON record.
    while (input.ReadLine() is { } line) yield return line.TrimStart('\uFEFF');
}

record Input(string Id, string Image);

// Recognizes a directly returned ModuleInfo initializer or one stored in a read-only auto-property.
// Other getter/constructor shapes and nonliteral values are reported as unrecognized.
static class ModuleVersion
{
    private static readonly Dictionary<ushort, OpCode> opcodes = typeof(OpCodes).GetFields()
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(op => unchecked((ushort)op.Value));

    private static bool Contract(MetadataReader metadata, EntityHandle handle, string name)
    {
        if (handle.Kind != HandleKind.TypeReference) return false;
        var type = metadata.GetTypeReference((TypeReferenceHandle)handle);
        return metadata.StringComparer.Equals(type.Namespace, "DesktopAICompanion.Modules")
            && metadata.StringComparer.Equals(type.Name, name)
            && type.ResolutionScope.Kind == HandleKind.AssemblyReference
            && metadata.StringComparer.Equals(metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name,
                                              "DesktopAICompanion.Contracts");
    }

    private static string? InfoMethod(MetadataReader metadata, int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference) return null;
        var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
        return Contract(metadata, member.Parent, "ModuleInfo") ? metadata.GetString(member.Name) : null;
    }

    private static List<(OpCode Op, int Operand)> Instructions(PEReader pe, MetadataReader metadata, MethodDefinitionHandle method)
    {
        var body = pe.GetMethodBody(metadata.GetMethodDefinition(method).RelativeVirtualAddress).GetILReader();
        var instructions = new List<(OpCode, int)>();
        while (body.RemainingBytes > 0)
        {
            ushort value = body.ReadByte();
            if (value == 0xfe) value = (ushort)(0xfe00 | body.ReadByte());
            if (!opcodes.TryGetValue(value, out var op)) throw new BadImageFormatException();
            int operand = 0;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar:
                    body.ReadByte(); break;
                case OperandType.InlineVar: body.ReadUInt16(); break;
                case OperandType.InlineI8: case OperandType.InlineR: body.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    int count = body.ReadInt32();
                    if (count < 0 || count > body.RemainingBytes / 4) throw new BadImageFormatException();
                    body.Offset += count * 4; break;
                default: operand = body.ReadInt32(); break;
            }
            if (op != OpCodes.Nop) instructions.Add((op, operand));
        }
        return instructions;
    }

    public static string Read(byte[] image)
    {
        using var input = new MemoryStream(image, writable: false);
        using var pe = new PEReader(input);
        var metadata = pe.GetMetadataReader();
        var modules = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Where(t =>
            t.GetInterfaceImplementations().Any(i => Contract(metadata, metadata.GetInterfaceImplementation(i).Interface, "IModule"))).ToArray();
        if (modules.Length != 1) throw new InvalidDataException("Expected one IModule.");
        var type = modules[0];
        var properties = type.GetProperties().Select(metadata.GetPropertyDefinition)
            .Where(p => metadata.StringComparer.Equals(p.Name, "Info")).ToArray();
        if (properties.Length != 1) throw new InvalidDataException("Expected one Info property.");
        var getter = properties[0].GetAccessors().Getter;
        var il = Instructions(pe, metadata, getter);
        var versions = new List<string>();
        if (il.Count == 3 && il[0].Op == OpCodes.Ldarg_0 && il[1].Op == OpCodes.Ldfld && il[2].Op == OpCodes.Ret)
        {
            // The backing field must retain the object assigned by each recognized constructor.
            var fieldHandle = MetadataTokens.EntityHandle(il[1].Operand);
            if (fieldHandle.Kind != HandleKind.FieldDefinition) throw new InvalidDataException("Unsupported Info field.");
            var backing = metadata.GetFieldDefinition((FieldDefinitionHandle)fieldHandle);
            if (!metadata.StringComparer.Equals(backing.Name, "<Info>k__BackingField") ||
                (backing.Attributes & System.Reflection.FieldAttributes.InitOnly) == 0)
                throw new InvalidDataException("Expected the read-only Info backing field.");
            foreach (var method in type.GetMethods())
            {
                if (!metadata.StringComparer.Equals(metadata.GetMethodDefinition(method).Name, ".ctor")) continue;
                var body = Instructions(pe, metadata, method);
                var stores = Enumerable.Range(0, body.Count)
                    .Where(i => body[i].Op == OpCodes.Stfld && body[i].Operand == il[1].Operand).ToArray();
                if (stores.Length != 1 || body.Take(stores[0]).Any(instruction =>
                    instruction.Op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw))
                    throw new InvalidDataException("Expected one unconditional Info initializer per constructor.");
                versions.Add(InitializerVersion(metadata, body, stores[0], field: true));
            }
        }
        else
        {
            if (il.Count == 0 || il[^1].Op != OpCodes.Ret) throw new InvalidDataException("Unsupported Info getter.");
            versions.Add(InitializerVersion(metadata, il, il.Count - 1, field: false));
        }
        if (versions.Distinct(StringComparer.Ordinal).Count() != 1)
            throw new InvalidDataException("Expected one unambiguous literal Info.Version.");

        // Each recognized initializer above contains exactly one Version setter. Any additional
        // setter in this DLL, including a helper's or one on an unrelated ModuleInfo, is unsupported.
        if (CountVersionWrites(pe, metadata) != versions.Count)
            throw new InvalidDataException("ModuleInfo.Version is written outside the recognized Info initializer.");
        return versions[0];
    }

    private static int CountVersionWrites(PEReader pe, MetadataReader metadata)
    {
        int writes = 0;
        foreach (var method in metadata.MethodDefinitions)
        {
            if (metadata.GetMethodDefinition(method).RelativeVirtualAddress == 0) continue;
            foreach (var instruction in Instructions(pe, metadata, method))
            {
                if ((instruction.Op == OpCodes.Call || instruction.Op == OpCodes.Callvirt) &&
                    InfoMethod(metadata, instruction.Operand) == "set_Version")
                    writes++;
            }
        }
        return writes;
    }

    // Walk back from the value returned or stored. Each initializer assignment duplicates that
    // same object, loads its literal, and calls its property setter. Reject other value flows.
    private static string InitializerVersion(MetadataReader metadata, List<(OpCode Op, int Operand)> body, int end, bool field)
    {
        int i = end - 1;
        string? version = null;
        while (i >= 2 && (body[i].Op == OpCodes.Call || body[i].Op == OpCodes.Callvirt))
        {
            string? setter = InfoMethod(metadata, body[i].Operand);
            var (value, token) = body[i - 1];
            if (setter == null || !setter.StartsWith("set_", StringComparison.Ordinal) ||
                body[i - 2].Op != OpCodes.Dup ||
                (value != OpCodes.Ldstr && value != OpCodes.Ldnull && !value.Name!.StartsWith("ldc.", StringComparison.Ordinal)))
                throw new InvalidDataException("Unsupported ModuleInfo initializer.");
            if (setter == "set_Version")
            {
                if (version != null || value != OpCodes.Ldstr) throw new InvalidDataException("Expected one literal version.");
                version = metadata.GetUserString(MetadataTokens.UserStringHandle(token & 0xffffff));
            }
            i -= 3;
        }
        if (i < 0 || body[i].Op != OpCodes.Newobj || InfoMethod(metadata, body[i].Operand) != ".ctor" ||
            (field ? i < 1 || body[i - 1].Op != OpCodes.Ldarg_0 : i != 0) || version == null)
            throw new InvalidDataException("Expected a ModuleInfo literal returned by Info or assigned to its backing field.");
        return version;
    }
}
