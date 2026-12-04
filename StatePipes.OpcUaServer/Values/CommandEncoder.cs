using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;
using System.Text;

namespace StatePipes.OpcUaServer.Values
{
    /// <summary>
    /// Turns a method call's input arguments into the JSON body of the command it stands for. Each argument must have
    /// exactly its field's encoded type (Double for a Duration or decimal, Int32 for an enum, an ExtensionObject of
    /// the declared structure's binary encoding); null is accepted only where the service can take null.
    /// </summary>
    internal sealed class CommandEncoder(AddressSpaceModel model, StructureCodec codec)
    {
        /// <summary>Good with the command's UTF-8 JSON body; Bad_InvalidArgument when any argument does not fit its field.</summary>
        public StatusCode TryEncode(string commandTypeFullName, IList<Variant> inputArguments, out byte[] body)
        {
            body = [];
            if (!model.CommandArguments.TryGetValue(commandTypeFullName, out var fields)) return StatusCodes.BadMethodInvalid;
            if (inputArguments.Count != fields.Count) return StatusCodes.BadInvalidArgument;
            JObject command = [];
            for (var i = 0; i < fields.Count; i++)
            {
                if (!TryArgument(inputArguments[i], fields[i], out var value)) return StatusCodes.BadInvalidArgument;
                command[fields[i].Name] = value;
            }
            body = Encoding.UTF8.GetBytes(command.ToString(Formatting.None));
            return StatusCodes.Good;
        }

        private bool TryArgument(Variant argument, FieldModel field, out JToken value)
        {
            value = JValue.CreateNull();
            var type = field.Type;
            if (argument.IsNull) return field.IsNullable || AcceptsNull(type);
            var encodedAs = type.EncodedAs();
            if (argument.TypeInfo.BuiltInType != encodedAs) return false;
            if (argument.TypeInfo.ValueRank != (type.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar)) return false;
            JToken opcValue;
            if (type.Kind == MappedKind.Structure)
            {
                var layout = codec.Layout(type.DeclaredTypeFullName!);
                if (!HasEncoding(argument.AsBoxedObject(Variant.BoxingBehavior.Legacy), layout.BinaryEncodingId!.Value, type.IsArray)) return false;
                opcValue = StructureDecoder.ToJToken(argument, layout, type.IsArray);
            }
            else opcValue = OpcUaValueMapper.ToJToken(argument, OpcUaValueMapper.MapToClrType(encodedAs, type.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar));
            if (opcValue.Type == JTokenType.Null) return false; // the value did not decode as its field's type
            try
            {
                value = ValueShaper.FromOpcShape(opcValue, type, model);
                return true;
            }
            catch (JsonReaderException)
            {
                return false;
            }
        }

        /// <summary>Strings, JSON strings, structures (records and classes) and arrays can be null; other value types cannot.</summary>
        private static bool AcceptsNull(MappedType type) => type.IsArray || type.Kind is MappedKind.Structure or MappedKind.JsonString
            || (type.Kind == MappedKind.BuiltIn && type.EncodedAs() == BuiltInType.String);

        private static bool HasEncoding(object? boxed, NodeId encodingId, bool isArray)
        {
            if (!isArray) return boxed is ExtensionObject extension && Matches(extension, encodingId);
            return boxed is Array array && array.Cast<object?>().All(e => e is ExtensionObject extension && Matches(extension, encodingId));
        }

        private static bool Matches(ExtensionObject extension, NodeId encodingId) =>
            extension.TypeId.IdType == encodingId.IdType && extension.TypeId.NamespaceIndex == encodingId.NamespaceIndex
            && extension.TypeId.IdentifierAsString == encodingId.IdentifierAsString;
    }
}
