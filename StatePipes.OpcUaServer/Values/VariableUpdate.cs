using Opc.Ua;
using StatePipes.OpcUaServer.Model;

namespace StatePipes.OpcUaServer.Values
{
    /// <summary>A new value for the variable at <paramref name="Path"/>; <see cref="Variant.Null"/> for a null value.</summary>
    internal sealed record VariableUpdate(string Path, Variant Value);

    internal static class MappedTypeExtensions
    {
        /// <summary>How a value of the type is encoded: Duration and decimals as Double, enums as Int32, structures as ExtensionObjects.</summary>
        public static BuiltInType EncodedAs(this MappedType type) => type.Kind switch
        {
            MappedKind.Enumeration => BuiltInType.Int32,
            MappedKind.Structure => BuiltInType.ExtensionObject,
            MappedKind.JsonString => BuiltInType.String,
            _ => type.BuiltInDataTypeId == DataTypeIds.Duration ? BuiltInType.Double : TypeInfo.GetBuiltInType(type.BuiltInDataTypeId!.Value),
        };
    }
}
