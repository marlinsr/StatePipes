# StatePipes OPC UA Server Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Docker tool, `StatePipes.OpcUaServer`, that discovers one StatePipes service through its self-description and serves it as an OPC UA address space: state machines' states, events' latest values as variables, and public commands as methods.

**Architecture:** The mirror of `StatePipes.OpcUaBridge`. A pure `AddressSpaceModel` is built from the service's `TypeSerializationList`; a `ServiceNodeManager` (`CustomNodeManager2`) materializes it, declaring Structure and Enumeration DataTypes; a `ServiceClient` speaks the StatePipes wire protocol over BrokerProxy's `ISimpleConnectionChannel`; a `ServiceBinding` joins them through one ordered update queue and runs discovery, loss and rediscovery. Structure encoding reuses the bridge's `StructureEncoder`/`StructureDecoder`, moved into a new shared library.

**Tech Stack:** .NET `net11.0`, `OPCFoundation.NetStandard.Opc.Ua.Client` 2.0.2 (server classes come with it, as in `OpcUaServer/`), Newtonsoft.Json 13.0.4, RabbitMQ.Client 7.2.2, MSTest 4.5.3, `Microsoft.Extensions.TimeProvider.Testing`.

**Spec:** `docs/superpowers/specs/2026-12-03-statepipes-opcua-server-design.md`

## Global Constraints

