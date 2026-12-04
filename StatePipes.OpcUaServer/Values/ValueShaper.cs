using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StatePipes.OpcUaServer.Model;
using System.Globalization;

namespace StatePipes.OpcUaServer.Values
{
    /// <summary>
    /// Converts between the JSON a StatePipes service writes and the JSON the shared OPC UA encoders read. They differ
    /// for TimeSpan ("00:00:01.5" against milliseconds), DateTime and DateTimeOffset (any offset against UTC), enums
    /// (names, as the framework's StringEnumConverter writes them, against values) and JSON-string fields (a token
    /// against its text). A structure is rebuilt with exactly its declared fields: a property the model does not know
    /// is dropped, and a missing or null member that OPC UA cannot leave null gets its type's default.
    /// </summary>
    internal static class ValueShaper
    {
        private static readonly string TimeSpanName = typeof(TimeSpan).FullName!;
        private static readonly string DateTimeName = typeof(DateTime).FullName!;
        private static readonly string DateTimeOffsetName = typeof(DateTimeOffset).FullName!;

        /// <summary>Service JSON to OPC-shaped JSON. A value that cannot be shaped is returned as it is, for the encoder to refuse.</summary>
        public static JToken ToOpcShape(JToken? serviceValue, MappedType type, AddressSpaceModel model)
        {
            if (serviceValue == null || serviceValue.Type == JTokenType.Null) return JValue.CreateNull();
            if (type.Kind == MappedKind.JsonString) return new JValue(serviceValue.ToString(Formatting.None));
            if (type.IsArray)
            {
                if (serviceValue is not JArray array) return serviceValue;
                var element = type with { IsArray = false };
                return new JArray(array.Select(e => ToOpcShape(e, element, model)));
            }
            return type.Kind switch
            {
                MappedKind.Enumeration => EnumValue(serviceValue, model.EnumerationsByName[type.DeclaredTypeFullName!]),
                MappedKind.Structure => serviceValue is JObject structure ? Structure(structure, model.StructuresByName[type.DeclaredTypeFullName!], model) : serviceValue,
                _ => BuiltIn(serviceValue, type),
            };
        }

        /// <summary>
        /// OPC-shaped JSON (as the shared decoders produce it from method arguments) to the JSON a StatePipes service
        /// reads. Enums stay integers, which the framework's StringEnumConverter accepts. Throws
        /// <see cref="JsonReaderException"/> when a JSON-string argument does not hold JSON.
        /// </summary>
        public static JToken FromOpcShape(JToken? opcValue, MappedType type, AddressSpaceModel model)
        {
            if (opcValue == null || opcValue.Type == JTokenType.Null) return JValue.CreateNull();
            if (type.Kind == MappedKind.JsonString) return opcValue.Type == JTokenType.String ? JToken.Parse((string)opcValue!) : opcValue;
            if (type.IsArray)
            {
                if (opcValue is not JArray array) return opcValue;
                var element = type with { IsArray = false };
                return new JArray(array.Select(e => FromOpcShape(e, element, model)));
            }
            if (type.Kind == MappedKind.Structure)
            {
                if (opcValue is not JObject value) return opcValue;
                JObject shaped = [];
                foreach (var field in model.StructuresByName[type.DeclaredTypeFullName!].Fields)
                    if (value.TryGetValue(field.Name, out var member)) shaped[field.Name] = FromOpcShape(member, field.Type, model);
                return shaped;
            }
            if (type.Kind == MappedKind.Enumeration) return opcValue;
            if (type.ClrFullName == TimeSpanName && opcValue.Type is JTokenType.Float or JTokenType.Integer)
                return new JValue(TimeSpan.FromMilliseconds((double)opcValue).ToString("c", CultureInfo.InvariantCulture));
            if ((type.ClrFullName == DateTimeName || type.ClrFullName == DateTimeOffsetName) && opcValue.Type == JTokenType.Date)
            {
                var at = (DateTime)opcValue;
                return new JValue((at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture));
            }
            return opcValue;
        }

        private static JToken EnumValue(JToken value, DeclaredEnumeration enumeration)
        {
            if (value.Type != JTokenType.String) return value;
            var name = (string)value!;
            var match = enumeration.Values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            return match == null ? value : new JValue(match.Value);
        }

        private static JObject Structure(JObject value, DeclaredStructure structure, AddressSpaceModel model)
        {
            JObject shaped = [];
            foreach (var field in structure.Fields)
            {
                var member = ToOpcShape(value[field.Name], field.Type, model);
                shaped[field.Name] = member.Type == JTokenType.Null ? Default(field.Type, model) : member;
            }
            return shaped;
        }

        /// <summary>What a structure member that is missing or null is encoded as: null where OPC UA allows it, else the type's default.</summary>
        private static JToken Default(MappedType type, AddressSpaceModel model)
        {
            if (type.IsArray || type.Kind == MappedKind.JsonString) return JValue.CreateNull();
            if (type.Kind == MappedKind.Enumeration) return new JValue(0);
            if (type.Kind == MappedKind.Structure) return Structure([], model.StructuresByName[type.DeclaredTypeFullName!], model);
            return type.EncodedAs() switch
            {
                Opc.Ua.BuiltInType.String => JValue.CreateNull(),
                Opc.Ua.BuiltInType.Boolean => new JValue(false),
                Opc.Ua.BuiltInType.DateTime => new JValue(DateTime.MinValue.ToUniversalTime()),
                Opc.Ua.BuiltInType.Guid => new JValue(Guid.Empty.ToString()),
                _ => new JValue(0),
            };
        }

        private static JToken BuiltIn(JToken value, MappedType type)
        {
            if (value.Type != JTokenType.String) return value;
            var text = (string)value!;
            if (type.ClrFullName == TimeSpanName && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span)) return new JValue(span.TotalMilliseconds);
            if ((type.ClrFullName == DateTimeName || type.ClrFullName == DateTimeOffsetName)
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                return new JValue(at.UtcDateTime);
            return value;
        }
    }
}
