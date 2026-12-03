using Opc.Ua;
using StatePipes.Messages;

namespace StatePipes.OpcUaServer.Model
{
    internal enum MappedKind { BuiltIn, Enumeration, Structure, JsonString }

    /// <summary>
    /// How one .NET type appears in OPC UA. <paramref name="BuiltInDataTypeId"/> is set for built-in types and for
    /// JSON strings (<see cref="DataTypeIds.String"/>); <paramref name="DeclaredTypeFullName"/> names the declared
    /// Enumeration or Structure. <paramref name="ClrFullName"/> is the element type when <paramref name="IsArray"/>.
    /// </summary>
    internal sealed record MappedType(MappedKind Kind, NodeId? BuiltInDataTypeId, string? DeclaredTypeFullName, string ClrFullName, bool IsArray)
    {
        public static MappedType BuiltIn(NodeId dataTypeId, string clrFullName, bool isArray = false) => new(MappedKind.BuiltIn, dataTypeId, null, clrFullName, isArray);
        public static MappedType Json(string clrFullName) => new(MappedKind.JsonString, DataTypeIds.String, null, clrFullName, false);
        public MappedType AsArray() => this with { IsArray = true };
        /// <summary>A text form for comparing two models.</summary>
        public string Signature => $"{Kind}:{BuiltInDataTypeId}:{DeclaredTypeFullName}:{ClrFullName}:{IsArray}";
    }

    /// <summary>One property of a message or a value object.</summary>
    internal sealed record FieldModel(string Name, MappedType Type, bool IsNullable)
    {
        public string Signature => $"{Name}={Type.Signature}?{IsNullable}";
    }

    internal sealed record DeclaredStructure(string FullName, string BrowseName, IReadOnlyList<FieldModel> Fields)
    {
        public string Signature => string.Join(";", Fields.Select(f => f.Signature));
    }

    internal sealed record DeclaredEnumeration(string FullName, string BrowseName, IReadOnlyList<StatePipes.Messages.EnumValue> Values)
    {
        public string Signature => string.Join(";", Values.Select(v => $"{v.Name}={v.Value}"));
    }
}