- Target `net11.0`; OPC Foundation packages at 2.0.2, the version the repo already uses. No new third-party packages.
- Namespace URI `urn:statepipes:<EXCHANGE>`; application URI `urn:statepipes:opcuaserver:<EXCHANGE>`; application name default `StatePipes.OpcUaServer`.
- NodeIds are strings: variables and methods `<path>` (e.g. `Events.Acme.Pumps.PumpStatusEvent.Speed.Value`), DataTypes `DataTypes.<TypeFullName>`, their binary encodings `DataTypes.<TypeFullName>.Binary`.
- Settings and defaults exactly as the spec's Configuration table: `OPCUA_PORT` 4840, `HEARTBEAT_TIMEOUT_SECONDS` 3, `RECONNECT_SECONDS` 5, every boolean default `false`.
- Never block on the transport's receive thread or in an OPC UA method call; transport callbacks only enqueue (CLAUDE.md rule).
- Every type in the `StatePipes.Messages` namespace is a framework message and never appears under `Events/` or `Commands/`.
- Tests are MSTest with `[TestCategory(TestCategories.Unit)]`, except the one `Integration` test; in-process server tests are `Unit`, as the bridge's are. Use `FakeTimeProvider`, not real waits.
- Run `dotnet format` before each commit. Do not bump versions (release automation does).
- Commit on the current branch with messages ending `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. **Version skew in event JSON** — a service redeployed with an extra or missing property sends JSON that differs from the model until rediscovery: known fields still map, extra properties are ignored, missing ones become null; it is not a decode error. Test in Task 5.
2. **Events before discovery and rediscovery storms** — events arriving before the first model, or many unknown events in a row, must not send more than one outstanding `GetSelfDescriptionCommand` per `RECONNECT_SECONDS`. Test in Task 10.
3. **Enum values on the wire** — an event may carry an enum as an integer not in `EnumValues`, or as a name string (if the service uses a `StringEnumConverter`): both map to the `Int32` value (unknown integers pass through). Test in Task 5.
4. **Odd type names** — nested types (`Outer+Inner`) and short-name collisions get unique NodeIds and readable browse names. Test in Task 3.
5. **Service down, broker up, at startup** — no heartbeats: the server stays `Connected = false`, retries discovery once per `RECONNECT_SECONDS`, and fails method calls fast. Test in Task 10.

---

### Task 0: Ignition structure-argument check (manual gate — human)

The spec makes this the first step: if Ignition cannot send a custom Structure as a method argument, structure arguments also need a JSON-string form before Task 6.

- [ ] **Step 1:** Run the existing simulator: `dotnet run --project OpcUaServer` (it listens on the endpoint in `OpcUaServer/appsettings.json`, security `None`, anonymous).
- [ ] **Step 2:** In Ignition 8.3, add an OPC UA connection to it, then in the Script Console run `system.opcua.callMethod(connection, "ns=<n>;s=Methods", "ns=<n>;s=Methods.EchoDensity", [<a DensityDataType value>])`. `Methods.EchoDensity` takes and returns `DensityDataType {Volume: Double, Mass: Double}` (`OpcUaServer/PlcNodeManager.cs:254`).
- [ ] **Step 3:** Record the result in this plan under Task 0: works / works only with a particular value form / fails. If it fails, stop and add to Task 6: "a structure argument also accepts a `String` holding the structure's JSON" before continuing.

---

### Task 1: Shared library `StatePipes.OpcUa.Common`

The bridge and the server both need the broker channels and the structure/value encoders. Linking them into both would give the test project (which references both) duplicate internal types, so they move into one library.

**Files:**
- Create: `StatePipes.OpcUa.Common/StatePipes.OpcUa.Common.csproj`
- Move (`git mv`) from `StatePipes.OpcUaBridge/` to `StatePipes.OpcUa.Common/`: `StructureLayout.cs`, `StructureDecoder.cs`, `StructureEncoder.cs`, `OpcUaValueEncoder.cs`, `OpcUaValueMapper.cs`; change their namespace to `StatePipes.OpcUa.Common`
- Modify: `StatePipes.OpcUaBridge/StatePipes.OpcUaBridge.csproj` (remove the six `BrokerChannels` links, add a ProjectReference to the library), bridge files and `StatePipes.Test/OpcUaBridge/*.cs` that use the moved types (`using StatePipes.OpcUa.Common;`), `StatePipes/StatePipes.csproj` (InternalsVisibleTo `StatePipes.OpcUa.Common` and `StatePipes.OpcUaServer`), `StatePipes.slnx`, `StatePipes.OpcUaBridge/Dockerfile`

**Interfaces:**
- Produces: assembly `StatePipes.OpcUa.Common` exposing (internal, visible to `StatePipes.OpcUaBridge`, `StatePipes.OpcUaServer`, `StatePipes.Test`): namespace `StatePipes.BrokerProxy` — `ISimpleConnectionChannel`, `SimpleMessageReceived`, `SimpleConnectionChannelFactory.Create(BusConfig, string?, Action<ISimpleConnectionChannel>?, CancellationToken)`; namespace `StatePipes.OpcUa.Common` — `StructureLayout(NodeId dataTypeId, string @namespace, string name, NodeId? binaryEncodingId)`, `StructureFieldLayout(string Name, BuiltInType BuiltInType, Type? ClrType, StructureLayout? Structure, bool IsArray)`, `DataTypeInfo`, `StructureEncoder.TryEncode(JToken?, StructureLayout, bool isArray, out Variant)`, `StructureEncoder.CanEncode(StructureLayout)`, `StructureDecoder.ToJToken(object?, StructureLayout, bool isArray)`, `OpcUaValueEncoder.TryEncode(JToken?, BuiltInType, bool isArray, out Variant)`, `OpcUaValueMapper.ToJToken(object?, Type targetType)`, `OpcUaValueMapper.MapToClrType(BuiltInType, int valueRank)`.

- [ ] **Step 1: Create the csproj.** `Microsoft.NET.Sdk` class library, `net11.0`, `Nullable` and `ImplicitUsings` enabled, `<Import Project="..\SolutionInfo.proj" />`, PackageReferences `OPCFoundation.NetStandard.Opc.Ua.Client` 2.0.2, `RabbitMQ.Client` 7.2.2, `Newtonsoft.Json` 13.0.4; ProjectReference `..\StatePipes\StatePipes.csproj`; the six `<Compile Include="..\StatePipes.BrokerProxy\…" Link="BrokerChannels\…" />` items copied verbatim from the bridge csproj (with its comment); `<InternalsVisibleTo>` for `StatePipes.OpcUaBridge`, `StatePipes.OpcUaServer`, `StatePipes.Test`.
- [ ] **Step 2: Move the five files and fix namespaces and usings.** In `StructureLayout.cs` drop the `<see cref="OpcUaNaming.ToStructureTypeNames"/>` reference from the doc comment (plain text instead), since `OpcUaNaming` stays in the bridge.
- [ ] **Step 3: Wire up.** Bridge csproj: remove the linked-source `ItemGroup`, add `<ProjectReference Include="..\StatePipes.OpcUa.Common\StatePipes.OpcUa.Common.csproj" />`. Add the library to `StatePipes.slnx`. In the bridge `Dockerfile`, add `COPY ["StatePipes.OpcUa.Common/StatePipes.OpcUa.Common.csproj", "StatePipes.OpcUa.Common/"]` before `RUN dotnet restore`, and update the comment above `COPY . .` (BrokerProxy is copied because the common library links its channels).
- [ ] **Step 4: Build.** Run `dotnet build StatePipes.slnx`. Expected: 0 errors.
- [ ] **Step 5: Run the bridge's unit tests unchanged.** Run `dotnet test StatePipes.Test/StatePipes.Test.csproj --settings Tests.runsettings --filter "FullyQualifiedName~StatePipes.Test.OpcUaBridge&TestCategory=Unit"`. Expected: all pass, same count as on `main`.
- [ ] **Step 6: Commit** — `refactor: move broker channels and OPC UA encoders into StatePipes.OpcUa.Common`.

---

### Task 2: Project scaffold and `ServerSettings`

**Files:**
- Create: `StatePipes.OpcUaServer/StatePipes.OpcUaServer.csproj`, `StatePipes.OpcUaServer/ServerSettings.cs`
- Modify: `StatePipes.slnx`, `StatePipes.Test/StatePipes.Test.csproj` (ProjectReference to the new project)
- Test: `StatePipes.Test/OpcUaServer/ServerSettingsTest.cs`

**Interfaces:**
- Produces:
```csharp
namespace StatePipes.OpcUaServer;
internal sealed class ServerSettings
{
    public required BusConfig BusConfig { get; init; }          // BROKER, EXCHANGE, CERTPATH, PWPATH
    public string Exchange => BusConfig.ExchangeNamePrefix;
    public int Port { get; init; } = 4840;
    public required string HostName { get; init; }
    public string ApplicationName { get; init; } = "StatePipes.OpcUaServer";
    public string ApplicationUri => $"urn:statepipes:opcuaserver:{Exchange}";
    public string NamespaceUri => $"urn:statepipes:{Exchange}";
    public required string PkiPath { get; init; }
    public bool AutoAcceptUntrusted { get; init; }
    public bool AllowInsecure { get; init; }
    public bool AllowAnonymous { get; init; }
    public string? UserName { get; init; }
    public string? Password { get; init; }
    public Regex? CommandFilter { get; init; }
    public bool ReadOnly { get; init; }
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);
    public static ServerSettings Load(Func<string, string?>? environment = null, string[]? args = null);
}
```

- [ ] **Step 1: Create the csproj** modeled on `StatePipes.OpcUaBridge.csproj` (Worker SDK, Linux container properties, same package references, `UserSecretsId` new GUID, `Description` `StatePipes.OpcUaServer`), plus ProjectReferences to `StatePipes` and `StatePipes.OpcUa.Common`, and `<InternalsVisibleTo Include="StatePipes.Test" />`. Add an empty `Program.cs` placeholder only if the Worker SDK requires an entry point to build (Task 12 fills it). Add to `StatePipes.slnx`; add the ProjectReference to the test csproj.
- [ ] **Step 2: Write the failing tests** in `ServerSettingsTest`:
  - `Load_RequiresBrokerAndExchange` — no `BROKER` → `InvalidOperationException`.
  - `Load_Defaults` — only `BROKER=amqps://b/v`, `EXCHANGE=Acme.Pumps`: `Port == 4840`, `HeartbeatTimeout == 3s`, `ReconnectDelay == 5s`, `AllowInsecure/AllowAnonymous/AutoAcceptUntrusted/ReadOnly` false, `CommandFilter == null`, `ApplicationUri == "urn:statepipes:opcuaserver:Acme.Pumps"`, `NamespaceUri == "urn:statepipes:Acme.Pumps"`.
  - `Load_EnvironmentWinsOverArgument` — env `OPCUA_PORT=4841`, arg `--OPCUA_PORT=4999` → 4841; arg alone → 4999.
  - `Load_PasswordFromFile` — `OPCUA_PASSWORD_PATH` names a temp file containing `secret\n` → `Password == "secret"`.
  - `Load_CommandFilterIsRegex` — `OPCUA_COMMAND_FILTER=^Acme\.Pumps\.Start` → `CommandFilter!.IsMatch("Acme.Pumps.StartCommand")`.
- [ ] **Step 3: Run** `dotnet test StatePipes.Test/StatePipes.Test.csproj --settings Tests.runsettings --filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ServerSettingsTest"`. Expected: FAIL (does not compile / `Load` missing).
- [ ] **Step 4: Implement `ServerSettings.Load`** following `BridgeSettings.Load`'s `Get`/`GetBool`/`GetInt`/`ReadSecretFile` helpers, with `environment` defaulting to `Environment.GetEnvironmentVariable` and `args` to `Environment.GetCommandLineArgs()`. `HostName` defaults to `Utils.GetHostName()`; `PkiPath` to `Path.Combine(AppContext.BaseDirectory, "pki")`.
- [ ] **Step 5: Run the tests.** Expected: PASS.
- [ ] **Step 6: Commit** — `feat(opcuaserver): project scaffold and settings`.

---

### Task 3: Type mapping and `AddressSpaceModel`

**Files:**
- Create: `StatePipes.OpcUaServer/Model/MappedType.cs`, `Model/TypeMapper.cs`, `Model/NodeSpec.cs`, `Model/AddressSpaceModel.cs`
- Test: `StatePipes.Test/OpcUaServer/AddressSpaceModelTest.cs`, `StatePipes.Test/OpcUaServer/TestMessages.cs` (test message types)

**Interfaces:**
- Consumes: `StatePipes.Messages.TypeSerializationList/TypeSerialization/TypeDescription/ParameterDescription/EnumValue`.
- Produces:
```csharp
namespace StatePipes.OpcUaServer.Model;
internal enum MappedKind { BuiltIn, Enumeration, Structure, JsonString }
/// BuiltInDataTypeId is set for BuiltIn and JsonString (DataTypeIds.String); DeclaredTypeFullName for Enumeration and Structure.
internal sealed record MappedType(MappedKind Kind, NodeId? BuiltInDataTypeId, string? DeclaredTypeFullName, string ClrFullName, bool IsArray);
internal sealed record FieldModel(string Name, MappedType Type, bool IsNullable);
internal sealed record DeclaredStructure(string FullName, string BrowseName, IReadOnlyList<FieldModel> Fields);
internal sealed record DeclaredEnumeration(string FullName, string BrowseName, IReadOnlyList<EnumValue> Values);
internal enum NodeSpecKind { Object, Variable, Method }
/// JsonPath: for an event field variable, its path inside the event JSON ("Speed.Value"); null otherwise.
/// MessageTypeFullName: the event or command type the node belongs to.
internal sealed record NodeSpec(string Path, string ParentPath, string BrowseName, NodeSpecKind Kind, MappedType? Type,
    IReadOnlyList<FieldModel> Arguments, string? JsonPath, string MessageTypeFullName);
internal sealed class AddressSpaceModel
{
    public const string EventsPath = "Events";
    public const string CommandsPath = "Commands";
    public const int MaxNestingDepth = 8;
    public IReadOnlyList<DeclaredEnumeration> Enumerations { get; }
    public IReadOnlyList<DeclaredStructure> Structures { get; }        // each after every structure it contains
    public IReadOnlyList<NodeSpec> Nodes { get; }                      // parents before children
    public IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> EventFields { get; }   // by event type full name
    public IReadOnlyDictionary<string, IReadOnlyList<FieldModel>> CommandArguments { get; } // by command type full name
    public static AddressSpaceModel Empty { get; }
    public static AddressSpaceModel Build(TypeSerializationList description, Regex? commandFilter, bool readOnly);
}
internal static class TypeMapper
{
    /// Maps one property type, consulting the repo of the message it belongs to.
    public static MappedType Map(string clrFullName, IReadOnlyDictionary<string, TypeDescription> typeRepo);
}
```

**Rules the implementation follows** (from the spec's type-mapping table):
- Built-ins by `ClrFullName`, checked first (the self-description describes `System.String` etc. with properties, so order matters): `System.Boolean, SByte, Byte, Int16, UInt16, Int32, UInt32, Int64, UInt64, Single→Float, Double, String, Char→String, Guid, DateTime, DateTimeOffset→DateTime, TimeSpan→DataTypeIds.Duration, Decimal→Double`.
- Then from the repo's `TypeDescription`: `IsEnum()` → Enumeration; `IsArray()` with `ArrayRank == 1` → element mapped with `IsArray = true`, rank > 1 → JsonString; `IsGeneric()` with `GenericNames.FullName` of ``System.Collections.Generic.List`1``, ``IReadOnlyList`1``, ``IEnumerable`1`` or ``HashSet`1`` → its argument with `IsArray = true` (an argument that is itself an array or collection → JsonString); any other generic (dictionaries, StatePipes generics) → JsonString; `Properties.Count > 0` → Structure; anything else, or a name missing from the repo → JsonString (log it).
- A structure type whose expansion is recursive or nests deeper than `MaxNestingDepth` is not declared; every field of that type is JsonString. This is decided per type, so a declared structure has one definition wherever it is used.
- Top-level types: `IsEvent` and not in namespace `StatePipes.Messages` → event; `IsCommand`, not framework, matching `commandFilter` (when set), and `!readOnly` → command.
- Paths: `Events.<EventFullName>`, `Events.<EventFullName>.<Field>[.<Member>…]` (structure-typed variables get member children recursively; arrays of structures do not), `Events.<EventFullName>.LastReceived|ReceivedCount|Raw`, `Commands.<CommandFullName>` (Method). Browse names are the short name (text after the last `.` or `+`); if two siblings would share one, both use the full name.

- [ ] **Step 1: Write test message types** in `TestMessages.cs`, namespace `StatePipes.Test.OpcUaServer.Messages`: `enum PumpMode { Off, Auto, Manual }`; `record Measurement(double Value, string Units)`; `record PumpStatusEvent(Measurement Speed, bool Running, PumpMode Mode, TimeSpan Uptime, decimal Cost, DateTimeOffset At, int? Alarm, List<Measurement> History, Dictionary<string,int> Counters, int[,] Grid) : IEvent`; `record SetSpeedCommand(Measurement Speed, TimeSpan Ramp) : ICommand`; `record StopCommand() : ICommand`; `record Node(string Name, Node? Next)` and `record LinkedEvent(Node Head) : IEvent` (recursive); `record DeepEvent(L1 A) : IEvent` with `L1`…`L9` each holding the next (nine levels); `class Outer { public record InnerEvent(int X) : IEvent; }`; and a second `PumpStatusEvent` in namespace `…Messages.Other` for the collision test. Build descriptions with a helper `TypeSerializationList Describe(params Type[] types)` using `new TypeSerializationConverter().CreateFromType(t)` (internal to `StatePipes`, visible to the test project).
- [ ] **Step 2: Write the failing tests** in `AddressSpaceModelTest`:
  - `BuiltIns_MapToOpcUaTypes` — for `PumpStatusEvent`: `Running` → `DataTypeIds.Boolean`; `Uptime` → `DataTypeIds.Duration`; `Cost` → `DataTypeIds.Double`; `At` → `DataTypeIds.DateTime`; `Alarm` → `Int32` with `IsNullable == true`.
  - `Enum_IsDeclaredEnumeration` — `Mode` is `Enumeration` of `…PumpMode`; `Enumerations` has it with values `Off=0, Auto=1, Manual=2`.
  - `ValueObject_IsDeclaredStructure_WithMemberChildren` — node `Events.<PumpStatusEvent>.Speed` is a Variable of Structure `…Measurement`; children `….Speed.Value` (Double, `JsonPath == "Speed.Value"`) and `….Speed.Units` exist.
  - `ListOfValueObjects_IsStructureArray_WithoutChildren` — `History` is Structure `…Measurement` with `IsArray`; no node path starts with `….History.`.
  - `JsonFallbacks` — `Counters` (dictionary) and `Grid` (rank 2) are `JsonString`.
  - `RecursiveType_IsJsonString` and `TooDeep_IsJsonString` — `LinkedEvent.Head` and `DeepEvent.A` are `JsonString`; neither `…Node` nor `…L1` is in `Structures`.
  - `Structures_InDependencyOrder` — a structure appears after every structure its fields reference.
  - `FrameworkMessages_Excluded` — describing `HeartbeatEvent`, `GetSelfDescriptionCommand`, `StateStatusEvent` alongside `PumpStatusEvent` yields only `PumpStatusEvent` under `Events`, no command.
  - `Commands_AreMethodsWithTopLevelArguments` — `Commands.<SetSpeedCommand>` is a Method with arguments `Speed` (Structure `…Measurement`) and `Ramp` (Duration); `StopCommand` has none.
  - `CommandFilter_And_ReadOnly` — filter `Stop` keeps only `StopCommand`; `readOnly: true` yields no `Commands.` nodes.
  - `NestedTypeAndCollision_Names` (Review Focus 4) — `Outer+InnerEvent` gets browse name `InnerEvent`, path `Events.<its FullName>`; the two `PumpStatusEvent`s both get their full names as browse names and different paths.
  - `Paths_AreStable` — building twice from equal descriptions gives equal `Nodes` paths in equal order.
- [ ] **Step 3: Run** `dotnet test … --filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.AddressSpaceModelTest"`. Expected: FAIL (types missing).
- [ ] **Step 4: Implement** `TypeMapper.Map` and `AddressSpaceModel.Build` per the rules above. Dependency order: depth-first post-order over structure field types.
- [ ] **Step 5: Run the tests.** Expected: PASS.
- [ ] **Step 6: Commit** — `feat(opcuaserver): address space model from self-description`.

---

### Task 4: `ModelDiff`

**Files:**
- Create: `StatePipes.OpcUaServer/Model/ModelDiff.cs`
- Test: `StatePipes.Test/OpcUaServer/ModelDiffTest.cs`

**Interfaces:**
- Consumes: `AddressSpaceModel`, `NodeSpec`, `DeclaredStructure`, `DeclaredEnumeration` (Task 3).
- Produces:
```csharp
internal sealed record ModelDiff(IReadOnlyList<NodeSpec> AddedNodes, IReadOnlyList<NodeSpec> RemovedNodes, IReadOnlyList<NodeSpec> ReplacedNodes,
    IReadOnlyList<string> AddedDataTypes, IReadOnlyList<string> RemovedDataTypes, IReadOnlyList<string> ReplacedDataTypes)
{
    public bool IsEmpty { get; }
    public static ModelDiff Between(AddressSpaceModel current, AddressSpaceModel next);
}
```
Nodes match by `Path`; a matched node is replaced when its `Kind`, `Type` or argument list (names, types, nullability) differs. DataTypes match by full name; replaced when fields or enum values differ. Replaced and added lists are in `next`'s order (parents first); removed in reverse order (children first).

- [ ] **Step 1: Write the failing tests:** `SameModel_IsEmpty`; `AddedEvent_AddsItsNodes`; `RemovedCommand_RemovesItsMethod`; `FieldTypeChanged_ReplacesVariable_KeepsSiblings` (an event whose `int Count` becomes `double Count`: only that variable replaced); `StructureFieldAdded_ReplacesDataType_AndAddsChildVariable`; `EnumValueAdded_ReplacesEnumeration`; `Removed_ChildrenBeforeParents`. Build V1 from the Task 3 test types; build V2 by round-tripping V1's `TypeSerializationList` through `JsonSerialize`/`JsonDeserialize` and editing the copy's `TypeDescription.Properties` / `EnumValues`, so both models share type names.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ModelDiffTest"`. Expected: FAIL.
- [ ] **Step 3: Implement `ModelDiff.Between`.**
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** — `feat(opcuaserver): model diff for rediscovery`.

---

### Task 5: `ValueShaper`, `StructureCodec` and `EventValueMapper`

The service's JSON and OPC UA values differ for `TimeSpan` (`"00:00:01.5"` vs milliseconds), `DateTimeOffset`, enums (int or name) and JSON-string fields. `ValueShaper` converts between the two shapes so the shared encoders see OPC UA-shaped JSON.

**Files:**
- Create: `StatePipes.OpcUaServer/Values/ValueShaper.cs`, `Values/StructureCodec.cs`, `Values/VariableUpdate.cs`, `Values/EventValueMapper.cs`
- Test: `StatePipes.Test/OpcUaServer/EventValueMapperTest.cs`

**Interfaces:**
- Consumes: Task 3 model types; `StructureLayout`, `StructureFieldLayout`, `StructureEncoder.TryEncode`, `StructureDecoder.ToJToken`, `OpcUaValueEncoder.TryEncode` (Task 1).
- Produces:
```csharp
namespace StatePipes.OpcUaServer.Values;
internal static class ValueShaper
{
    public static JToken ToOpcShape(JToken? serviceValue, MappedType type, AddressSpaceModel model);   // service JSON -> OPC-shaped JSON
    public static JToken FromOpcShape(JToken? opcValue, MappedType type, AddressSpaceModel model);     // inverse, for commands
}
internal sealed class StructureCodec
{
    /// Layouts for every declared structure; binary encoding ids are ns=<namespaceIndex>;s=DataTypes.<FullName>.Binary.
    public static StructureCodec Build(AddressSpaceModel model, ushort namespaceIndex);
    public StructureLayout Layout(string structureFullName);
}
internal sealed record VariableUpdate(string Path, Variant Value);
internal sealed class EventValueMapper(AddressSpaceModel model, StructureCodec codec)
{
    /// False when the body is not a JSON object; extra properties are ignored, missing ones map to null.
    public bool TryMap(string eventTypeFullName, byte[] body, DateTime receivedUtc, ulong receivedCount, out IReadOnlyList<VariableUpdate> updates);
}
```
`StructureCodec` lays out enum fields as `BuiltInType.Int32`, JSON-string fields as `String`, Duration and decimal as `Double`, DateTimeOffset as `DateTime`. `TryMap` emits, for each field: the leaf value; for a structure field, the structure `ExtensionObject` (via `StructureEncoder.TryEncode` on the OPC-shaped JSON) **and** every descendant leaf; plus `LastReceived = receivedUtc`, `ReceivedCount = receivedCount`, `Raw = body as string`. Null values are `Variant.Null`.

- [ ] **Step 1: Write the failing tests** (model from Task 3's `PumpStatusEvent`, `StructureCodec.Build(model, 2)`):
  - `Leaves_AreMapped` — `Running=true` → `Variant(true)`; `Uptime "00:00:01.5"` → `1500.0`; `Cost 12.5m` → `12.5`; `At "2026-12-03T10:00:00+02:00"` → `DateTime 08:00 UTC`; `Alarm null` → `Variant.Null`.
  - `Structure_EmitsExtensionObjectAndChildren` — `Speed {Value: 3.0, Units: "rpm"}` → update at `….Speed` holding an `ExtensionObject` whose `TypeId` is `DataTypes.…Measurement.Binary` and that `StructureDecoder.ToJToken` turns back into `{Value:3.0, Units:"rpm"}`; updates at `….Speed.Value = 3.0` and `….Speed.Units = "rpm"`.
  - `NullStructure_NullsStructureAndLeaves` — `Speed: null` → `….Speed`, `….Speed.Value`, `….Speed.Units` all `Variant.Null`.
  - `StructureArray_IsOneArrayVariable` — `History` of two → one update, an `ExtensionObject[]` of length 2.
  - `JsonStringField_HoldsJson` — `Counters {"a":1}` → `String` `{"a":1}`.
  - `Extras_AreSet` — `LastReceived`, `ReceivedCount`, `Raw` equal the arguments and the body text.
  - `VersionSkew_ExtraAndMissingProperties` (Review Focus 1) — body with an extra `"NewField": 1` and no `Cost` → `TryMap` true, `Cost` is `Variant.Null`, no update for `NewField`.
  - `EnumOnTheWire` (Review Focus 3) — `Mode: 2` → `Int32 2`; `Mode: "Manual"` → `Int32 2`; `Mode: 7` → `Int32 7`.
  - `NotAnObject_ReturnsFalse` — body `[1,2]` and body `not json` → false.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.EventValueMapperTest"`. Expected: FAIL.
- [ ] **Step 3: Implement** `ValueShaper` (TimeSpan via `TimeSpan.Parse(…, CultureInfo.InvariantCulture)` ↔ `TotalMilliseconds`; enum name → value from the model's `DeclaredEnumeration`; JSON-string fields ↔ `JToken.ToString(Formatting.None)`), `StructureCodec.Build`, `EventValueMapper.TryMap`.
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** — `feat(opcuaserver): map event JSON to variable updates`.

---

### Task 6: `CommandEncoder`

**Files:**
- Create: `StatePipes.OpcUaServer/Values/CommandEncoder.cs`
- Test: `StatePipes.Test/OpcUaServer/CommandEncoderTest.cs`

**Interfaces:**
- Consumes: `AddressSpaceModel.CommandArguments`, `StructureCodec.Layout`, `ValueShaper.FromOpcShape` (Task 5), `StructureDecoder.ToJToken`, `OpcUaValueMapper.ToJToken` (Task 1).
- Produces:
```csharp
internal sealed class CommandEncoder(AddressSpaceModel model, StructureCodec codec)
{
    /// Good with the command's UTF-8 JSON body; Bad_InvalidArgument when any argument does not fit its field.
    public StatusCode TryEncode(string commandTypeFullName, IList<Variant> inputArguments, out byte[] body);
}
```

- [ ] **Step 1: Write the failing tests** (model from Task 3's `SetSpeedCommand`/`StopCommand`):
  - `StructureAndDuration_EncodeToServiceJson` — args `[ExtensionObject Measurement{3.0,"rpm"}, 1500.0]` → body JSON `{"Speed":{"Value":3.0,"Units":"rpm"},"Ramp":"00:00:01.5000000"}` (compare as `JToken.DeepEquals`); and `JsonUtility.GetObjectFromJson(body, typeof(SetSpeedCommand))` round-trips to an equal record.
  - `NoArguments_EncodesEmptyObject` — `StopCommand`, `[]` → `{}`.
  - `NullNullableStructure_IsJsonNull` — a command with a `Measurement?` argument given `Variant.Null` → `"Speed": null`.
  - `WrongType_IsInvalidArgument` — `Ramp` given a `String` → `StatusCodes.BadInvalidArgument`.
  - `WrongStructure_IsInvalidArgument` — `Speed` given an `ExtensionObject` of another type id → `BadInvalidArgument`.
  - `Enum_EncodesAsInteger` — a command with a `PumpMode` argument given `Int32 1` → `"Mode": 1`.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.CommandEncoderTest"`. Expected: FAIL.
- [ ] **Step 3: Implement `TryEncode`.** Structure arguments: check `ExtensionObject.TypeId` equals the layout's binary encoding id, then `StructureDecoder.ToJToken` (a JSON null result means the body did not match → `BadInvalidArgument`) and `ValueShaper.FromOpcShape`.
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** — `feat(opcuaserver): encode method arguments as commands`.

---

### Task 7: `ServiceClient`

**Files:**
- Create: `StatePipes.OpcUaServer/ServiceClient.cs`
- Test: `StatePipes.Test/OpcUaServer/ServiceClientTest.cs`, `StatePipes.Test/OpcUaServer/FakeServiceChannel.cs`

**Interfaces:**
- Consumes: `ISimpleConnectionChannel`, `SimpleConnectionChannelFactory`, `SimpleMessageReceived` (Task 1); `BusConfig`, `JsonUtility`, `HeartbeatEvent`, `TransportConstants.HeartbeatIntervalMilliseconds`.
- Produces:
```csharp
internal delegate ISimpleConnectionChannel ChannelFactory(BusConfig busConfig, Action<ISimpleConnectionChannel>? configureBuses, CancellationToken ct);
internal sealed class ServiceClient(BusConfig busConfig, TimeSpan heartbeatTimeout, TimeProvider time, ChannelFactory? channelFactory = null) : IDisposable
{
    /// Every event and response except HeartbeatEvent: (type full name = routing key, body, received UTC). Raised on the
    /// transport thread: handlers must only enqueue.
    public Action<string, byte[], DateTime>? OnMessage { get; set; }
    /// Raised when IsConnected changes.
    public Action<bool>? OnConnectedChanged { get; set; }
    public bool IsConnected { get; }               // channel open AND a heartbeat within heartbeatTimeout
    public DateTime? LastHeartbeatUtc { get; }
    public Task RunAsync(CancellationToken ct);    // creates the channel (retrying), re-checks liveness every heartbeat interval
    public bool TrySend(string commandTypeFullName, byte[] body);   // false when not open; never blocks
}
```
Buses, as `SimpleStatePipesProxy.ConfigureBuses` does: events on `busConfig.EventExchangeName` with `DefaultRoutingKeys`, responses on `busConfig.ResponseExchangeName` (auto-delete), commands on `busConfig.CommandExchangeName`. Sends carry reply-to `UTF8(JsonUtility.GetJsonStringForObject(busConfig, true))`, as the bridge's `_ownReplyTo`. The channel is created once and recovers by itself (it re-runs `configureBuses`), as in `OpcUaBridgeService.MaintainBrokerConnectionAsync`.

- [ ] **Step 1: Write `FakeServiceChannel`** (like `FakeConnectionChannel` in `OpcUaBridgeMonitorTest.cs`) that records `Sent`, keeps the Event and Response consumers, and has `DeliverEvent(string type, object message)` and `DeliverResponse(string type, object message)` that serialize with `JsonUtility.GetJsonStringForObject(message, true)`; plus `Open` settable.
- [ ] **Step 2: Write the failing tests** with a `FakeTimeProvider`:
  - `Heartbeat_MakesConnected_TimeoutDisconnects` — deliver `HeartbeatEvent(1)` → `IsConnected`, `OnConnectedChanged(true)` once; advance 3.1 s with no heartbeat → `OnConnectedChanged(false)`, `IsConnected == false`.
  - `ChannelClosed_Disconnects` — `Open = false` → false within one check.
  - `Heartbeat_IsNotForwarded_OtherEventsAre` — heartbeat not passed to `OnMessage`; a `PumpStatusEvent` event and a response both are, with type name and body.
  - `TrySend_PublishesToCommandExchange_WithOwnReplyTo` — routing key is the type name, exchange is `CommandExchangeName`, reply-to deserializes to a `BusConfig` equal to the client's.
  - `TrySend_WhenClosed_ReturnsFalse`.
- [ ] **Step 3: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ServiceClientTest"`. Expected: FAIL.
- [ ] **Step 4: Implement `ServiceClient`.** Liveness uses `time.GetUtcNow()`; the check loop uses `Task.Delay(TimeSpan.FromMilliseconds(TransportConstants.HeartbeatIntervalMilliseconds), time, ct)`.
- [ ] **Step 5: Run.** Expected: PASS.
- [ ] **Step 6: Commit** — `feat(opcuaserver): StatePipes service client`.

---

### Task 8: `ServerHost`, `StatePipesOpcUaServer` and `ServiceNodeManager` (nodes, DataTypes, security)

**Files:**
- Create: `StatePipes.OpcUaServer/Server/StatePipesOpcUaServer.cs`, `Server/ServerHost.cs`, `Server/ServiceNodeManager.cs`
- Test: `StatePipes.Test/OpcUaServer/ServerFixture.cs`, `StatePipes.Test/OpcUaServer/TestClient.cs`, `StatePipes.Test/OpcUaServer/ServiceNodeManagerTest.cs`

**Interfaces:**
- Consumes: `ServerSettings` (Task 2), model types (Task 3), `ModelDiff` (Task 4), `StructureCodec`, `VariableUpdate` (Task 5).
- Produces:
```csharp
namespace StatePipes.OpcUaServer.Server;
internal sealed class StatePipesOpcUaServer(ITelemetryContext telemetry, ServerSettings settings) : StandardServer
{
    public ServiceNodeManager? NodeManager { get; }
}
internal static class ServerHost
{
    public static Task<StatePipesOpcUaServer> StartAsync(ServerSettings settings, ITelemetryContext telemetry, CancellationToken ct);
}
internal enum QualityScope { All, EventsOnly }   // All = StateMachines and Events
internal sealed class ServiceNodeManager : CustomNodeManager2
{
    public ServiceNodeManager(IServerInternal server, ApplicationConfiguration configuration, ServerSettings settings);
    /// Called for each method call with the command type and the arguments; returns the call's status. Must not block.
    public Func<string, IList<Variant>, StatusCode>? OnCommand { get; set; }
    public void SetStatus(bool connected, DateTime? lastHeartbeat, DateTime? discoveredAt, ulong decodeErrors);
    /// First model: create everything. Later: apply the diff (kept nodes untouched) and raise GeneralModelChangeEvent on the service folder.
    public StructureCodec ApplyModel(AddressSpaceModel model, ModelDiff? diff);
    public void ApplyUpdates(IReadOnlyList<VariableUpdate> updates, DateTime sourceTimestamp);   // one lock, one ClearChangeMasks pass
    public void SetStateMachine(string machineName, string state, bool countTransition, DateTime timestamp);
    public void SetQuality(StatusCode code, QualityScope scope);
}
```
Tree per the spec: `Objects/<EXCHANGE>/{Status,StateMachines,Events,Commands}`; `Status/` variables `Connected` (Boolean), `LastHeartbeat`, `DiscoveredAt` (DateTime), `DecodeErrors` (UInt64), always `Good`; variables start null with `Bad_WaitingForInitialData`; everything read-only except methods. DataTypes follow `OpcUaServer/PlcNodeManager.cs` `CreateStructureDataType` and `CreateBinaryTypeDictionary` (StructureDefinition **and** a binary type dictionary, so pre-1.04 clients can decode too); enumerations get an `EnumDefinition` and an `EnumValues` property. Methods are components of the `Commands` object with `InputArguments` from `FieldModel`s; each call invokes `OnCommand`. Endpoints: `Basic256Sha256` Sign and SignAndEncrypt, plus `None` only if `AllowInsecure`; user tokens: `Anonymous` only if `AllowAnonymous`, `UserName` when `UserName` is set (validated in `SessionManager.ImpersonateUser`, rejecting with `BadUserAccessDenied`); `AutoAcceptUntrustedCertificates = settings.AutoAcceptUntrusted`; PKI under `settings.PkiPath`; no LDS registration (`MaxRegistrationInterval = 0`). Endpoint URL `opc.tcp://{HostName}:{Port}/StatePipes`.

- [ ] **Step 1: Write `ServerFixture`** (modeled on `StatePipes.Test/OpcUaBridge/PlcServerFixture.cs`): starts `ServerHost` on a free port with a temp PKI, `AutoAcceptUntrusted = true`, configurable `AllowInsecure/AllowAnonymous/UserName/Password`; exposes `NodeManager`, `NamespaceIndex`, `NodeId Node(string path)`. Write `TestClient` (modeled on the bridge's `OpcUaClient.ConnectAsync`, using `Opc.Ua.Client`) with `ConnectAsync(endpoint, securityMode, IUserIdentity?)`, `ReadAsync(NodeId) → DataValue`, `BrowseNamesAsync(NodeId)`, `CallAsync(objectId, methodId, params Variant[]) → StatusCode`, `SubscribeAsync(NodeId, Action<DataValue>)`, `ReadDataTypeDefinitionAsync(NodeId)`.
- [ ] **Step 2: Write the failing tests** (spec scenarios 1, 2 and 10, plus node manager behavior):
  - `Startup_OnlyStatus_NotConnected` (scenario 1) — before `ApplyModel`: browsing the service folder gives `Status, StateMachines, Events, Commands` with the last three empty; `Status/Connected` reads `false`, `Good`.
  - `ApplyModel_CreatesNodesAndDataTypes` (scenario 2) — after `ApplyModel(PumpStatusEvent + SetSpeedCommand model, null)`: every `NodeSpec.Path` resolves; `DataTypes.…Measurement` has a `StructureDefinition` with fields `Value: Double`, `Units: String`; `DataTypes.…PumpMode` has an `EnumDefinition`; `Events.….Running` reads null with `Bad_WaitingForInitialData`.
  - `ApplyUpdates_IsAtomic` (spec scenario 3, node level) — subscribe to `….Speed` and `….Speed.Value`; apply one batch; both notifications carry the same `SourceTimestamp`; `Speed.Value` equals the value inside the structure.
  - `SetStateMachine_TracksTransitions` (scenario 4, node level) — `SetStateMachine("Pump","Idle",false,t1)` then `("Pump","Running",true,t2)` → `CurrentState "Running"`, `PreviousState "Idle"`, `TransitionCount 1`, `LastTransition t2`.
  - `MethodCall_InvokesOnCommand` — `OnCommand` returns `Good`; calling `Commands.<SetSpeedCommand>` with a `Measurement` `ExtensionObject` and `1500.0` passes the type name and both arguments; returning `BadCommunicationError` from `OnCommand` makes the call return it.
  - `SetQuality_EventsOnly_LeavesStateMachines` — after values, `SetQuality(UncertainLastUsableValue, EventsOnly)` changes event variables' status and keeps their values; state machine variables keep `Good`.
  - `Security_Defaults_RefuseAnonymousAndNone` (scenario 10) — anonymous session over `SignAndEncrypt` → `BadIdentityTokenInvalid`/`BadIdentityTokenRejected`; endpoint list has no `None`; with `AllowInsecure` and `AllowAnonymous` both succeed; with `UserName=u, Password=p` the wrong password is refused and the right one accepted.
- [ ] **Step 3: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ServiceNodeManagerTest"`. Expected: FAIL.
- [ ] **Step 4: Implement** `StatePipesOpcUaServer` (node manager factory as `OpcUaServer/PlcServer.cs`; `ServerProperties` with manufacturer `StatePipes`, product `StatePipes.OpcUaServer`), `ServerHost.StartAsync` (configuration as `OpcUaServer/PlcServerHost.cs` with the settings above), `ServiceNodeManager`. Diff application in `ApplyModel`: delete removed nodes (children first) with `DeleteNode`, create added, delete-then-create replaced, likewise DataTypes; raise `GeneralModelChangeEventState` on the service folder with one `ModelChangeStructureDataType` per changed node.
- [ ] **Step 5: Run.** Expected: PASS.
- [ ] **Step 6: Commit** — `feat(opcuaserver): OPC UA server and service node manager`.

---

### Task 9: `ServiceBinding` — discovery, events, state and commands

**Files:**
- Create: `StatePipes.OpcUaServer/ServiceBinding.cs`
- Test: `StatePipes.Test/OpcUaServer/ServiceBindingTest.cs`

**Interfaces:**
- Consumes: `ServerSettings` (2), `AddressSpaceModel` (3), `ModelDiff` (4), `EventValueMapper`, `StructureCodec` (5), `CommandEncoder` (6), `ServiceClient` (7), `ServiceNodeManager` (8); `SelfDescriptionEvent`, `AllStateStatusEvent`, `StateStatusEvent`, `GetSelfDescriptionCommand`, `GetAllStateMachineStatusCommand` from `StatePipes.Messages`.
- Produces:
```csharp
internal sealed class ServiceBinding(ServerSettings settings, ServiceClient client, ServiceNodeManager nodes, TimeProvider time)
{
    public Task RunAsync(CancellationToken ct);   // runs the client, the single update consumer and the discovery timer
}
```
Behavior (spec Data flow): client callbacks write `(type, body, received)` or `ConnectedChanged` items into one unbounded `Channel`; one consumer applies them in order. `SelfDescriptionEvent` → `AddressSpaceModel.Build` → first time `ApplyModel(model, null)`, later `ModelDiff.Between`; rebuild `EventValueMapper`/`CommandEncoder` from the returned codec; set `DiscoveredAt`; then `TrySend(GetAllStateMachineStatusCommand)`. `AllStateStatusEvent` → `SetStateMachine(…, countTransition: false, …)` per entry. `StateStatusEvent` → `SetStateMachine(…, countTransition: true, …)`. A known event type → `EventValueMapper.TryMap` (per-type receive counter kept here) → `ApplyUpdates`; failure → `DecodeErrors++`. An unknown non-framework event type → request discovery. `OnCommand` → `!client.IsConnected` ? `BadCommunicationError` : `CommandEncoder.TryEncode` → `client.TrySend` ? `Good` : `BadCommunicationError`. Discovery requests are coalesced: at most one `GetSelfDescriptionCommand` per `ReconnectDelay` until a `SelfDescriptionEvent` arrives. `Status/` is refreshed on every heartbeat change and discovery.

- [ ] **Step 1: Write the failing tests** (a `ServerFixture` + `FakeServiceChannel` + `FakeTimeProvider`; the fake "service" answers by `DeliverResponse`):
  - `Discovery_BuildsAddressSpace` — on first heartbeat the binding sends `GetSelfDescriptionCommand`; deliver a `SelfDescriptionEvent` for `PumpStatusEvent` + `SetSpeedCommand` → nodes exist, `Connected` true, `DiscoveredAt` set, and `GetAllStateMachineStatusCommand` was sent.
  - `Event_UpdatesVariables` (scenario 3, end to end) — deliver a `PumpStatusEvent` → a subscribed client sees `Speed` and `Speed.Value` with one source timestamp; `ReceivedCount 1`.
  - `StateStatus_UpdatesStateMachine` (scenario 4) — `AllStateStatusEvent([Pump: Idle])` then `StateStatusEvent(Pump, Running)` → `CurrentState Running`, `PreviousState Idle`, `TransitionCount 1`.
  - `MethodCall_PublishesCommand` (scenario 5) — calling `SetSpeedCommand` returns `Good`; the channel's last `Sent` has routing key `…SetSpeedCommand`, exchange `settings.BusConfig.CommandExchangeName` (`<EXCHANGE>.commands`), body equal to the Task 6 JSON, and the server's own reply-to.
  - `Response_UpdatesEvent` — a `PumpStatusEvent` delivered as a response updates the same variables.
  - `DecodeError_Counts` — an event body `[]` → `DecodeErrors 1`, variables unchanged.
  - `UnknownEvent_TriggersRediscovery` (scenario 9) — after discovery, deliver an event type not in the model → one new `GetSelfDescriptionCommand`.
  - `DiscoveryRequests_AreCoalesced` (Review Focus 2) — before any model, deliver 20 unknown events and advance less than 5 s → exactly one `GetSelfDescriptionCommand` sent; advance past 5 s with no answer → exactly one more.
  - `ServiceDownAtStartup` (Review Focus 5) — channel open, no heartbeats: `Connected` false, no `GetSelfDescriptionCommand` before the first heartbeat, method calls on a previously discovered model return `BadCommunicationError` without publishing.
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ServiceBindingTest"`. Expected: FAIL.
- [ ] **Step 3: Implement `ServiceBinding`.**
- [ ] **Step 4: Run.** Expected: PASS.
- [ ] **Step 5: Commit** — `feat(opcuaserver): bind the service to the address space`.

---

### Task 10: Losing and regaining the service

**Files:**
- Modify: `StatePipes.OpcUaServer/ServiceBinding.cs`
- Test: `StatePipes.Test/OpcUaServer/ServiceBindingRecoveryTest.cs`

**Interfaces:**
- Consumes: Task 9's `ServiceBinding`; `ServiceNodeManager.SetQuality`, `ApplyModel(model, diff)`.
- Produces: no new public surface.

Behavior (spec "Losing the service" and "Rediscovery"): on `ConnectedChanged(false)` → `SetQuality(BadCommunicationError, All)`, `Connected` false. On `ConnectedChanged(true)` after a loss → request discovery; on the answer, an empty diff → `TrySend(GetAllStateMachineStatusCommand)` and `SetQuality(UncertainLastUsableValue, EventsOnly)` (state machines return to `Good` when `AllStateStatusEvent` arrives; each event variable to `Good` with its next event); a non-empty diff → `ApplyModel(next, diff)` then the same as unchanged.

- [ ] **Step 1: Write the failing tests:**
  - `HeartbeatTimeout_MarksBad_MethodsFailFast` (scenario 6) — after discovery and one event, advance 3.1 s → event and state variables `Bad_CommunicationError` keeping their values; a method call returns `BadCommunicationError` and nothing is sent.
  - `Reconnect_Unchanged_RefreshesState_EventsUncertain` (scenario 7) — heartbeat returns, same `SelfDescriptionEvent` answered → state variables `Good` after `AllStateStatusEvent`; event variables `Uncertain_LastUsableValue` until the next `PumpStatusEvent`, then `Good`.
  - `Reconnect_Changed_AppliesDiff_KeepsSubscriptions` (scenario 8) — a client subscribes to `….Running`; answer with a description where `PumpStatusEvent` gains a field and `SetSpeedCommand` is removed → the subscription on `Running` still delivers the next value; the new field's variable exists; `Commands.<SetSpeedCommand>` is gone; a `GeneralModelChangeEvent` was raised on the service folder (subscribe to events on it before the change).
- [ ] **Step 2: Run** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer.ServiceBindingRecoveryTest"`. Expected: FAIL.
- [ ] **Step 3: Implement** the loss and rediscovery handling in `ServiceBinding`.
- [ ] **Step 4: Run all of the new tests:** `--filter "FullyQualifiedName~StatePipes.Test.OpcUaServer"`. Expected: PASS.
- [ ] **Step 5: Commit** — `feat(opcuaserver): connection loss and rediscovery`.

---

### Task 11: Host, Docker, release and docs

**Files:**
- Create/replace: `StatePipes.OpcUaServer/Program.cs`, `StatePipes.OpcUaServer/ServiceWorker.cs`, `StatePipes.OpcUaServer/Dockerfile`, `StatePipes.OpcUaServer/appsettings.json`, `StatePipes.OpcUaServer/README.md`
- Modify: `.github/workflows/release.yml`, `docs/DeveloperGuide.md`, `CLAUDE.md`

**Interfaces:**
- Consumes: `ServerSettings.Load`, `ServerHost.StartAsync`, `ServiceClient`, `ServiceBinding`.

- [ ] **Step 1: `Program.cs` and `ServiceWorker`** as the bridge's (`Worker.InitializeProcessLevelServices(args)`, Windows service when not Linux, `AddHostedService<ServiceWorker>()`). `ServiceWorker.ExecuteAsync`: log version, `ServerSettings.Load()` (log and rethrow on error), `ServerHost.StartAsync` (on failure log and `Environment.Exit(1)` so the container restarts — spec Error handling), then `new ServiceBinding(settings, new ServiceClient(settings.BusConfig, settings.HeartbeatTimeout, TimeProvider.System), server.NodeManager!, TimeProvider.System).RunAsync(stoppingToken)`.
- [ ] **Step 2: Dockerfile** from the bridge's, for `StatePipes.OpcUaServer` (restore copies the `StatePipes`, `StatePipes.OpcUa.Common` and server csprojs), `EXPOSE 4840`, `ENV OPCUA_PKI_PATH=/pki`, `VOLUME /pki`, directories under `/usr/share/StatePipes/StatePipes.OpcUaServer/{Config,Log,Certs}`.
- [ ] **Step 3: Verify the image builds:** `docker build -f StatePipes.OpcUaServer/Dockerfile -t statepipesopcuaserver:local .`. Expected: success. (Skip with a note if Docker is unavailable.)
- [ ] **Step 4: `release.yml`** — add a `Build & push bigfish88/statepipesopcuaserver` step mirroring the bridge's (tags `v${{ env.VERSION }}` and `latest`), and add the image to the header comment's list (step 4 of the header).
- [ ] **Step 5: Docs.** `docs/DeveloperGuide.md`: a `### StatePipes.OpcUaServer: bigfish88/statepipesopcuaserver` section after the bridge's: what it does (one paragraph), the settings table from the spec, a `docker run` example (`-p 4840:4840`, Certs and `pki` volumes, `BROKER`/`EXCHANGE`), and a link to the README. `StatePipes.OpcUaServer/README.md`: the address-space tree, the type-mapping table, quality codes, method results, and connecting Ignition (OPC UA connection, trusting the server certificate, `system.opcua.callMethod` usage per Task 0's finding). `CLAUDE.md`: add `StatePipes.OpcUaServer` to the Docker-hosted tools in "Tooling projects" and `StatePipes.OpcUa.Common` as the shared library.
- [ ] **Step 6: Build and run all unit tests:** `dotnet build StatePipes.slnx` and `dotnet test StatePipes.Test/StatePipes.Test.csproj --settings Tests.runsettings --filter "TestCategory=Unit"`. Expected: 0 errors, all pass.
- [ ] **Step 7: Commit** — `feat(opcuaserver): host, Docker image, release and docs`.

---

### Task 12: Integration test

**Files:**
- Create: `StatePipes.Test/OpcUaServer/OpcUaServerIntegrationTest.cs`

**Interfaces:**
- Consumes: everything above; `StatePipesService(string name, ServiceConfiguration, IStatePipesProxyFactory? parentProxyFactory = null, bool remoteAccess = true)` (internal, visible to the test project) and `ServiceConfiguration(BusConfig, string assemblyName, string containerSetupTypeName, …, ServiceArgs)` to host a real service in the test process. No existing test hosts a service on a broker; this one is the first.

- [ ] **Step 1: Write the test service** in `StatePipes.Test/OpcUaServer/IntegrationService/`: a state machine `ITestPumpMachine` with `IdleState` (first state) → `RunningState` on a public `StartPumpCommand`, `RunningState.OnEntry` publishing a public `PumpRunningEvent(int Speed)` with `Speed = 42`, and its `IContainerSetup`, following `docs/DeveloperGuide.md` (states, `[PermitIf]`, container setup).
- [ ] **Step 2: Write the test** `[TestCategory(TestCategories.Integration)]` `CommandRoundTrip_ShowsEventAndStateChange`: broker from env `STATEPIPES_TEST_BROKER` (default `amqps://amqp09-broker/VirtualHardware`, cert `amqpuser.amqp09-broker.client.p12`, password file `CommonPassword.txt`, as in the DeveloperGuide examples), `Assert.Inconclusive` when it is unreachable; host the service with exchange `StatePipes.Test.OpcUaServer.<random>`, start `ServerHost` + `ServiceBinding` against the same broker, connect `TestClient`, wait up to 10 s for `Connected`, call `Commands.<StartPumpCommand>` → within 5 s `StateMachines/<machine>/CurrentState == "RunningState"` (the state name as `StateStatusEvent` reports it) and `Events.<PumpRunningEvent>.Speed == 42`.
- [ ] **Step 3: Run it** with the broker up: `dotnet test … --filter "FullyQualifiedName~OpcUaServerIntegrationTest"`. Expected: PASS. (Not run in CI.)
- [ ] **Step 4: Run `dotnet format`**, then commit — `test(opcuaserver): integration round trip`.

---

### Task 13: Manual acceptance (human)

- [ ] Run the image against a real service; in Ignition 8.3 add an OPC UA connection with `Basic256Sha256`/`SignAndEncrypt`, trust the certificates both ways, browse `<EXCHANGE>`, create tags from `StateMachines/*/CurrentState` and some event leaves, and call a command from a Perspective button script. Record the outcome in the README's Ignition section.
