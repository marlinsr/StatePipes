using Opc.Ua;
using Opc.Ua.Server;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Values;
using System.Security;
using System.Text;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer.Server
{
    /// <summary>Which variables <see cref="ServiceNodeManager.SetQuality"/> changes. Status/ is never changed.</summary>
    internal enum QualityScope { All, EventsOnly }

    /// <summary>
    /// The service's namespace: <c>Objects/&lt;EXCHANGE&gt;/{Status, StateMachines, Events, Commands}</c> and the
    /// service's DataTypes. Status/ exists from startup; the rest is built from an <see cref="AddressSpaceModel"/>
    /// and changed by diff when the service is rediscovered, so nodes that did not change keep their subscriptions.
    /// Everything is read-only except the command methods.
    /// </summary>
    internal sealed class ServiceNodeManager : CustomNodeManager2
    {
        public const string StatusPath = "Status";
        public const string StateMachinesPath = "StateMachines";
        public const string DictionaryPath = "DataTypes.Dictionary";
        private static readonly string[] StateVariables = ["CurrentState", "PreviousState", "TransitionCount", "LastTransition"];

        private readonly ServerSettings _settings;
        private readonly Dictionary<string, NodeState> _modelNodes = [];
        private readonly Dictionary<string, MachineNodes> _machines = [];
        private readonly Dictionary<string, DataTypeNodes> _dataTypes = [];
        private FolderState _root = null!;
        private FolderState _stateMachines = null!;
        private FolderState _events = null!;
        private FolderState _commands = null!;
        private BaseDataVariableState _connected = null!;
        private BaseDataVariableState _lastHeartbeat = null!;
        private BaseDataVariableState _discoveredAt = null!;
        private BaseDataVariableState _decodeErrors = null!;
        private BaseDataVariableState _dictionary = null!;
        private AddressSpaceModel _model = AddressSpaceModel.Empty;
        /// <summary>References from namespace 0 types to this namespace's DataTypes, collected under the lock and applied after it.</summary>
        private List<(NodeId Source, IReference Reference, bool Add)> _typeReferences = [];

        private sealed record MachineNodes(BaseObjectState Machine, BaseDataVariableState Current, BaseDataVariableState Previous, BaseDataVariableState Count, BaseDataVariableState LastTransition);
        private sealed record DataTypeNodes(DataTypeState DataType, NodeId SuperTypeId, BaseObjectState? Encoding, BaseDataVariableState? Description);

        public ServiceNodeManager(IServerInternal server, ApplicationConfiguration configuration, ServerSettings settings)
            : base(server, configuration, settings.NamespaceUri) => _settings = settings;

        /// <summary>Called for each method call with the command type and the arguments; returns the call's status. Must not block.</summary>
        public Func<string, IList<Variant>, StatusCode>? OnCommand { get; set; }

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                base.CreateAddressSpace(externalReferences);
                _root = Folder(null, _settings.Exchange, _settings.Exchange);
                _root.EventNotifier = EventNotifiers.SubscribeToEvents;
                _root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                AddExternalReference(externalReferences, ObjectIds.ObjectsFolder, ReferenceTypeIds.Organizes, _root.NodeId);
                var status = Folder(_root, StatusPath, StatusPath);
                _connected = Variable(status, $"{StatusPath}.Connected", "Connected", DataTypeIds.Boolean, ValueRanks.Scalar, StatusCodes.Good);
                _connected.WrappedValue = new Variant(false);
                _lastHeartbeat = Variable(status, $"{StatusPath}.LastHeartbeat", "LastHeartbeat", DataTypeIds.DateTime, ValueRanks.Scalar, StatusCodes.Good);
                _discoveredAt = Variable(status, $"{StatusPath}.DiscoveredAt", "DiscoveredAt", DataTypeIds.DateTime, ValueRanks.Scalar, StatusCodes.Good);
                _decodeErrors = Variable(status, $"{StatusPath}.DecodeErrors", "DecodeErrors", DataTypeIds.UInt64, ValueRanks.Scalar, StatusCodes.Good);
                _decodeErrors.WrappedValue = new Variant(0UL);
                _stateMachines = Folder(_root, StateMachinesPath, StateMachinesPath);
                _events = Folder(_root, AddressSpaceModel.EventsPath, AddressSpaceModel.EventsPath);
                _commands = Folder(_root, AddressSpaceModel.CommandsPath, AddressSpaceModel.CommandsPath);
                AddPredefinedNode(SystemContext, _root);
                AddRootNotifier(_root);
                CreateDictionary(externalReferences);
            }
        }

        public void SetStatus(bool connected, DateTime? lastHeartbeat, DateTime? discoveredAt, ulong decodeErrors)
        {
            lock (Lock)
            {
                var now = DateTime.UtcNow;
                Set(_connected, new Variant(connected), StatusCodes.Good, now);
                Set(_lastHeartbeat, lastHeartbeat == null ? Variant.Null : new Variant(new DateTimeUtc(lastHeartbeat.Value)), StatusCodes.Good, now);
                Set(_discoveredAt, discoveredAt == null ? Variant.Null : new Variant(new DateTimeUtc(discoveredAt.Value)), StatusCodes.Good, now);
                Set(_decodeErrors, new Variant(decodeErrors), StatusCodes.Good, now);
                foreach (var variable in new[] { _connected, _lastHeartbeat, _discoveredAt, _decodeErrors }) variable.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>
        /// First model: creates everything. Later: applies the diff, leaving unchanged nodes alone, and raises a
        /// GeneralModelChangeEvent on the service folder. Returns the codec for the new model's structures.
        /// </summary>
        public async Task<StructureCodec> ApplyModelAsync(AddressSpaceModel model, ModelDiff? diff, CancellationToken ct = default)
        {
            List<(NodeId Source, IReference Reference, bool Add)> typeReferences = [];
            StructureCodec codec;
            lock (Lock)
            {
                _typeReferences = typeReferences;
                var wasEmpty = _model.Nodes.Count == 0 && _model.Structures.Count == 0 && _model.Enumerations.Count == 0;
                diff ??= ModelDiff.Between(_model, model);
                List<ModelChangeStructureDataType> changes = [];
                var names = DataTypeBrowseNames(model);

                foreach (var fullName in diff.RemovedDataTypes.Concat(diff.ReplacedDataTypes)) DeleteDataType(fullName, changes);
                var changedTypes = diff.AddedDataTypes.Concat(diff.ReplacedDataTypes).ToHashSet();
                foreach (var enumeration in model.Enumerations.Where(e => changedTypes.Contains(e.FullName))) CreateEnumeration(enumeration, names[enumeration.FullName], changes);
                foreach (var structure in model.Structures.Where(s => changedTypes.Contains(s.FullName))) CreateStructure(structure, names[structure.FullName], changes);

                foreach (var node in diff.RemovedNodes) DeleteModelNode(node.Path, changes);
                foreach (var node in diff.ReplacedNodes) DeleteModelNode(node.Path, changes);
                var toCreate = diff.AddedNodes.Concat(diff.ReplacedNodes).Select(n => n.Path).ToHashSet();
                foreach (var node in model.Nodes.Where(n => toCreate.Contains(n.Path))) CreateModelNode(node, changes);

                UpdateDictionary(model, names);
                _model = model;
                if (!wasEmpty && changes.Count > 0) ReportModelChange(changes);
                codec = StructureCodec.Build(model, NamespaceIndex);
            }
            // The type tree's HasSubtype references belong to the core node manager, so they change outside this lock.
            foreach (var (source, reference, add) in typeReferences)
            {
                if (add) await Server.NodeManager.AddReferencesAsync(source, [reference], ct);
                else await Server.NodeManager.DeleteReferencesAsync(source, [reference], ct);
            }
            return codec;
        }

        /// <summary>Sets every value in one lock and then reports them, so a client sees one consistent event.</summary>
        public void ApplyUpdates(IReadOnlyList<VariableUpdate> updates, DateTime sourceTimestamp)
        {
            lock (Lock)
            {
                List<BaseDataVariableState> changed = [];
                foreach (var update in updates)
                {
                    if (!_modelNodes.TryGetValue(update.Path, out var node) || node is not BaseDataVariableState variable) continue;
                    Set(variable, update.Value, StatusCodes.Good, sourceTimestamp);
                    changed.Add(variable);
                }
                foreach (var variable in changed) variable.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>
        /// Sets a machine's current state, creating its nodes the first time the machine is seen. With
        /// <paramref name="countTransition"/> the old state becomes PreviousState, TransitionCount goes up and
        /// LastTransition is <paramref name="timestamp"/>; without it only CurrentState is refreshed.
        /// </summary>
        public void SetStateMachine(string machineName, string state, bool countTransition, DateTime timestamp)
        {
            lock (Lock)
            {
                if (!_machines.TryGetValue(machineName, out var machine)) _machines[machineName] = machine = CreateMachine(machineName);
                if (countTransition)
                {
                    Set(machine.Previous, machine.Current.WrappedValue, StatusCodes.Good, timestamp);
                    var count = machine.Count.WrappedValue.TryGetValue(out ulong c) ? c : 0UL;
                    Set(machine.Count, new Variant(count + 1), StatusCodes.Good, timestamp);
                    Set(machine.LastTransition, new Variant(new DateTimeUtc(timestamp)), StatusCodes.Good, timestamp);
                }
                else
                {
                    foreach (var variable in new[] { machine.Previous, machine.Count, machine.LastTransition })
                        if (variable.StatusCode != StatusCodes.Good) Set(variable, variable.WrappedValue, StatusCodes.Good, timestamp);
                }
                Set(machine.Current, new Variant(state), StatusCodes.Good, timestamp);
                foreach (var variable in new[] { machine.Current, machine.Previous, machine.Count, machine.LastTransition }) variable.ClearChangeMasks(SystemContext, false);
            }
        }

        /// <summary>
        /// Changes the status of every variable outside Status/ that has had a value, keeping the value. Variables
        /// still waiting for their first value keep <c>Bad_WaitingForInitialData</c>.
        /// </summary>
        public void SetQuality(StatusCode code, QualityScope scope)
        {
            lock (Lock)
            {
                IEnumerable<BaseDataVariableState> variables = _modelNodes.Values.OfType<BaseDataVariableState>();
                if (scope == QualityScope.All)
                    variables = variables.Concat(_machines.Values.SelectMany(m => new[] { m.Current, m.Previous, m.Count, m.LastTransition }));
                foreach (var variable in variables.ToList())
                {
                    if (variable.StatusCode == StatusCodes.BadWaitingForInitialData || variable.StatusCode == code) continue;
                    variable.StatusCode = code;
                    variable.Timestamp = DateTime.UtcNow;
                    variable.ClearChangeMasks(SystemContext, false);
                }
            }
        }

        /// <summary>The value before the status, because setting the value resets the status to Good.</summary>
        private static void Set(BaseDataVariableState variable, Variant value, StatusCode status, DateTime timestamp)
        {
            variable.WrappedValue = value;
            variable.StatusCode = status;
            variable.Timestamp = timestamp;
        }

        private FolderState Folder(NodeState? parent, string path, string name)
        {
            FolderState folder = new(parent)
            {
                NodeId = new NodeId(path, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                TypeDefinitionId = ObjectTypeIds.FolderType,
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            parent?.AddChild(folder);
            return folder;
        }

        private BaseObjectState Object(NodeState parent, string path, string name)
        {
            BaseObjectState node = new(parent)
            {
                NodeId = new NodeId(path, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = ReferenceTypeIds.Organizes
            };
            parent.AddChild(node);
            return node;
        }

        private BaseDataVariableState Variable(NodeState parent, string path, string name, NodeId dataType, int valueRank, StatusCode status)
        {
            BaseDataVariableState variable = new(parent)
            {
                NodeId = new NodeId(path, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                ReferenceTypeId = parent is FolderState ? ReferenceTypeIds.Organizes : ReferenceTypeIds.HasComponent,
                DataType = dataType,
                ValueRank = valueRank,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Historizing = false,
                // The value first: setting it resets the status to Good.
                WrappedValue = Variant.Null,
                StatusCode = status,
                Timestamp = DateTime.UtcNow
            };
            if (valueRank == ValueRanks.OneDimension) variable.ArrayDimensions = (ArrayOf<uint>)new uint[] { 0 };
            parent.AddChild(variable);
            return variable;
        }

        private MachineNodes CreateMachine(string machineName)
        {
            var path = $"{StateMachinesPath}.{machineName}";
            var machine = Object(_stateMachines, path, machineName);
            var current = Variable(machine, $"{path}.CurrentState", "CurrentState", DataTypeIds.String, ValueRanks.Scalar, StatusCodes.BadWaitingForInitialData);
            var previous = Variable(machine, $"{path}.PreviousState", "PreviousState", DataTypeIds.String, ValueRanks.Scalar, StatusCodes.BadWaitingForInitialData);
            var count = Variable(machine, $"{path}.TransitionCount", "TransitionCount", DataTypeIds.UInt64, ValueRanks.Scalar, StatusCodes.BadWaitingForInitialData);
            count.WrappedValue = new Variant(0UL);
            count.StatusCode = StatusCodes.BadWaitingForInitialData;
            var last = Variable(machine, $"{path}.LastTransition", "LastTransition", DataTypeIds.DateTime, ValueRanks.Scalar, StatusCodes.BadWaitingForInitialData);
            AddPredefinedNode(SystemContext, machine);
            return new MachineNodes(machine, current, previous, count, last);
        }

        private NodeId DataTypeId(MappedType type) => type.Kind switch
        {
            MappedKind.Enumeration or MappedKind.Structure => StructureCodec.DataTypeId(type.DeclaredTypeFullName!, NamespaceIndex),
            MappedKind.JsonString => DataTypeIds.String,
            _ => type.BuiltInDataTypeId!.Value,
        };

        private void CreateModelNode(NodeSpec spec, List<ModelChangeStructureDataType> changes)
        {
            NodeState parent = spec.ParentPath switch
            {
                AddressSpaceModel.EventsPath => _events,
                AddressSpaceModel.CommandsPath => _commands,
                _ => _modelNodes[spec.ParentPath],
            };
            NodeState node = spec.Kind switch
            {
                NodeSpecKind.Object => Object(parent, spec.Path, spec.BrowseName),
                NodeSpecKind.Variable => Variable(parent, spec.Path, spec.BrowseName, DataTypeId(spec.Type!), spec.Type!.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar, StatusCodes.BadWaitingForInitialData),
                _ => Method(parent, spec),
            };
            AddPredefinedNode(SystemContext, node);
            _modelNodes[spec.Path] = node;
            changes.Add(Change(node, ModelChangeStructureVerbMask.NodeAdded));
        }

        private MethodState Method(NodeState parent, NodeSpec spec)
        {
            MethodState method = new(parent)
            {
                NodeId = new NodeId(spec.Path, NamespaceIndex),
                BrowseName = new QualifiedName(spec.BrowseName, NamespaceIndex),
                DisplayName = new LocalizedText(spec.BrowseName),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true
            };
            if (spec.Arguments.Count > 0)
            {
                method.InputArguments = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
                {
                    NodeId = new NodeId($"{spec.Path}.{BrowseNames.InputArguments}", NamespaceIndex),
                    BrowseName = new QualifiedName(BrowseNames.InputArguments),
                    DisplayName = new LocalizedText(BrowseNames.InputArguments),
                    TypeDefinitionId = VariableTypeIds.PropertyType,
                    ReferenceTypeId = ReferenceTypeIds.HasProperty,
                    DataType = DataTypeIds.Argument,
                    ValueRank = ValueRanks.OneDimension,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = [.. spec.Arguments.Select(a => new Argument
                    {
                        Name = a.Name,
                        DataType = DataTypeId(a.Type),
                        ValueRank = a.Type.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar,
                        Description = new LocalizedText(a.Type.ClrFullName)
                    })]
                };
                method.AddChild(method.InputArguments);
            }
            var commandType = spec.MessageTypeFullName;
            method.OnCallMethod = (context, _, inputArguments, _) =>
                OnCommand?.Invoke(commandType, [.. (inputArguments.ToArray() ?? []).Select(Normalize)]) ?? StatusCodes.BadCommunicationError;
            parent.AddChild(method);
            return method;
        }

        /// <summary>
        /// The stack decodes a structure argument's TypeId with its namespace URI; this gives it the namespace index,
        /// as the structure codec writes it, so arguments compare and decode the same way as values the server made.
        /// </summary>
        private Variant Normalize(Variant argument)
        {
            if (argument.TypeInfo.BuiltInType != BuiltInType.ExtensionObject) return argument;
            var boxed = argument.AsBoxedObject(Variant.BoxingBehavior.Legacy);
            if (boxed is ExtensionObject extension) return new Variant(Normalize(extension));
            if (boxed is Array array) return new Variant((ArrayOf<ExtensionObject>)array.Cast<object?>().Select(e => e is ExtensionObject x ? Normalize(x) : ExtensionObject.Null).ToArray());
            return argument;
        }

        private ExtensionObject Normalize(ExtensionObject extension)
        {
            if (string.IsNullOrEmpty(extension.TypeId.NamespaceUri)) return extension;
            var typeId = ExpandedNodeId.ToNodeId(extension.TypeId, Server.NamespaceUris);
            if (typeId.IsNull || !extension.TryGetAsBinary(out ByteString body)) return extension;
            return new ExtensionObject((ExpandedNodeId)typeId, body);
        }

        private void DeleteModelNode(string path, List<ModelChangeStructureDataType> changes)
        {
            if (!_modelNodes.TryGetValue(path, out var node)) return;
            changes.Add(Change(node, ModelChangeStructureVerbMask.NodeDeleted));
            if (node is BaseInstanceState { Parent: { } parent } instance) parent.RemoveChild(instance);
            DeleteNode(SystemContext, node.NodeId);
            foreach (var descendant in _modelNodes.Keys.Where(k => k.StartsWith(path + ".", StringComparison.Ordinal)).ToList()) _modelNodes.Remove(descendant);
            _modelNodes.Remove(path);
        }

        /// <summary>Short names, or full names for the types whose short names collide.</summary>
        private static Dictionary<string, string> DataTypeBrowseNames(AddressSpaceModel model)
        {
            var all = model.Enumerations.Select(e => (e.FullName, e.BrowseName)).Concat(model.Structures.Select(s => (s.FullName, s.BrowseName))).ToList();
            var clashes = all.GroupBy(t => t.BrowseName).Where(g => g.Count() > 1).SelectMany(g => g.Select(t => t.FullName)).ToHashSet();
            return all.ToDictionary(t => t.FullName, t => clashes.Contains(t.FullName) ? t.FullName : t.BrowseName);
        }

        private DataTypeState DataType(string fullName, string browseName, NodeId superTypeId, ExtensionObject definition) => new()
        {
            NodeId = StructureCodec.DataTypeId(fullName, NamespaceIndex),
            BrowseName = new QualifiedName(browseName, NamespaceIndex),
            DisplayName = new LocalizedText(browseName),
            Description = new LocalizedText(fullName),
            SuperTypeId = superTypeId,
            IsAbstract = false,
            DataTypeDefinition = definition
        };

        private void CreateEnumeration(DeclaredEnumeration enumeration, string browseName, List<ModelChangeStructureDataType> changes)
        {
            var dataType = DataType(enumeration.FullName, browseName, DataTypeIds.Enumeration, new ExtensionObject(new EnumDefinition
            {
                Fields = [.. enumeration.Values.Select(v => new EnumField { Name = v.Name, Value = v.Value, DisplayName = new LocalizedText(v.Name) })]
            }));
            var enumValues = new PropertyState<ArrayOf<EnumValueType>>.Implementation<StructureBuilder<EnumValueType>>(dataType)
            {
                NodeId = new NodeId($"DataTypes.{enumeration.FullName}.{BrowseNames.EnumValues}", NamespaceIndex),
                BrowseName = new QualifiedName(BrowseNames.EnumValues),
                DisplayName = new LocalizedText(BrowseNames.EnumValues),
                TypeDefinitionId = VariableTypeIds.PropertyType,
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                DataType = DataTypeIds.EnumValueType,
                ValueRank = ValueRanks.OneDimension,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = [.. enumeration.Values.Select(v => new EnumValueType { Value = v.Value, DisplayName = new LocalizedText(v.Name) })]
            };
            dataType.AddChild(enumValues);
            AddDataType(enumeration.FullName, new DataTypeNodes(dataType, DataTypeIds.Enumeration, null, null), changes);
        }

        private void CreateStructure(DeclaredStructure structure, string browseName, List<ModelChangeStructureDataType> changes)
        {
            var encodingId = StructureCodec.BinaryEncodingId(structure.FullName, NamespaceIndex);
            var dataType = DataType(structure.FullName, browseName, DataTypeIds.Structure, new ExtensionObject(new StructureDefinition
            {
                DefaultEncodingId = encodingId,
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = [.. structure.Fields.Select(f => new StructureField
                {
                    Name = f.Name,
                    DataType = DataTypeId(f.Type),
                    ValueRank = f.Type.IsArray ? ValueRanks.OneDimension : ValueRanks.Scalar,
                    Description = new LocalizedText(f.Type.ClrFullName),
                    IsOptional = false
                })]
            }));
            dataType.AddReference(ReferenceTypeIds.HasEncoding, false, encodingId);
            BaseObjectState encoding = new(null)
            {
                NodeId = encodingId,
                BrowseName = new QualifiedName(BrowseNames.DefaultBinary, 0),
                DisplayName = new LocalizedText(BrowseNames.DefaultBinary),
                TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType
            };
            encoding.AddReference(ReferenceTypeIds.HasEncoding, true, dataType.NodeId);
            var description = Variable(_dictionary, $"{DictionaryPath}.{structure.FullName}", DictionaryName(browseName), DataTypeIds.String, ValueRanks.Scalar, StatusCodes.Good);
            description.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            description.TypeDefinitionId = VariableTypeIds.DataTypeDescriptionType;
            description.WrappedValue = new Variant(DictionaryName(browseName));
            encoding.AddReference(ReferenceTypeIds.HasDescription, false, description.NodeId);
            description.AddReference(ReferenceTypeIds.HasDescription, true, encoding.NodeId);
            AddPredefinedNode(SystemContext, description);
            AddPredefinedNode(SystemContext, encoding);
            AddDataType(structure.FullName, new DataTypeNodes(dataType, DataTypeIds.Structure, encoding, description), changes);
            Server.TypeTree.AddEncoding(dataType.NodeId, encodingId);
        }

        private void AddDataType(string fullName, DataTypeNodes nodes, List<ModelChangeStructureDataType> changes)
        {
            AddPredefinedNode(SystemContext, nodes.DataType);
            if (!Server.TypeTree.IsKnown(nodes.DataType.NodeId)) Server.TypeTree.AddSubtype(nodes.DataType.NodeId, nodes.SuperTypeId);
            _typeReferences.Add((nodes.SuperTypeId, new NodeStateReference(ReferenceTypeIds.HasSubtype, false, nodes.DataType.NodeId), true));
            _dataTypes[fullName] = nodes;
            changes.Add(new ModelChangeStructureDataType { Affected = nodes.DataType.NodeId, AffectedType = NodeId.Null, Verb = (byte)ModelChangeStructureVerbMask.NodeAdded });
        }

        private void DeleteDataType(string fullName, List<ModelChangeStructureDataType> changes)
        {
            if (!_dataTypes.Remove(fullName, out var nodes)) return;
            _typeReferences.Add((nodes.SuperTypeId, new NodeStateReference(ReferenceTypeIds.HasSubtype, false, nodes.DataType.NodeId), false));
            Server.TypeTree.Remove(nodes.DataType.NodeId);
            if (nodes.Description != null)
            {
                _dictionary.RemoveChild(nodes.Description);
                DeleteNode(SystemContext, nodes.Description.NodeId);
            }
            if (nodes.Encoding != null) DeleteNode(SystemContext, nodes.Encoding.NodeId);
            DeleteNode(SystemContext, nodes.DataType.NodeId);
            changes.Add(new ModelChangeStructureDataType { Affected = nodes.DataType.NodeId, AffectedType = NodeId.Null, Verb = (byte)ModelChangeStructureVerbMask.NodeDeleted });
        }

        private static string DictionaryName(string browseName) => browseName.Replace('+', '_');

        /// <summary>
        /// The OPC Binary type dictionary, for clients older than OPC UA 1.04 that cannot read StructureDefinitions.
        /// A namespace has one dictionary holding all its types; its value is rewritten whenever the types change.
        /// </summary>
        private void CreateDictionary(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            _dictionary = new BaseDataVariableState(null)
            {
                NodeId = new NodeId(DictionaryPath, NamespaceIndex),
                BrowseName = new QualifiedName(_settings.Exchange, NamespaceIndex),
                DisplayName = new LocalizedText(_settings.Exchange),
                TypeDefinitionId = VariableTypeIds.DataTypeDictionaryType,
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                DataType = DataTypeIds.ByteString,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                StatusCode = StatusCodes.Good,
                Timestamp = DateTime.UtcNow
            };
            _dictionary.AddReference(ReferenceTypeIds.HasComponent, true, ObjectIds.OPCBinarySchema_TypeSystem);
            AddExternalReference(externalReferences, ObjectIds.OPCBinarySchema_TypeSystem, ReferenceTypeIds.HasComponent, _dictionary.NodeId);
            var namespaceUri = new BaseDataVariableState(_dictionary)
            {
                NodeId = new NodeId($"{DictionaryPath}.{BrowseNames.NamespaceUri}", NamespaceIndex),
                BrowseName = new QualifiedName(BrowseNames.NamespaceUri),
                DisplayName = new LocalizedText(BrowseNames.NamespaceUri),
                TypeDefinitionId = VariableTypeIds.PropertyType,
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                DataType = DataTypeIds.String,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                WrappedValue = new Variant(_settings.NamespaceUri)
            };
            _dictionary.AddChild(namespaceUri);
            _dictionary.WrappedValue = new Variant(Encoding.UTF8.GetBytes(Schema(AddressSpaceModel.Empty, [])).ToByteString());
            AddPredefinedNode(SystemContext, _dictionary);
        }

        private void UpdateDictionary(AddressSpaceModel model, Dictionary<string, string> names)
        {
            _dictionary.WrappedValue = new Variant(Encoding.UTF8.GetBytes(Schema(model, names)).ToByteString());
            _dictionary.Timestamp = DateTime.UtcNow;
            _dictionary.ClearChangeMasks(SystemContext, false);
        }

        private string Schema(AddressSpaceModel model, Dictionary<string, string> names)
        {
            var uri = SecurityElement.Escape(_settings.NamespaceUri);
            StringBuilder schema = new();
            schema.Append($"""<opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/" xmlns:ua="http://opcfoundation.org/UA/" xmlns:tns="{uri}" DefaultByteOrder="LittleEndian" TargetNamespace="{uri}">""");
            schema.Append("""<opc:Import Namespace="http://opcfoundation.org/UA/" />""");
            foreach (var enumeration in model.Enumerations)
            {
                schema.Append($"""<opc:EnumeratedType Name="{SecurityElement.Escape(DictionaryName(names[enumeration.FullName]))}" LengthInBits="32">""");
                foreach (var value in enumeration.Values) schema.Append($"""<opc:EnumeratedValue Name="{SecurityElement.Escape(value.Name)}" Value="{value.Value}" />""");
                schema.Append("</opc:EnumeratedType>");
            }
            foreach (var structure in model.Structures)
            {
                schema.Append($"""<opc:StructuredType Name="{SecurityElement.Escape(DictionaryName(names[structure.FullName]))}" BaseType="ua:ExtensionObject">""");
                foreach (var field in structure.Fields)
                {
                    var name = SecurityElement.Escape(field.Name);
                    var typeName = SecurityElement.Escape(SchemaTypeName(field.Type, names));
                    if (field.Type.IsArray)
                    {
                        schema.Append($"""<opc:Field Name="NoOf{name}" TypeName="opc:Int32" />""");
                        schema.Append($"""<opc:Field Name="{name}" TypeName="{typeName}" LengthField="NoOf{name}" />""");
                    }
                    else schema.Append($"""<opc:Field Name="{name}" TypeName="{typeName}" />""");
                }
                schema.Append("</opc:StructuredType>");
            }
            schema.Append("</opc:TypeDictionary>");
            return schema.ToString();
        }

        private static string SchemaTypeName(MappedType type, Dictionary<string, string> names) => type.Kind switch
        {
            MappedKind.Enumeration or MappedKind.Structure => $"tns:{DictionaryName(names[type.DeclaredTypeFullName!])}",
            MappedKind.JsonString => "opc:String",
            _ => $"opc:{type.EncodedAs()}",
        };

        private ModelChangeStructureDataType Change(NodeState node, ModelChangeStructureVerbMask verb) => new()
        {
            Affected = node.NodeId,
            AffectedType = node is BaseInstanceState instance ? instance.TypeDefinitionId : NodeId.Null,
            Verb = (byte)verb
        };

        private void ReportModelChange(List<ModelChangeStructureDataType> changes)
        {
            try
            {
                GeneralModelChangeEventState e = new(null);
                e.Initialize(SystemContext, _root, EventSeverity.Medium, new LocalizedText("The service's self-description changed"));
                e.SetChildValue(SystemContext, BrowseNames.Changes, (ArrayOf<ModelChangeStructureDataType>)changes.ToArray(), false);
                _root.ReportEvent(SystemContext, e);
            }
            catch (Exception ex)
            {
                Log?.LogException(ex);
            }
        }

        private static void AddExternalReference(IDictionary<NodeId, IList<IReference>> externalReferences, NodeId sourceId, NodeId referenceTypeId, NodeId targetId)
        {
            if (!externalReferences.TryGetValue(sourceId, out var references)) externalReferences[sourceId] = references = new List<IReference>();
            references.Add(new NodeStateReference(referenceTypeId, false, targetId));
        }
    }
}
