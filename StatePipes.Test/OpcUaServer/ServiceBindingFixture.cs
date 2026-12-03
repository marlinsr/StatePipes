using Microsoft.Extensions.Time.Testing;
using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.Common;
using StatePipes.Messages;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Values;
using StatePipes.Test.OpcUaServer.Messages;
using System.Collections.Concurrent;
using System.Text;

namespace StatePipes.Test.OpcUaServer
{
    /// <summary>A server, a fake service channel and a fake clock, with a ServiceBinding running between them.</summary>
    public abstract class ServiceBindingFixture
    {
        protected static readonly string Heartbeat = typeof(HeartbeatEvent).FullName!;
        protected static readonly string GetSelfDescription = typeof(GetSelfDescriptionCommand).FullName!;
        protected static readonly string GetAllStatus = typeof(GetAllStateMachineStatusCommand).FullName!;
        protected static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        protected static readonly string SetSpeed = typeof(SetSpeedCommand).FullName!;
        protected static readonly string P = $"Events.{Pump}";

        protected readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        private protected readonly FakeServiceChannelFactory _channels = new();
        protected readonly CancellationTokenSource _cts = new();
        private protected ServerFixture _fixture = null!;
        private protected TestClient _client = null!;
        private protected ServiceClient _service = null!;
        private Task _run = Task.CompletedTask;
        private long _heartbeats;

        [TestInitialize]
        public async Task Start()
        {
            _fixture = await ServerFixture.StartAsync();
            _service = new ServiceClient(_fixture.Settings.BusConfig, _fixture.Settings.HeartbeatTimeout, _time, _channels.Create);
            ServiceBinding binding = new(_fixture.Settings, _service, _fixture.NodeManager, _time);
            _run = binding.RunAsync(_cts.Token);
            _client = await _fixture.ConnectAsync();
        }

        [TestCleanup]
        public async Task Stop()
        {
            _cts.Cancel();
            try { await _run; } catch (OperationCanceledException) { }
            _service.Dispose();
            await _client.DisposeAsync();
            await _fixture.DisposeAsync();
        }

        private protected FakeServiceChannel Channel => _channels.Wait();

        protected static void WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}");
                Thread.Sleep(20);
            }
        }

        protected int SentCount(string type) => Channel.Sent.Count(s => s.RoutingKey == type);

        protected void Advance(TimeSpan by)
        {
            var step = TimeSpan.FromMilliseconds(500);
            for (var left = by; left > TimeSpan.Zero; left -= step)
            {
                Thread.Sleep(30);
                _time.Advance(left < step ? left : step);
            }
            Thread.Sleep(50);
        }

        protected void SendHeartbeat() => Channel.DeliverEvent(Heartbeat, new HeartbeatEvent(Interlocked.Increment(ref _heartbeats)));

        protected async Task<object?> ReadAsync(string path) => (await _client.ReadAsync(_fixture.Node(path))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy);

        /// <summary>Heartbeat, answer the self-description request, and wait until the binding asks for the state machines.</summary>
        protected void Discover(params Type[] types)
        {
            SendHeartbeat();
            WaitFor(() => SentCount(GetSelfDescription) == 1, "GetSelfDescriptionCommand");
            Channel.DeliverResponse(typeof(SelfDescriptionEvent).FullName!, new SelfDescriptionEvent(Describe.Types(types)));
            WaitFor(() => SentCount(GetAllStatus) == 1, "GetAllStateMachineStatusCommand");
        }

        protected void DiscoverPump() => Discover(typeof(PumpStatusEvent), typeof(SetSpeedCommand));

        protected static PumpStatusEvent Sample(double speed) => new(new Measurement(speed, "rpm"), true, PumpMode.Auto, TimeSpan.FromSeconds(1), 1m,
            DateTimeOffset.UtcNow, null, [], [], new int[,] { { 1 } });
    }
}
