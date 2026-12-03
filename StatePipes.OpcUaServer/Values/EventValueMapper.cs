using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;
using System.Text;

namespace StatePipes.OpcUaServer.Values
{
    /// <summary>
    /// Turns one event's JSON into the new values of its variables. A structure-typed field yields both the whole
    /// structure (an ExtensionObject of its declared type) and each of its members, so a client can read either.
    /// Properties the model does not know are ignored and missing ones are null: a redeployed service's events keep
    /// updating the fields both versions share until the model is rediscovered.
    /// </summary>
    internal sealed class EventValueMapper(AddressSpaceModel model, StructureCodec codec)
    {
        /// <summary>False when the body is not a JSON object of a known event type, or a value does not fit its field.</summary>
        public bool TryMap(string eventTypeFullName, byte[] body, DateTime receivedUtc, ulong receivedCount, out IReadOnlyList<VariableUpdate> updates)
        {
            updates = [];
            if (!model.EventFields.TryGetValue(eventTypeFullName, out var fields)) return false;
            var text = Encoding.UTF8.GetString(body);
            if (Parse(text) is not JObject message) return false;
            var path = $"{AddressSpaceModel.EventsPath}.{eventTypeFullName}";
            List<VariableUpdate> result = [];
            if (!AddFields(result, path, fields, message)) return false;
            result.Add(Scalar($"{path}.{AddressSpaceModel.LastReceivedName}", new JValue(receivedUtc), BuiltInType.DateTime));
            result.Add(Scalar($"{path}.{AddressSpaceModel.ReceivedCountName}", new JValue(receivedCount), BuiltInType.UInt64));
            result.Add(Scalar($"{path}.{AddressSpaceModel.RawName}", new JValue(text), BuiltInType.String));
            updates = result;
            return true;
        }

        /// <summary>Dates stay strings, so an offset is converted by the shaper rather than lost to local time.</summary>
        private static JToken? Parse(string text)
        {
            try
            {
                using JsonTextReader reader = new(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(reader);
                return reader.Read() ? null : token;
            }
            catch (JsonException) { return null; }
        }

        private bool AddFields(List<VariableUpdate> result, string parentPath, IEnumerable<FieldModel> fields, JObject? values)
        {
            foreach (var field in fields)
            {
                var path = $"{parentPath}.{field.Name}";
                var value = values?[field.Name];
                var isNull = value == null || value.Type == JTokenType.Null;
                if (isNull) result.Add(new VariableUpdate(path, Variant.Null));
                else
                {
                    var status = Encode(ValueShaper.ToOpcShape(value, field.Type, model), field.Type, out var variant);
                    if (StatusCode.IsBad(status)) return false;
                    result.Add(new VariableUpdate(path, variant));
                }
                if (field.Type.Kind == MappedKind.Structure && !field.Type.IsArray
                    && !AddFields(result, path, model.StructuresByName[field.Type.DeclaredTypeFullName!].Fields, isNull ? null : value as JObject))
                    return false;
            }
            return true;
        }

        private StatusCode Encode(JToken shaped, MappedType type, out Variant variant) => type.Kind == MappedKind.Structure
            ? StructureEncoder.TryEncode(shaped, codec.Layout(type.DeclaredTypeFullName!), type.IsArray, out variant)
            : OpcUaValueEncoder.TryEncode(shaped, type.EncodedAs(), type.IsArray, out variant);

        private static VariableUpdate Scalar(string path, JToken value, BuiltInType builtInType)
        {
            OpcUaValueEncoder.TryEncode(value, builtInType, false, out var variant);
            return new VariableUpdate(path, variant);
        }
    }
}
