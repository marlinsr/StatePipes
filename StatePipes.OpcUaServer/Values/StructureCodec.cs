using Opc.Ua;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;

namespace StatePipes.OpcUaServer.Values
{
    /// <summary>
    /// The binary layouts of the declared structures, so the shared <see cref="StructureEncoder"/> and
    /// <see cref="StructureDecoder"/> can turn their values into ExtensionObjects and back. Built once the server's
    /// namespace index is known, because the encoding ids carry it.
    /// </summary>
    internal sealed class StructureCodec
    {
        private readonly Dictionary<string, StructureLayout> _layouts;

        private StructureCodec(Dictionary<string, StructureLayout> layouts) => _layouts = layouts;

        public static NodeId DataTypeId(string fullName, ushort namespaceIndex) => new($"DataTypes.{fullName}", namespaceIndex);
        public static NodeId BinaryEncodingId(string fullName, ushort namespaceIndex) => new($"DataTypes.{fullName}.Binary", namespaceIndex);

        /// <summary>Layouts for every declared structure; binary encoding ids are ns=<paramref name="namespaceIndex"/>;s=DataTypes.&lt;FullName&gt;.Binary.</summary>
        public static StructureCodec Build(AddressSpaceModel model, ushort namespaceIndex)
        {
            Dictionary<string, StructureLayout> layouts = [];
            foreach (var structure in model.Structures) // dependencies come first, so nested layouts already exist
            {
                var name = structure.BrowseName;
                var @namespace = structure.FullName.Length > name.Length ? structure.FullName[..^(name.Length + 1)] : string.Empty;
                StructureLayout layout = new(DataTypeId(structure.FullName, namespaceIndex), @namespace, name, BinaryEncodingId(structure.FullName, namespaceIndex));
                foreach (var field in structure.Fields)
                {
                    var nested = field.Type.Kind == MappedKind.Structure ? layouts[field.Type.DeclaredTypeFullName!] : null;
                    var encodedAs = field.Type.EncodedAs();
                    layout.AddField(new StructureFieldLayout(field.Name, encodedAs,
                        nested == null ? OpcUaValueMapper.MapToClrType(encodedAs, ValueRanks.Scalar) : null, nested, field.Type.IsArray));
                }
                layouts[structure.FullName] = layout;
            }
            return new StructureCodec(layouts);
        }

        public StructureLayout Layout(string structureFullName) => _layouts[structureFullName];
    }
}
