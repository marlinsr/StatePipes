using StatePipes.BrokerProxy;
using StatePipes.Comms;
using StatePipes.Comms.Internal;
using StatePipes.Common;
using StatePipes.Messages;
using System.Text;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer
{
    internal delegate ISimpleConnectionChannel ChannelFactory(BusConfig busConfig, Action<ISimpleConnectionChannel>? configureBuses, CancellationToken ct);

    /// <summary>
    /// The server's connection to one StatePipes service, as a proxy would hold it: the service's events, responses
    /// sent to this client, and commands to the service. The service counts as connected while the channel is open
    /// and a heartbeat arrived within the timeout. The channel is created once and recovers by itself, re-declaring
    /// its buses.
    /// </summary>
    internal sealed class ServiceClient(BusConfig busConfig, TimeSpan heartbeatTimeout, TimeProvider time, ChannelFactory? channelFactory = null) : IDisposable
    {
        private static readonly string HeartbeatType = typeof(HeartbeatEvent).FullName!;
        private readonly ChannelFactory _channelFactory = channelFactory ?? ((bus, configure, ct) => SimpleConnectionChannelFactory.Create(bus, null, configure, ct));
        private readonly byte[] _replyTo = Encoding.UTF8.GetBytes(JsonUtility.GetJsonStringForObject(busConfig, true));
        private readonly Guid _id = Guid.NewGuid();
        private readonly Lock _lock = new();
        private ISimpleConnectionChannel? _channel;
        private DateTime? _lastHeartbeatUtc;
        private bool _connected;

        /// <summary>
        /// Every event and response except HeartbeatEvent: (type full name = routing key, body, received UTC, whether it
        /// came as a response to this client rather than as a broadcast event). Raised on the transport thread: handlers
        /// must only enqueue.
        /// </summary>
        public Action<string, byte[], DateTime, bool>? OnMessage { get; set; }
        /// <summary>Raised when <see cref="IsConnected"/> changes.</summary>
        public Action<bool>? OnConnectedChanged { get; set; }

        public bool IsConnected { get { lock (_lock) return _connected; } }
        public DateTime? LastHeartbeatUtc { get { lock (_lock) return _lastHeartbeatUtc; } }

        /// <summary>Creates the channel (retrying until it can) and re-checks liveness every heartbeat interval.</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            var interval = TimeSpan.FromMilliseconds(TransportConstants.HeartbeatIntervalMilliseconds);
            while (!ct.IsCancellationRequested)
            {
                if (_channel == null)
                {
                    try { _channel = _channelFactory(busConfig, ConfigureBuses, ct); }
                    catch (Exception ex) { Log?.LogVerbose($"Could not connect to broker {busConfig.BrokerUri}: {ex.Message}"); }
                }
                Evaluate();
                try { await Task.Delay(NextCheck(interval), time, ct); } catch (OperationCanceledException) { }
            }
        }

        /// <summary>False when the channel is not open; never blocks.</summary>
        public bool TrySend(string commandTypeFullName, byte[] body)
        {
            var channel = _channel;
            if (channel == null || !channel.IsOpen) return false;
            try
            {
                channel.Send(body, commandTypeFullName, _replyTo, busConfig.CommandExchangeName);
                return true;
            }
            catch (Exception ex)
            {
                Log?.LogVerbose($"Could not send {commandTypeFullName}: {ex.Message}");
                return false;
            }
        }

        private void ConfigureBuses(ISimpleConnectionChannel channel)
        {
            try
            {
                channel.ConfigureBus(_id, CommunicationsType.Event, busConfig.EventExchangeName, (b, k, r) => Receive(b, k, false), ISimpleConnectionChannel.DefaultRoutingKeys);
                channel.ConfigureBus(_id, CommunicationsType.Response, busConfig.ResponseExchangeName, (b, k, r) => Receive(b, k, true), ISimpleConnectionChannel.DefaultRoutingKeys, true);
                channel.ConfigureBus(_id, CommunicationsType.Command, busConfig.CommandExchangeName);
            }
            catch (Exception ex)
            {
                Log?.LogException(ex);
            }
        }

        private void Receive(byte[] body, string routingKey, bool isResponse)
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (routingKey == HeartbeatType)
            {
                lock (_lock) _lastHeartbeatUtc = now;
                Evaluate();
                return;
            }
            OnMessage?.Invoke(routingKey, body, now, isResponse);
        }

        /// <summary>The heartbeat interval, or sooner when the last heartbeat expires first, so a lost service is seen at the timeout.</summary>
        private TimeSpan NextCheck(TimeSpan interval)
        {
            lock (_lock)
            {
                if (!_connected || _lastHeartbeatUtc == null) return interval;
                var expires = _lastHeartbeatUtc.Value + heartbeatTimeout - time.GetUtcNow().UtcDateTime + TimeSpan.FromMilliseconds(1);
                return expires < interval ? (expires > TimeSpan.Zero ? expires : TimeSpan.FromMilliseconds(1)) : interval;
            }
        }

        private void Evaluate()
        {
            bool changed, connected;
            lock (_lock)
            {
                var now = time.GetUtcNow().UtcDateTime;
                connected = _channel?.IsOpen == true && _lastHeartbeatUtc != null && now - _lastHeartbeatUtc.Value <= heartbeatTimeout;
                changed = connected != _connected;
                _connected = connected;
            }
            if (changed) OnConnectedChanged?.Invoke(connected);
        }

        public void Dispose()
        {
            try { _channel?.Dispose(); } catch { }
            _channel = null;
        }
    }
}
