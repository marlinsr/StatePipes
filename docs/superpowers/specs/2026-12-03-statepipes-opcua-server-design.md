# StatePipes OPC UA Server — Design

**Date:** 2026-12-03
**Branch:** `docs/opcua-server-spec`
**Component:** `StatePipes.OpcUaServer` (new project), with tests in `StatePipes.Test/OpcUaServer`

## Goal

Present one StatePipes service as an OPC UA server, so any OPC UA client (Ignition, Kepware, AVEVA, WinCC) can
browse it, read its state machines' current states, receive its events' latest values and send it commands,
with no code on the client side. The server discovers the service at startup through its self-description, so
nothing about the service is configured by hand.

It is the mirror of `StatePipes.OpcUaBridge`: the bridge presents an OPC UA server as a StatePipes service; this
presents a StatePipes service as an OPC UA server.

Success: Ignition 8.3 connects with its standard OPC UA client (no module), browses the service, shows state and
event fields as tags, and calls a command from a Perspective button.

## Requirements (as agreed)

1. One server serves exactly one StatePipes service, named by `EXCHANGE`. Several services means several
   containers.
2. Discovery is dynamic: on startup, and whenever the service comes back after an outage, the server sends
   `GetSelfDescriptionCommand` and builds its address space from the `SelfDescriptionEvent`.
3. Every public command becomes an OPC UA **method**. Methods only: there is no writable-variable or `Execute`
   handshake form.
4. A method's input arguments are the command's top-level fields. A value-object field is an argument of a
   **Structure DataType declared in the server's namespace**; an enum field is an argument of a declared
   **Enumeration DataType**.
5. A method returns as soon as the command is published. It has no output arguments and never waits for the
   service.
6. Every public event becomes an object of **variables** holding its latest values. Events are not raised as
   OPC UA events.
7. A value-object field of an event is a variable whose DataType is the declared Structure, with one child
   variable per member field, recursively (the `Server/ServerStatus` pattern). An event updates a structure
   variable and all its children atomically, with one source timestamp.
8. Each state machine has `CurrentState`, `PreviousState`, `TransitionCount` and `LastTransition`, so a client
   whose subscription merged a burst of transitions can tell that it missed some.
9. Broker or service loss is shown as quality (`Bad_CommunicationError`), never as a value, and method calls fail
   fast while the service is unreachable.
10. NodeIds are stable across restarts and rediscovery. A redeployed service whose self-description changed is
    reconciled by diff, so clients' subscriptions on unchanged nodes keep working.
11. The server speaks the StatePipes wire protocol directly over BrokerProxy's `ISimpleConnectionChannel`, like
    the bridge, because the message types exist only at runtime. RabbitMQ and Kafka (`ssl://`) are both
    supported.
12. Secure by default: no `None` security policy and no anonymous sessions unless configured.

## Non-goals

- Several services per server.
- The writable-variables-plus-`Execute` handshake for commands.
- Raising StatePipes events as OPC UA events (a possible follow-up once Ignition's support for OPC UA event
  sources is confirmed).
- Workflows: their many instances keyed by `CorrelationId` do not fit a fixed tree. Their public events still
  appear as ordinary events.
- Method output arguments, or waiting for a response.
- Passing the OPC UA user's identity on to the service. The server sends commands under its own broker
  certificate; identity propagation waits for the Keycloak authorization work.
- More than one username/password user.
- Responses the service sends to other clients. StatePipes routes a response only to its sender, so only
  responses to this server's own commands are seen.
- The PackML demo (a separate follow-up).

## Address space

### Namespace and NodeIds

- Namespace URI: `urn:statepipes:<EXCHANGE>`.
- NodeIds are strings built from paths: `ns=<n>;s=<path>`, for example
  `Events.Acme.Pumps.PumpStatusEvent.Speed.Value`. Paths are built from type full names and field names, never
  from anything assigned at runtime, so they are the same after a restart or rediscovery.
- DataType NodeIds: `DataTypes.<TypeFullName>`; their binary encoding nodes `DataTypes.<TypeFullName>.Binary`.
- Browse and display names use the short type name; when two types in the same folder share a short name, both
  use their full name.

### Tree

