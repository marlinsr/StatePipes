using Opc.Ua;
using StatePipes.Messages;
using System.Text.RegularExpressions;

namespace StatePipes.OpcUaServer.Model
{
    /// <summary>
    /// What the server exposes for one service, built from its self-description: the Enumeration and Structure
    /// DataTypes to declare, and the event and command nodes. Pure data: it knows nothing of the OPC UA SDK beyond
    /// built-in DataType ids, so it can be built, compared and tested on its own.
    ///
    /// <para>Paths are built from type full names and field names only, so the same service always gives the same
    /// NodeIds. Each value-object type is declared once, as a Structure, and used wherever it appears; a type whose
    /// expansion is recursive or deeper than <see cref="MaxNestingDepth"/> is never declared, and every field of
    /// that type is a JSON string instead.</para>
    /// </summary>
    internal sealed class AddressSpaceModel
    {
        public const string EventsPath = "Events";
        public const string CommandsPath = "Commands";
        public const int MaxNestingDepth = 8;
        public const string LastReceivedName = "LastReceived";
        public const string ReceivedCountName = "ReceivedCount";
        public const string RawName = "Raw";
        /// <summary>Every type in this namespace is a framework message, never shown under Events/ or Commands/.</summary>
        public const string FrameworkNamespace = "StatePipes.Messages";

        private AddressSpaceModel(IReadOnlyList<DeclaredEnumeration> enumerations, IReadOnlyList<DeclaredStructure> structures, IReadOnlyList<NodeSpec> nodes,
            IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> eventFields, IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> commandArguments)
        {
            Enumerations = enumerations;
            Structures = structures;
            Nodes = nodes;
            EventFields = eventFields;
            CommandArguments = commandArguments;
            StructuresByName = structures.ToDictionary(s => s.FullName);
            EnumerationsByName = enumerations.ToDictionary(e => e.FullName);
        }

