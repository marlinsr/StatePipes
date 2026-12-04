using Opc.Ua;
using StatePipes.Messages;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer.Model
{
    /// <summary>
    /// Classifies a property type from a service's self-description. Built-in types are recognised by name first,
    /// because the self-description also describes types such as <see cref="string"/> with properties of their own.
    /// Whether a structure can actually be declared (not recursive, not too deep) is decided by the model.
    /// </summary>
    internal static class TypeMapper
    {
        private static readonly Dictionary<string, NodeId> BuiltIns = new()
        {
            [typeof(bool).FullName!] = DataTypeIds.Boolean,
            [typeof(sbyte).FullName!] = DataTypeIds.SByte,
            [typeof(byte).FullName!] = DataTypeIds.Byte,
            [typeof(short).FullName!] = DataTypeIds.Int16,
            [typeof(ushort).FullName!] = DataTypeIds.UInt16,
            [typeof(int).FullName!] = DataTypeIds.Int32,
            [typeof(uint).FullName!] = DataTypeIds.UInt32,
            [typeof(long).FullName!] = DataTypeIds.Int64,
            [typeof(ulong).FullName!] = DataTypeIds.UInt64,
            [typeof(float).FullName!] = DataTypeIds.Float,
            [typeof(double).FullName!] = DataTypeIds.Double,
            [typeof(string).FullName!] = DataTypeIds.String,
            [typeof(char).FullName!] = DataTypeIds.String,
            [typeof(Guid).FullName!] = DataTypeIds.Guid,
            [typeof(DateTime).FullName!] = DataTypeIds.DateTime,
            [typeof(DateTimeOffset).FullName!] = DataTypeIds.DateTime,
            [typeof(TimeSpan).FullName!] = DataTypeIds.Duration,
            [typeof(decimal).FullName!] = DataTypeIds.Double,
        };

        private static readonly HashSet<string> Collections =
        [
            "System.Collections.Generic.List`1",
            "System.Collections.Generic.IReadOnlyList`1",
            "System.Collections.Generic.IEnumerable`1",
            "System.Collections.Generic.HashSet`1",
        ];

        public static bool IsBuiltIn(string clrFullName) => BuiltIns.ContainsKey(clrFullName);

        /// <summary>Maps one property type, consulting the repo of the message it belongs to.</summary>
        public static MappedType Map(string clrFullName, IReadOnlyDictionary<string, TypeDescription> typeRepo)
        {
            if (BuiltIns.TryGetValue(clrFullName, out var builtIn)) return MappedType.BuiltIn(builtIn, clrFullName);
            if (!typeRepo.TryGetValue(clrFullName, out var description))
            {
                Log?.LogVerbose($"{clrFullName} is not described; it is served as a JSON string");
                return MappedType.Json(clrFullName);
            }
            if (description.IsEnum()) return new MappedType(MappedKind.Enumeration, null, clrFullName, clrFullName, false);
            if (description.IsArray())
                return description.ArrayRank == 1 ? ElementArray(description.ArrayFullName, clrFullName, typeRepo) : MappedType.Json(clrFullName);
            if (description.IsGeneric())
            {
                if (Collections.Contains(description.GenericNames!.FullName) && description.GenericArgumentsNames.Length == 1)
                    return ElementArray(description.GenericArgumentsNames[0].FullName, clrFullName, typeRepo);
                return MappedType.Json(clrFullName);
            }
            if (description.Properties.Count > 0) return new MappedType(MappedKind.Structure, null, clrFullName, clrFullName, false);
            return MappedType.Json(clrFullName);
        }

        private static MappedType ElementArray(string elementFullName, string clrFullName, IReadOnlyDictionary<string, TypeDescription> typeRepo)
        {
            var element = Map(elementFullName, typeRepo);
            // A collection of collections, or of something only JSON can carry, has no one-dimensional OPC UA form.
            return element.IsArray || element.Kind == MappedKind.JsonString ? MappedType.Json(clrFullName) : element.AsArray();
        }
    }
}