```
Objects/
  <EXCHANGE>/
    Status/
      Connected        Boolean   broker connected AND a heartbeat within HEARTBEAT_TIMEOUT
      LastHeartbeat    DateTime
      DiscoveredAt     DateTime
      DecodeErrors     UInt64    events whose JSON did not match the model
    StateMachines/
      <MachineName>/
        CurrentState     String
        PreviousState    String
        TransitionCount  UInt64
        LastTransition   DateTime
    Events/
      <EventName>/
        <field>          one variable per field (see type mapping)
        LastReceived     DateTime
        ReceivedCount    UInt64
        Raw              String    the event's whole JSON
    Commands/
      <CommandName>(args)   method; one input argument per top-level field
  (DataTypes are declared under the standard Types/DataTypes/BaseDataType/Structure and .../Enumeration)
```

- Machine names come from `AllStateStatusEvent` at startup and from `StateStatusEvent` afterwards. A machine
  name not seen before gets its nodes created when its first status arrives.
- Framework messages are consumed by the server and never appear under `Events/` or `Commands/`:
  `GetSelfDescriptionCommand`, `SelfDescriptionEvent`, `HeartbeatEvent`, `GetAllStateMachineStatusCommand`,
  `AllStateStatusEvent`, `StateStatusEvent`, `GetCurrentStatusCommand`, `GetLogLevelCommand`,
  `SetLogLevelCommand`, `LogLevelEvent`, `GetLogFileTailCommand`, `LogFileTailEvent`,
  `GetAllStateMachineDiagramsCommand`, `StateMachineDiagramsEvent`, `GetWorkflowDiagramsCommand`,
  `WorkflowDiagramsEvent`, `GetAllStatePipesProxyStatusCommand`, `AllStatePipesProxyStatusEvent`. The list is
  every type in the `StatePipes.Messages` namespace, so a framework message added later is excluded
  automatically.
- Everything except the methods under `Commands/` is read-only.

### Type mapping

