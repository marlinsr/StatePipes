using Opc.Ua;
using StatePipes.Common;
using StatePipes.Messages;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Server;
using StatePipes.OpcUaServer.Values;
using System.Text;
using System.Threading.Channels;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer
{
    /// <summary>
    /// Connects one StatePipes service to its address space. Everything the service sends, and every change in its
    /// liveness, is queued and applied in order by one consumer, so the address space never sees two updates at
    /// once. The address space is discovered from the service's self-description, and rediscovered when an event of
    /// an unknown type arrives; requests for it are coalesced to at most one per <see cref="ServerSettings.ReconnectDelay"/>.
    /// Method calls become commands, refused while the service is not connected.
    /// </summary>
    internal sealed class ServiceBinding(ServerSettings settings, ServiceClient client, ServiceNodeManager nodes, TimeProvider time)
    {
        private static readonly string SelfDescriptionType = typeof(SelfDescriptionEvent).FullName!;
        private static readonly string AllStateStatusType = typeof(AllStateStatusEvent).FullName!;
        private static readonly string StateStatusType = typeof(StateStatusEvent).FullName!;
        private static readonly byte[] EmptyCommand = Encoding.UTF8.GetBytes("{}");
        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

        private readonly Channel<Item> _items = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Dictionary<string, ulong> _receivedCounts = [];
        private AddressSpaceModel? _model;
        private EventValueMapper? _mapper;
        private volatile CommandEncoder? _encoder;
        private ulong _decodeErrors;
        private DateTime? _discoveredAt;
        private bool _discoveryWanted;
        private DateTime? _lastDiscoveryRequest;
        /// <summary>The service was lost since the last discovery: the next one marks event values as last usable.</summary>
        private bool _lost;
        /// <summary>The liveness the address space reflects; notifications that would not change it are stale and ignored.</summary>
        private bool _connected;

        private abstract record Item;
        /// <param name="IsResponse">Sent to this server in answer to a request, rather than broadcast by the service.</param>
        private sealed record MessageItem(string Type, byte[] Body, DateTime ReceivedUtc, bool IsResponse) : Item;
        private sealed record ConnectedItem(bool Connected) : Item;
        private sealed record TickItem : Item;

        /// <summary>Runs the client, the update consumer and the discovery timer until <paramref name="ct"/> is cancelled.</summary>
        public Task RunAsync(CancellationToken ct)
        {
            client.OnMessage = (type, body, at, isResponse) => _items.Writer.TryWrite(new MessageItem(type, body, at, isResponse));
            client.OnConnectedChanged = connected => _items.Writer.TryWrite(new ConnectedItem(connected));
            nodes.OnCommand = OnCommand;
            return Task.WhenAll(client.RunAsync(ct), ConsumeAsync(ct), TickAsync(ct));
        }

        private async Task TickAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TickInterval, time, ct); }
                catch (OperationCanceledException) { return; }
                _items.Writer.TryWrite(new TickItem());
            }
        }

        private async Task ConsumeAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var item in _items.Reader.ReadAllAsync(ct))
                {
                    try { await ApplyAsync(item, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Log?.LogException(ex); }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ApplyAsync(Item item, CancellationToken ct)
        {
            switch (item)
            {
                case ConnectedItem:
                    // Notifications can arrive out of order (a late heartbeat racing the timeout check): act on the client's
                    // liveness now, and only when it differs from what was last applied.
                    var connected = client.IsConnected;
                    if (connected == _connected) { RefreshStatus(); break; }
                    _connected = connected;
                    if (connected)
                    {
                        RequestDiscovery();
                        RefreshStatus();
                        break;
                    }
                    // Values stay as they were last known; only their quality says they may no longer be true.
                    _lost = true;
                    nodes.SetQuality(StatusCodes.BadCommunicationError, QualityScope.All);
                    RefreshStatus();
                    break;
                case TickItem:
                    if (_discoveryWanted) RequestDiscovery();
                    RefreshStatus();
                    break;
                case MessageItem message:
                    await ApplyMessageAsync(message, ct);
                    break;
            }
        }

        private async Task ApplyMessageAsync(MessageItem message, CancellationToken ct)
        {
            if (message.Type == SelfDescriptionType) await ApplySelfDescriptionAsync(message, ct);
            else if (message.Type == AllStateStatusType)
            {
                if (Deserialize<AllStateStatusEvent>(message) is { } all)
                    foreach (var status in all.StateStatuses) nodes.SetStateMachine(status.StateMachine, status.State, false, message.ReceivedUtc);
            }
            else if (message.Type == StateStatusType)
            {
                // A machine broadcasts StateStatusEvent on each transition; answering GetAllStateMachineStatusCommand it
                // also sends one per machine as a response, which only restates the current state.
                if (Deserialize<StateStatusEvent>(message) is { } status) nodes.SetStateMachine(status.StateMachineName, status.State, !message.IsResponse, message.ReceivedUtc);
            }
            else if (_model != null && _model.EventFields.ContainsKey(message.Type)) ApplyEvent(message);
            else if (!IsFrameworkType(message.Type))
            {
                Log?.LogVerbose($"{message.Type} is not in the address space; rediscovering");
                RequestDiscovery();
            }
        }

        private void ApplyEvent(MessageItem message)
        {
            var count = _receivedCounts.TryGetValue(message.Type, out var c) ? c + 1 : 1;
            if (_mapper!.TryMap(message.Type, message.Body, message.ReceivedUtc, count, out var updates))
            {
                _receivedCounts[message.Type] = count;
                nodes.ApplyUpdates(updates, message.ReceivedUtc);
                return;
            }
            _decodeErrors++;
            Log?.LogWarning($"{message.Type} does not match the address space: {Encoding.UTF8.GetString(message.Body)}");
            RefreshStatus();
        }

        private async Task ApplySelfDescriptionAsync(MessageItem message, CancellationToken ct)
        {
            var description = Deserialize<SelfDescriptionEvent>(message)?.TypeList;
            if (description == null) return;
            var model = AddressSpaceModel.Build(description, settings.CommandFilter, settings.ReadOnly);
            var diff = _model == null ? null : ModelDiff.Between(_model, model);
            if (_model == null || !diff!.IsEmpty)
            {
                var codec = await nodes.ApplyModelAsync(model, diff, ct);
                _mapper = new EventValueMapper(model, codec);
                _encoder = new CommandEncoder(model, codec);
                _model = model;
            }
            if (_lost)
            {
                // State machines return to Good when AllStateStatusEvent answers; each event's variables with its next event.
                nodes.SetQuality(StatusCodes.UncertainLastUsableValue, QualityScope.EventsOnly);
                _lost = false;
            }
            _discoveredAt = time.GetUtcNow().UtcDateTime;
            _discoveryWanted = false;
            _lastDiscoveryRequest = null;
            RefreshStatus();
            client.TrySend(typeof(GetAllStateMachineStatusCommand).FullName!, EmptyCommand);
        }

        /// <summary>Sends GetSelfDescriptionCommand now, or once <see cref="ServerSettings.ReconnectDelay"/> has passed since the last one.</summary>
        private void RequestDiscovery()
        {
            _discoveryWanted = true;
            var now = time.GetUtcNow().UtcDateTime;
            if (_lastDiscoveryRequest != null && now - _lastDiscoveryRequest.Value < settings.ReconnectDelay) return;
            if (client.TrySend(typeof(GetSelfDescriptionCommand).FullName!, EmptyCommand)) _lastDiscoveryRequest = now;
        }

        private void RefreshStatus() => nodes.SetStatus(client.IsConnected, client.LastHeartbeatUtc, _discoveredAt, _decodeErrors);

        /// <summary>Runs on an OPC UA request thread: reads only the volatile encoder and never blocks.</summary>
        private StatusCode OnCommand(string commandType, IList<Variant> arguments)
        {
            var encoder = _encoder;
            if (!client.IsConnected || encoder == null) return StatusCodes.BadCommunicationError;
            var status = encoder.TryEncode(commandType, arguments, out var body);
            if (StatusCode.IsBad(status)) return status;
            return client.TrySend(commandType, body) ? StatusCodes.Good : StatusCodes.BadCommunicationError;
        }

        private static bool IsFrameworkType(string fullName)
        {
            var dot = fullName.LastIndexOf('.');
            return dot > 0 && fullName[..dot] == AddressSpaceModel.FrameworkNamespace;
        }

        private static T? Deserialize<T>(MessageItem message) where T : class
        {
            try
            {
                return JsonUtility.GetObjectFromJson(Encoding.UTF8.GetString(message.Body), typeof(T)) as T;
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"Could not read {message.Type}: {ex.Message}");
                return null;
            }
        }
    }
}
