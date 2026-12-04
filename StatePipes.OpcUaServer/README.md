# StatePipes.OpcUaServer

A docker container that presents one StatePipes service as an OPC UA server.

On startup it sends the service a `GetSelfDescriptionCommand` and builds its address space from the answer: every
public event, state machine and public command of the service, with the service's value objects and enums declared as
OPC UA DataTypes. It then listens to the service's events and turns OPC UA method calls into commands. When the service
is redeployed with different messages, the server rediscovers it and changes only what changed.

One server serves one service (`EXCHANGE`). Run one container per service.

## Address space

Namespace URI `urn:statepipes:<EXCHANGE>`. NodeIds are strings built from type full names and field names, for example
`ns=2;s=Events.Acme.Pumps.PumpStatusEvent.Speed.Value`, so they are the same after a restart or a rediscovery.

```
Objects/
  <EXCHANGE>/
    Status/
      Connected        Boolean   broker connected AND a heartbeat within HEARTBEAT_TIMEOUT_SECONDS
      LastHeartbeat    DateTime
      DiscoveredAt     DateTime
      DecodeErrors     UInt64    events whose JSON did not match the address space
    StateMachines/
      <MachineName>/
        CurrentState     String
        PreviousState    String
        TransitionCount  UInt64
        LastTransition   DateTime
    Events/
      <EventName>/
        <field>          one variable per field
        LastReceived     DateTime
        ReceivedCount    UInt64
        Raw              String    the event's whole JSON
    Commands/
      <CommandName>(args)   method; one input argument per top-level field
```

- DataTypes are declared under `Types/DataTypes/BaseDataType/Structure` and `.../Enumeration`, with NodeIds
  `DataTypes.<TypeFullName>` (binary encodings `DataTypes.<TypeFullName>.Binary`). Each Structure has a
  `StructureDefinition`, and the namespace also has an OPC Binary type dictionary for clients older than OPC UA 1.04.
  Each Enumeration has an `EnumDefinition` and an `EnumValues` property.
- Browse names are the short type names; when two types in the same folder share one, both use their full names.
- A value-object field is a variable of its Structure holding the whole value, with one child variable per member,
  recursively. An array of value objects is one variable holding an array of the Structure, without children.
- An event field named `LastReceived`, `ReceivedCount` or `Raw` keeps its name; that event then has no server
  variable of the same name.
- `TransitionCount`, `PreviousState` and `LastTransition` change only on transitions the service broadcasts; re-reading
  the states after a (re)discovery does not count as one.
- Framework messages (everything in the `StatePipes.Messages` namespace) never appear under `Events/` or `Commands/`.
- Everything except the methods is read-only. `OPCUA_COMMAND_FILTER` narrows the methods; `OPCUA_READ_ONLY` removes them.
- When a rediscovery changes the address space, a `GeneralModelChangeEvent` is raised on the `<EXCHANGE>` folder.

## Type mapping

| .NET | OPC UA |
|---|---|
| `bool`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double`, `string`, `Guid` | the matching built-in type (`char` as `String`) |
| `DateTime`, `DateTimeOffset` | `DateTime`, in UTC |
| `TimeSpan` | `Duration` (milliseconds, a `Double`) |
| `decimal` | `Double`. Precision can be lost. |
| `enum` | a declared Enumeration (values are `Int32` on the wire) |
| value object (a class or record with properties) | a declared Structure; its fields map by this same table |
| array, `List<T>`, `IReadOnlyList<T>`, `IEnumerable<T>`, `HashSet<T>` of any of the above | a one-dimensional array |
| nullable of any of the above | the same type; null is allowed |
| dictionary, multi-dimensional array, nested collection, other generic, a recursive type or nesting deeper than 8 levels | `String` holding JSON |

## Quality

| Situation | Variables outside `Status/` |
|---|---|
| Before the first value arrives | null, `Bad_WaitingForInitialData` |
| Value received | the value, `Good` |
| Broker lost, or no heartbeat within `HEARTBEAT_TIMEOUT_SECONDS` | `Bad_CommunicationError`; the last value is kept but OPC UA returns no value with a Bad status |
| Reconnected | state machines `Good` again once their states are re-read; event variables `Uncertain_LastUsableValue`, with their last value, until their next event |

`Status/` variables are always `Good`. A null value object sets its variable and all its children to null with `Good`.

## Methods

A method call publishes the command to the service and returns at once; it has no output arguments.

| Result | When |
|---|---|
| `Good` | the command was published |
| `Bad_CommunicationError` | the service is not connected (`Status/Connected` is false), or the publish failed |
| `Bad_InvalidArgument` | an argument does not fit its field: wrong type or count, an `ExtensionObject` of another Structure, invalid JSON in a JSON-string argument |

Arguments must have exactly their field's type: `Double` for a `Duration` or `decimal`, `Int32` for an enum, an
`ExtensionObject` of the declared Structure for a value object. A null argument is accepted for nullable fields,
strings, value objects and arrays, and is sent as JSON `null`.

## Security

Endpoints offer `Basic256Sha256` with Sign and SignAndEncrypt, plus `None` only with `OPCUA_ALLOW_INSECURE=true`.
Anonymous sessions are refused unless `OPCUA_ANONYMOUS=true`; with `OPCUA_USERNAME` set, that one user and password are
accepted; it needs a non-empty `OPCUA_PASSWORD` or `OPCUA_PASSWORD_PATH`. One of the two must be configured, or the
server refuses to start. Client certificates must be trusted: copy them from `/pki/rejected/certs`
to `/pki/trusted/certs`, or set `OPCUA_AUTO_ACCEPT_UNTRUSTED=true` for development.

## Connecting Ignition

1. In the Gateway, **Config > OPC Client > OPC Connections > Create new connection > OPC UA**, endpoint
   `opc.tcp://<OPCUA_HOSTNAME>:4840/StatePipes`. Pick `Basic256Sha256` and `SignAndEncrypt`, and the username and password
   if one is configured.
2. Trust the server's certificate under **Config > OPC Client > OPC UA Security > Server Certificates**, and copy
   Ignition's client certificate from the server's `/pki/rejected/certs` to `/pki/trusted/certs`.
3. Browse the connection in the Designer's OPC Browser and drag `Status`, `StateMachines` and `Events` variables into
   tags. How a Structure variable appears depends on the Ignition version; its member variables can always be used as
   ordinary tags.
4. Call commands from scripts with `system.opcua.callMethod(connection, "ns=2;s=Commands", "ns=2;s=Commands.<CommandFullName>", [args])`.
   Calls with only built-in arguments are straightforward. Passing a Structure argument from an Ignition script has
   not yet been verified (implementation plan Task 0); if it is not supported, set such commands' arguments through a
   gateway script that builds the `ExtensionObject`, or keep them out with `OPCUA_COMMAND_FILTER`.