| .NET | OPC UA |
|---|---|
| `bool`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`, `string`, `Guid` | the matching built-in type |
| `DateTime`, `DateTimeOffset` | `DateTime`, in UTC |
| `TimeSpan` | `Duration` (milliseconds, a `Double`) |
| `decimal` | `Double`. Precision can be lost; documented. |
| `enum` | a declared Enumeration DataType with an `EnumDefinition` (names and values) |
| value object (a class or record with properties, from the self-description) | a declared Structure DataType with a `StructureDefinition`; its fields map by this same table, so structures nest |
| array or list of any of the above, including value objects | a one-dimensional array of the mapped type |
| nullable of any of the above | the same type; a null value is allowed |
| dictionary, multi-dimensional array, unresolvable generic, nesting deeper than 8 levels (which also stops recursive types) | `String` holding JSON |

Structures and enumerations are declared once per type and shared by events and command arguments.

### Event variables

- A primitive, enum, array or JSON-string field is one variable.
- A value-object field is a variable of its Structure DataType holding the whole value, with one child variable
  per member field, recursively.
- An array of value objects is one variable holding an array of the Structure, with no per-element children,
  because the element count changes from event to event.
- A null value object sets its structure variable and all its leaf children to null with `Good` quality.

### Methods

- One input argument per top-level command field, typed by the mapping table; value objects are passed as
  Structure arguments (`ExtensionObject`), arrays of value objects as arrays of them.
- A command with no fields is a method with no arguments.
- No output arguments.
- Result status:
  - `Good` when the command was published.
  - `Bad_CommunicationError` when `Connected` is false.
  - `Bad_InvalidArgument` when an argument cannot be encoded (wrong type, an `ExtensionObject` that is not the
    declared Structure, invalid JSON in a JSON-string argument).
- A null argument for a nullable field, including a nullable value object, is sent as JSON `null`.

### Values and quality

| Situation | Variables outside `Status/` |
|---|---|
| Before the first value arrives | null, `Bad_WaitingForInitialData` |
| Value received | the value, `Good` |
| Broker lost or no heartbeat within `HEARTBEAT_TIMEOUT` | last value, `Bad_CommunicationError` |
| Reconnected, same self-description | state machines refreshed to `Good` at once; event variables `Uncertain_LastUsableValue` until their next event |

`Status/` variables are always `Good`.

## Components

All in the new project `StatePipes.OpcUaServer`, referencing `StatePipes` and the OPC Foundation stack
(`OPCFoundation.NetStandard.Opc.Ua` 2.0.2, the version the repo already uses).

### `ServerSettings`
Reads every setting once at startup from an environment variable, falling back to a `--NAME=value` argument,
exactly as `BridgeSettings` does. See [Configuration](#configuration).

### `ServiceClient`
The StatePipes side. Connects over `ISimpleConnectionChannel` (BrokerProxy's `SimpleConnectionChannelFactory` by
default; tests substitute a factory, as the bridge's `ConnectionChannelFactory` delegate allows). It:
- creates its own response exchange or topic and sends with its own reply-to;
- subscribes to `HeartbeatEvent` and, after discovery, to every public event type;
- sends `GetSelfDescriptionCommand`, `GetAllStateMachineStatusCommand` and user commands (type name plus JSON
  body);
- tracks liveness from heartbeats using a `TimeProvider`, so tests drive time;
- reports everything through callbacks and never touches OPC UA. Its callbacks only enqueue; they never block the
  transport's receive thread.

### `AddressSpaceModel`
Pure logic, depending only on `StatePipes.Messages`. Built from a `TypeSerializationList` (and the settings'
command filter and read-only flag), it is an immutable tree of folders, variables and methods, each with its
path, OPC UA DataType and, for leaves, the JSON path it reads from; plus the declared DataTypes in dependency
order (enumerations first, then structures so that each comes after the structures it contains). It also offers
`Diff(other)`, returning the nodes and DataTypes kept, added, removed and replaced.

### `EventValueMapper`
Turns one event's JSON into the list of (node, value) updates for its variables, using the model: leaves,
structure values (built as `ExtensionObject`s of the declared type) and their children, arrays, nulls, and the
`LastReceived`/`ReceivedCount`/`Raw` variables. Fails (and the caller counts a decode error) when the JSON does
not match the model.

### `CommandEncoder`
Turns a method call's input arguments into the command's JSON, using the model: checks each argument's type,
decodes structure `ExtensionObject`s against the declared `StructureDefinition`, and maps nulls. The bridge's
`StructureLayout`, `StructureLayoutBuilder`, `StructureDecoder` and `StructureEncoder` already encode and decode
structures for PLC values; the implementation plan decides whether to move them (and the value encoders) into a
small shared library or link them, after reading them closely.

### `ServiceNodeManager`
A `CustomNodeManager2`. Creates the declared DataTypes (with `DataTypeDefinition` and binary encoding nodes) and
the nodes from a model; applies a batch of updates under its lock in one step with one source timestamp; sets
quality across the tree; applies a model diff; handles method calls by handing the arguments to
`CommandEncoder` and the JSON to `ServiceClient`.

### `ServerHost` and `ServiceWorker`
`ServerHost` configures and starts the `StandardServer` (endpoints, security, PKI, user validation), modeled on
`OpcUaServer/PlcServerHost.cs`. `ServiceWorker` is the hosted service that starts the server and the client and
connects them: it owns the single update queue (a `Channel`) and its one consumer, and runs discovery and
rediscovery.

## Data flow

### Startup
1. Load the settings; start the OPC UA server at once with only `<EXCHANGE>/Status/` (`Connected = false`), so
   clients can connect before the service is reachable.
2. `ServiceClient` connects to the broker, creates its response exchange or topic, and subscribes to
   `HeartbeatEvent`.
3. Send `GetSelfDescriptionCommand`, retrying every `RECONNECT_SECONDS` until a `SelfDescriptionEvent` arrives.
4. Build the `AddressSpaceModel`; `ServiceNodeManager` declares the DataTypes, then creates `StateMachines/`,
   `Events/` and `Commands/`. Set `DiscoveredAt`.
5. Subscribe to every public event type, then send `GetAllStateMachineStatusCommand`.
6. When a heartbeat has been seen and the model is built, set `Connected = true`.

### Events (service to OPC UA)
- The transport callback enqueues (type name, body, time received). The single consumer handles the queue in
  arrival order.
- A public event: `EventValueMapper` produces the updates; the node manager applies them as one batch.
- `StateStatusEvent`: `PreviousState` takes the old `CurrentState`, `CurrentState` the new state,
  `TransitionCount` is incremented, `LastTransition` set; created on the spot for a new machine name.
  `AllStateStatusEvent` sets `CurrentState` for every machine without counting a transition.
- Responses to this server's own commands arrive on its response exchange and are handled like events when their
  type is a known event type.
- `HeartbeatEvent` updates `LastHeartbeat` and liveness.
- An event type not in the model means the model is out of date: start rediscovery.
- JSON that does not match the model: log it, leave the event's variables unchanged, increment
  `Status/DecodeErrors`.

### Commands (OPC UA to service)
An OPC UA method call goes to `CommandEncoder`; on success, if `Connected`, `ServiceClient` publishes the command
with the server's reply-to and the call returns `Good`. The call never waits for the service.

### Losing the service
When the broker channel closes or no heartbeat arrives within `HEARTBEAT_TIMEOUT`: `Connected = false`, every
variable outside `Status/` goes to `Bad_CommunicationError` keeping its last value, and method calls return
`Bad_CommunicationError`. The client reconnects every `RECONNECT_SECONDS`.

### Rediscovery
When heartbeats return, or an unknown event type arrives, send `GetSelfDescriptionCommand` and compare the result
with the current model.
- **Unchanged:** send `GetAllStateMachineStatusCommand` (state machines return to `Good`); event variables go to
  `Uncertain_LastUsableValue` until their next event.
- **Changed:** build the new model and apply `Diff`: kept nodes and DataTypes stay (clients' monitored items on
  them keep working), added ones are created, removed ones deleted, ones whose type changed are replaced. Raise a
  `GeneralModelChangeEvent` on the service folder, set `DiscoveredAt`, then continue as for unchanged.

## Configuration

| Setting | Default | Meaning |
|---|---|---|
| `BROKER`, `EXCHANGE` | required | The service to serve. `ssl://` means Kafka, anything else RabbitMQ. |
| `CERTPATH`, `PWPATH` | none | Broker client certificate (`.p12`) and password file |
| `OPCUA_PORT` | `4840` | Port the server listens on |
| `OPCUA_HOSTNAME` | the machine's host name | Host name in the endpoint URL |
| `OPCUA_APPLICATION_NAME` | `StatePipes.OpcUaServer` | Application name; the application URI is `urn:statepipes:opcuaserver:<EXCHANGE>` |
| `OPCUA_PKI_PATH` | `<app>/pki` | Server certificate and trusted/rejected client certificates; mount a volume |
| `OPCUA_AUTO_ACCEPT_UNTRUSTED` | `false` | Trust any client certificate; development only |
| `OPCUA_ALLOW_INSECURE` | `false` | Also offer the `None` security policy |
| `OPCUA_ANONYMOUS` | `false` | Allow anonymous sessions |
| `OPCUA_USERNAME`, `OPCUA_PASSWORD` or `OPCUA_PASSWORD_PATH` | none | The one username/password user |
| `OPCUA_COMMAND_FILTER` | none (all public commands) | Regex on command full names; only matches become methods |
| `OPCUA_READ_ONLY` | `false` | Leave out `Commands/` |
| `HEARTBEAT_TIMEOUT_SECONDS` | `3` | No heartbeat for this long means the service is lost (three times the framework's 1-second `HeartbeatIntervalMilliseconds`, matching proxies) |
| `RECONNECT_SECONDS` | `5` | Delay between reconnect and rediscovery attempts |

## Security

- Endpoints offer `Basic256Sha256` with Sign and SignAndEncrypt; `None` only with `OPCUA_ALLOW_INSECURE`.
- Anonymous sessions are refused unless `OPCUA_ANONYMOUS`. A client needs a trusted certificate and, when
  configured, the username and password.
- All public commands are exposed by default, consistent with "visibility is routing": public commands are
  already the service's API on the broker. `OPCUA_COMMAND_FILTER` and `OPCUA_READ_ONLY` narrow it.

## Deployment

- New project `StatePipes.OpcUaServer` in `StatePipes.slnx`, targeting `net11.0` (Linux container like the
  bridge).
- `Dockerfile` modeled on the bridge's; exposes 4840. Volumes: broker certificates (read-only), `pki`, CA files.
- `.github/workflows/release.yml`: a build-and-push step for `bigfish88/statepipesopcuaserver`
  (`v<version>` and `latest`), and the header comment's image list updated.

## Error handling

- A self-description that cannot be turned into a model (e.g. a type referenced but missing from the
  `TypeRepo`): the offending type falls back to a JSON-string variable or argument, and the problem is logged.
  Discovery does not fail as a whole.
- An event that fails to map: logged, counted in `DecodeErrors`, variables unchanged.
- A method call that fails to encode: `Bad_InvalidArgument`, nothing published.
- A publish that throws: `Bad_CommunicationError`, logged.
- OPC UA server startup failure (port in use, PKI unreadable): logged, and the process exits non-zero so the
  container restarts.

## Testing

Tests go in `StatePipes.Test/OpcUaServer/`, following `StatePipes.Test/OpcUaBridge/`.

### Unit tests of the pure logic (`Unit`)
- `AddressSpaceModelTest`: tree from a self-description; framework messages excluded; stable NodeIds;
  short-name collisions; enumerations and structures declared in dependency order, including nested structures
  and arrays of structures; JSON-string fallbacks (dictionary, multi-dimensional array, generic, depth 8,
  recursive type); `OPCUA_COMMAND_FILTER`; `OPCUA_READ_ONLY`.
- `EventValueMapperTest`: primitives, enums, `TimeSpan`, `decimal`, nested structures (structure value plus
  children), arrays of structures, null value objects, JSON that does not match.
- `CommandEncoderTest`: arguments, including structure `ExtensionObject`s and arrays of them, to JSON; null
  nullable value object to `null`; bad arguments to `Bad_InvalidArgument`.
- `ModelDiffTest`: kept, added, removed and replaced nodes and DataTypes.
- `ServerSettingsTest`: defaults; environment variable over argument.

### Server tests in the test process (`Unit`)
A `ServerFixture` starts the server on a test port with a fake channel and a `FakeTimeProvider`; a real OPC UA
client session browses, reads, subscribes and calls methods.
1. Started before the service is reachable: only `Status/`, `Connected = false`.
2. Discovery: DataTypes and nodes match the model; a client reads each Structure's `StructureDefinition`.
3. An event updates a structure variable and its children atomically, with one source timestamp.
4. `StateStatusEvent` updates `CurrentState`, `PreviousState` and `TransitionCount`.
5. A method call publishes the right type name, JSON and reply-to, and returns `Good`.
6. Heartbeat timeout: variables `Bad_CommunicationError`, method calls fail fast.
7. Reconnect with an unchanged self-description: state refreshed, event variables `Uncertain_LastUsableValue`
   until their next event.
8. Redeploy with a changed self-description: a subscription on a kept node still delivers; added nodes appear,
   removed ones are gone, `GeneralModelChangeEvent` raised.
9. An unknown event type triggers rediscovery.
10. Security: anonymous and `None` refused by default, allowed when configured.

### Integration test (`Integration`, not in CI)
A real test service on RabbitMQ and the server pointed at it: a client calls a method, and the command's effect
appears as an event and a state change.

### Manual acceptance
1. **First, before building the rest:** declare one Structure, and call a method taking it from an Ignition
   script (`system.opcua.callMethod`). If Ignition cannot send a custom Structure argument, add a JSON-string
   form of structure arguments (see Open risks) before continuing.
2. Ignition 8.3 connects with its standard OPC UA client, browses the service, shows state and event leaves as
   tags, and calls a command from a Perspective button.

## Docs

- `docs/DeveloperGuide.md`: a `StatePipes.OpcUaServer: bigfish88/statepipesopcuaserver` section next to the
  bridge's, with the settings and a `docker run` example.
- `StatePipes.OpcUaServer/README.md`: the address space, the type mapping, quality codes, method results, and the
  steps to connect Ignition.
- `CLAUDE.md`: add the project to the tooling list.

## Open risks

- **Structure arguments from Ignition.** Reading structured types is broadly supported by OPC UA 1.04+ clients;
  whether Ignition can build a custom Structure `ExtensionObject` for `system.opcua.callMethod` is unconfirmed
  (and whether that function exists in this form is to be checked too). Manual acceptance step 1 settles it
  first. Fallback: also accept each structure argument as a JSON `String`, chosen per argument by its type.
- **Merged updates.** OPC UA subscriptions sample variables, so a fast burst of one event type can reach a client
  as its last value only. `TransitionCount` makes this visible for state; for events it is accepted for v1.
- **Model diff in the SDK.** Deleting and replacing nodes while clients hold monitored items needs care in
  `CustomNodeManager2`; scenario 8 tests it.
- **`decimal` precision.** Mapped to `Double`; values needing more than 15–17 significant digits lose precision.
