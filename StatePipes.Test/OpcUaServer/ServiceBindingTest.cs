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
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ServiceBindingTest
    {
        private static readonly string Heartbeat = typeof(HeartbeatEvent).FullName!;
        private static readonly string GetSelfDescription = typeof(GetSelfDescriptionCommand).FullName!;
        private static readonly string GetAllStatus = typeof(GetAllStateMachineStatusCommand).FullName!;
        private static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        private static readonly string SetSpeed = typeof(SetSpeedCommand).FullName!;
        private static readonly string P = $"Events.{Pump}";

        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        private readonly FakeServiceChannelFactory _channels = new();
        private readonly CancellationTokenSource _cts = new();
        private ServerFixture _fixture = null!;
        private TestClient _client = null!;
        private ServiceClient _service = null!;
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

        private FakeServiceChannel Channel => _channels.Wait();

        private static void WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}");
                Thread.Sleep(20);
            }
        }

        private int SentCount(string type) => Channel.Sent.Count(s => s.RoutingKey == type);

        private void Advance(TimeSpan by)
        {
            var step = TimeSpan.FromMilliseconds(500);
            for (var left = by; left > TimeSpan.Zero; left -= step)
            {
                Thread.Sleep(30);
                _time.Advance(left < step ? left : step);
            }
            Thread.Sleep(50);
        }

        private void SendHeartbeat() => Channel.DeliverEvent(Heartbeat, new HeartbeatEvent(Interlocked.Increment(ref _heartbeats)));

        private async Task<object?> ReadAsync(string path) => (await _client.ReadAsync(_fixture.Node(path))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy);

        /// <summary>Heartbeat, answer the self-description request, and wait until the binding asks for the state machines.</summary>
        private void Discover(params Type[] types)
        {
            SendHeartbeat();
            WaitFor(() => SentCount(GetSelfDescription) == 1, "GetSelfDescriptionCommand");
            Channel.DeliverResponse(typeof(SelfDescriptionEvent).FullName!, new SelfDescriptionEvent(Describe.Types(types)));
            WaitFor(() => SentCount(GetAllStatus) == 1, "GetAllStateMachineStatusCommand");
        }

        private void DiscoverPump() => Discover(typeof(PumpStatusEvent), typeof(SetSpeedCommand));

        private static PumpStatusEvent Sample(double speed) => new(new Measurement(speed, "rpm"), true, PumpMode.Auto, TimeSpan.FromSeconds(1), 1m,
            DateTimeOffset.UtcNow, null, [], [], new int[,] { { 1 } });

        [TestMethod]
        public async Task Discovery_BuildsAddressSpace()
        {
            DiscoverPump();
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node($"{P}.Speed.Value"), Attributes.NodeClass)).StatusCode.Code);
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node($"Commands.{SetSpeed}"), Attributes.NodeClass)).StatusCode.Code);
            Assert.AreEqual(true, await ReadAsync("Status.Connected"));
            Assert.AreEqual(_time.GetUtcNow().UtcDateTime, ((DateTimeUtc)(await ReadAsync("Status.DiscoveredAt"))!).ToDateTime());
        }

        [TestMethod]
        public async Task Event_UpdatesVariables()
        {
            DiscoverPump();
            ConcurrentQueue<DataValue> speed = new(), value = new();
            await _client.SubscribeAsync(_fixture.Node($"{P}.Speed"), speed.Enqueue);
            await _client.SubscribeAsync(_fixture.Node($"{P}.Speed.Value"), value.Enqueue);
            Channel.DeliverEvent(Pump, Sample(6.5));
            WaitFor(() => value.Any(v => StatusCode.IsGood(v.StatusCode)) && speed.Any(v => StatusCode.IsGood(v.StatusCode)), "notifications");
            Assert.AreEqual(6.5, value.Last().WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            Assert.AreEqual(speed.Last().SourceTimestamp, value.Last().SourceTimestamp);
            Assert.AreEqual(1UL, await ReadAsync($"{P}.ReceivedCount"));
        }

        [TestMethod]
        public async Task StateStatus_UpdatesStateMachine()
        {
            DiscoverPump();
            Channel.DeliverResponse(typeof(AllStateStatusEvent).FullName!, new AllStateStatusEvent([new StateStatus("Pump", "Idle")]));
            Channel.DeliverEvent(typeof(StateStatusEvent).FullName!, new StateStatusEvent("Running", "Pump"));
            WaitFor(() => ReadAsync("StateMachines.Pump.CurrentState").Result as string == "Running", "Running");
            Assert.AreEqual("Idle", await ReadAsync("StateMachines.Pump.PreviousState"));
            Assert.AreEqual(1UL, await ReadAsync("StateMachines.Pump.TransitionCount"));
        }

        [TestMethod]
        public async Task MethodCall_PublishesCommand()
        {
            DiscoverPump();
            var model = AddressSpaceModel.Build(Describe.Types(typeof(PumpStatusEvent), typeof(SetSpeedCommand)), null, false);
            var codec = StructureCodec.Build(model, _fixture.NamespaceIndex);
            StructureEncoder.TryEncode(JObject.Parse("""{"Value":3.0,"Units":"rpm"}"""), codec.Layout(typeof(Measurement).FullName!), false, out var speed);
            var status = await _client.CallAsync(_fixture.Node("Commands"), _fixture.Node($"Commands.{SetSpeed}"), speed, new Variant(1500.0));
            Assert.AreEqual(StatusCodes.Good, status.Code);
            var sent = Channel.Sent.Last(s => s.RoutingKey == SetSpeed);
            Assert.AreEqual(_fixture.Settings.BusConfig.CommandExchangeName, sent.ExchangeName);
            Assert.AreEqual($"{ServerFixture.Exchange}.commands", sent.ExchangeName);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse("""{"Speed":{"Value":3.0,"Units":"rpm"},"Ramp":"00:00:01.5000000"}"""), JToken.Parse(Encoding.UTF8.GetString(sent.Body))));
            Assert.AreEqual(JsonUtility.GetJsonStringForObject(_fixture.Settings.BusConfig, true), sent.ReplyToRaw);
        }

        [TestMethod]
        public async Task Response_UpdatesEvent()
        {
            DiscoverPump();
            Channel.DeliverResponse(Pump, Sample(8.0));
            WaitFor(() => ReadAsync($"{P}.Speed.Value").Result is 8.0, "Speed.Value");
        }

        [TestMethod]
        public async Task DecodeError_Counts()
        {
            DiscoverPump();
            Channel.EventConsumer!(Encoding.UTF8.GetBytes("[]"), Pump, ReadOnlyMemory<byte>.Empty);
            WaitFor(() => ReadAsync("Status.DecodeErrors").Result is 1UL, "DecodeErrors");
            Assert.AreEqual(StatusCodes.BadWaitingForInitialData, (await _client.ReadAsync(_fixture.Node($"{P}.Speed.Value"))).StatusCode.Code);
        }

        [TestMethod]
        public void UnknownEvent_TriggersRediscovery()
        {
            DiscoverPump();
            Channel.DeliverEvent(typeof(CountEvent).FullName!, new CountEvent(1));
            WaitFor(() => SentCount(GetSelfDescription) == 2, "second GetSelfDescriptionCommand");
        }

        [TestMethod]
        public void DiscoveryRequests_AreCoalesced()
        {
            for (var i = 0; i < 20; i++) Channel.DeliverEvent(typeof(CountEvent).FullName!, new CountEvent(i));
            WaitFor(() => SentCount(GetSelfDescription) == 1, "first GetSelfDescriptionCommand");
            Advance(TimeSpan.FromSeconds(4));
            Assert.AreEqual(1, SentCount(GetSelfDescription));
            Advance(TimeSpan.FromSeconds(1.5));
            WaitFor(() => SentCount(GetSelfDescription) == 2, "retry");
            Thread.Sleep(200);
            Assert.AreEqual(2, SentCount(GetSelfDescription));
        }

        [TestMethod]
        public async Task ServiceDownAtStartup()
        {
            _ = Channel;
            Advance(TimeSpan.FromSeconds(2));
            Assert.AreEqual(0, SentCount(GetSelfDescription));
            Assert.AreEqual(false, await ReadAsync("Status.Connected"));
            DiscoverPump();
            Advance(TimeSpan.FromSeconds(4));
            WaitFor(() => ReadAsync("Status.Connected").Result is false, "disconnect");
            var model = AddressSpaceModel.Build(Describe.Types(typeof(SetSpeedCommand)), null, false);
            var codec = StructureCodec.Build(model, _fixture.NamespaceIndex);
            StructureEncoder.TryEncode(JObject.Parse("""{"Value":3.0,"Units":"rpm"}"""), codec.Layout(typeof(Measurement).FullName!), false, out var speed);
            var status = await _client.CallAsync(_fixture.Node("Commands"), _fixture.Node($"Commands.{SetSpeed}"), speed, new Variant(1500.0));
            Assert.AreEqual(StatusCodes.BadCommunicationError, status.Code);
            Assert.AreEqual(0, SentCount(SetSpeed));
        }
    }
}