        public IReadOnlyList<DeclaredEnumeration> Enumerations { get; }
        /// <summary>Each structure comes after every structure its fields contain.</summary>
        public IReadOnlyList<DeclaredStructure> Structures { get; }
        /// <summary>Parents before children.</summary>
        public IReadOnlyList<NodeSpec> Nodes { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> EventFields { get; }
        public IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> CommandArguments { get; }
        public IReadOnlyDictionary<string, DeclaredStructure> StructuresByName { get; }
        public IReadOnlyDictionary<string, DeclaredEnumeration> EnumerationsByName { get; }

        public static AddressSpaceModel Empty { get; } = new([], [], [], new Dictionary<string, IReadOnlyList<FieldModel>>(), new Dictionary<string, IReadOnlyList<FieldModel>>());

        public static bool IsFrameworkType(TypeDescription description) => description.Namespace == FrameworkNamespace;

        public static AddressSpaceModel Build(TypeSerializationList description, Regex? commandFilter, bool readOnly)
        {
            Dictionary<string, TypeDescription> repo = [];
            foreach (var serialization in description.TypeSerializations)
                foreach (var (name, typeDescription) in serialization.TypeRepo) repo.TryAdd(name, typeDescription);
            var tops = description.TypeSerializations
                .Select(s => repo.TryGetValue(s.FullName, out var d) ? d : null)
                .OfType<TypeDescription>()
                .Where(d => !IsFrameworkType(d))
                .DistinctBy(d => d.FullName)
                .ToList();
            var events = tops.Where(d => d.IsEvent).ToList();
            var commands = readOnly ? [] : tops.Where(d => d.IsCommand && (commandFilter == null || commandFilter.IsMatch(d.FullName))).ToList();

            Builder builder = new(repo);
            List<NodeSpec> nodes = [];
            Dictionary<string, IReadOnlyList<FieldModel>> eventFields = [];
            Dictionary<string, IReadOnlyList<FieldModel>> commandArguments = [];
            var eventNames = BrowseNames(events.Select(e => e.FullName));
            foreach (var e in events)
            {
                var fields = e.Properties.Select(builder.Field).ToList();
                eventFields[e.FullName] = fields;
                var path = $"{EventsPath}.{e.FullName}";
                nodes.Add(new NodeSpec(path, EventsPath, eventNames[e.FullName], NodeSpecKind.Object, null, [], null, e.FullName));
                AddFieldNodes(nodes, builder, path, null, fields, e.FullName);
                // A field named like one of these keeps its name; the server's variable of that name is left out.
                var fieldNames = fields.Select(f => f.Name).ToHashSet();
                if (!fieldNames.Contains(LastReceivedName)) nodes.Add(Extra(path, LastReceivedName, DataTypeIds.DateTime, typeof(DateTime), e.FullName));
                if (!fieldNames.Contains(ReceivedCountName)) nodes.Add(Extra(path, ReceivedCountName, DataTypeIds.UInt64, typeof(ulong), e.FullName));
                if (!fieldNames.Contains(RawName)) nodes.Add(Extra(path, RawName, DataTypeIds.String, typeof(string), e.FullName));
            }
            var commandNames = BrowseNames(commands.Select(c => c.FullName));
            foreach (var c in commands)
            {
                var arguments = c.Properties.Select(builder.Field).ToList();
                commandArguments[c.FullName] = arguments;
                nodes.Add(new NodeSpec($"{CommandsPath}.{c.FullName}", CommandsPath, commandNames[c.FullName], NodeSpecKind.Method, null, arguments, null, c.FullName));
            }
            return new AddressSpaceModel(builder.Enumerations, builder.Structures, nodes, eventFields, commandArguments);
        }

        /// <summary>The text after the last '.' or '+', ignoring generic arguments.</summary>
        public static string ShortName(string fullName)
        {
            var bracket = fullName.IndexOf('[');
            var name = bracket < 0 ? fullName : fullName[..bracket];
            return name[(name.LastIndexOfAny(['.', '+']) + 1)..];
        }

        /// <summary>Short names, except that names two siblings would share are replaced by their full names.</summary>
        private static Dictionary<string, string> BrowseNames(IEnumerable<string> fullNames)
        {
            var list = fullNames.ToList();
            var clashes = list.GroupBy(ShortName).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
            return list.ToDictionary(n => n, n => clashes.Contains(n) ? n : ShortName(n));
        }

        private static NodeSpec Extra(string parentPath, string name, NodeId dataTypeId, Type clrType, string messageType) =>
            new($"{parentPath}.{name}", parentPath, name, NodeSpecKind.Variable, MappedType.BuiltIn(dataTypeId, clrType.FullName!), [], null, messageType);

        private static void AddFieldNodes(List<NodeSpec> nodes, Builder builder, string parentPath, string? jsonPrefix, IEnumerable<FieldModel> fields, string messageType)
        {
            foreach (var field in fields)
            {
                var path = $"{parentPath}.{field.Name}";
                var jsonPath = jsonPrefix == null ? field.Name : $"{jsonPrefix}.{field.Name}";
                nodes.Add(new NodeSpec(path, parentPath, field.Name, NodeSpecKind.Variable, field.Type, [], jsonPath, messageType));
                if (field.Type.Kind == MappedKind.Structure && !field.Type.IsArray)
                    AddFieldNodes(nodes, builder, path, jsonPath, builder.StructureFields(field.Type.DeclaredTypeFullName!), messageType);
            }
        }

        /// <summary>Resolves property types against the merged repo and collects the DataTypes to declare.</summary>
        private sealed class Builder(IReadOnlyDictionary<string, TypeDescription> repo)
        {
            private readonly Dictionary<string, int> _depths = [];
            private readonly HashSet<string> _inProgress = [];
            private readonly HashSet<string> _recursive = [];
            private readonly Dictionary<string, DeclaredStructure> _structures = [];
            private readonly HashSet<string> _started = [];
            private readonly Dictionary<string, DeclaredEnumeration> _enumerations = [];

            public List<DeclaredStructure> Structures { get; } = [];
            public List<DeclaredEnumeration> Enumerations { get; } = [];

            public FieldModel Field(ParameterDescription property) => new(property.Name, Resolve(property.FullName), property.IsNullable);

            public IReadOnlyList<FieldModel> StructureFields(string fullName) => _structures[fullName].Fields;

            private MappedType Resolve(string clrFullName)
            {
                var mapped = TypeMapper.Map(clrFullName, repo);
                switch (mapped.Kind)
                {
                    case MappedKind.Structure when Depth(mapped.DeclaredTypeFullName!) > MaxNestingDepth:
                        return MappedType.Json(clrFullName);
                    case MappedKind.Structure:
                        EnsureStructure(mapped.DeclaredTypeFullName!);
                        return mapped;
                    case MappedKind.Enumeration:
                        EnsureEnumeration(mapped.DeclaredTypeFullName!);
                        return mapped;
                    default:
                        return mapped;
                }
            }

            /// <summary>
            /// Levels of structure in a type's expansion, where a field of a type that cannot be declared counts as a
            /// leaf (it becomes a JSON string). <see cref="int.MaxValue"/> for a type on a cycle.
            /// </summary>
            private int Depth(string fullName)
            {
                if (_depths.TryGetValue(fullName, out var cached)) return cached;
                if (_inProgress.Contains(fullName))
                {
                    _recursive.Add(fullName);
                    return int.MaxValue;
                }
                _inProgress.Add(fullName);
                var deepest = 0;
                foreach (var property in repo[fullName].Properties)
                {
                    var mapped = TypeMapper.Map(property.FullName, repo);
                    if (mapped.Kind != MappedKind.Structure) continue;
                    var depth = Depth(mapped.DeclaredTypeFullName!);
                    if (depth <= MaxNestingDepth) deepest = Math.Max(deepest, depth);
                }
                _inProgress.Remove(fullName);
                var result = _recursive.Contains(fullName) ? int.MaxValue : 1 + deepest;
                _depths[fullName] = result;
                return result;
            }

            private void EnsureStructure(string fullName)
            {
                if (!_started.Add(fullName)) return;
                var fields = repo[fullName].Properties.Select(Field).ToList();
                var structure = new DeclaredStructure(fullName, ShortName(fullName), fields);
                _structures[fullName] = structure;
                Structures.Add(structure); // after its fields' structures: post-order
            }

            private void EnsureEnumeration(string fullName)
            {
                if (_enumerations.ContainsKey(fullName)) return;
                var enumeration = new DeclaredEnumeration(fullName, ShortName(fullName), [.. repo[fullName].EnumValues]);
                _enumerations[fullName] = enumeration;
                Enumerations.Add(enumeration);
            }
        }
    }
}
