using Microsoft.Extensions.Time.Testing;
using StatePipes.Comms;
using StatePipes.Comms.Internal;
using StatePipes.Common;
using StatePipes.Messages;
using StatePipes.OpcUaServer;
using StatePipes.Test.OpcUaServer.Messages;
using System.Collections.Concurrent;
using System.Text;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ServiceClientTest
    {
        private static readonly string Heartbeat = typeof(HeartbeatEvent).FullName!;
        private readonly BusConfig _bus = new("amqps://broker", "Pump", "c.p12", "p.txt");
        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        private readonly FakeServiceChannelFactory _channels = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<bool> _changes = new();
        private readonly ConcurrentQueue<(string Type, byte[] Body, DateTime At)> _messages = new();
        private ServiceClient _client = null!;
        private Task _run = Task.CompletedTask;

        [TestInitialize]
        public void Start()
        {
            _client = new ServiceClient(_bus, TimeSpan.FromSeconds(3), _time, _channels.Create)
            {
                OnConnectedChanged = c => _changes.Enqueue(c),
                OnMessage = (t, b, at, _) => _messages.Enqueue((t, b, at)),
            };
            _run = _client.RunAsync(_cts.Token);
        }

        [TestCleanup]
        public async Task Stop()
        {
            _cts.Cancel();
            await _run;
            _client.Dispose();
        }

        private static void WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}");
                Thread.Sleep(10);
            }
        }

        /// <summary>Moves the clock one heartbeat interval at a time, letting the check loop run between steps.</summary>
        private void Advance(TimeSpan by)
        {
            var step = TimeSpan.FromMilliseconds(TransportConstants.HeartbeatIntervalMilliseconds);
            for (var left = by; left > TimeSpan.Zero; left -= step)
            {
                Thread.Sleep(30);
                _time.Advance(left < step ? left : step);
            }
            Thread.Sleep(30);
        }

        [TestMethod]
        public void Heartbeat_MakesConnected_TimeoutDisconnects()
        {
            var channel = _channels.Wait();
            Assert.IsFalse(_client.IsConnected);
            channel.DeliverEvent(Heartbeat, new HeartbeatEvent(1));
            Assert.IsTrue(_client.IsConnected);
            Assert.AreEqual(_time.GetUtcNow().UtcDateTime, _client.LastHeartbeatUtc);
            CollectionAssert.AreEqual(new[] { true }, _changes.ToArray());
            Advance(TimeSpan.FromSeconds(3.1));
            WaitFor(() => !_client.IsConnected, "disconnect");
            WaitFor(() => _changes.Count == 2, "second change");
            CollectionAssert.AreEqual(new[] { true, false }, _changes.ToArray());
        }

        [TestMethod]
        public void ChannelClosed_Disconnects()
        {
            var channel = _channels.Wait();
            channel.DeliverEvent(Heartbeat, new HeartbeatEvent(1));
            channel.Open = false;
            Advance(TimeSpan.FromSeconds(1));
            WaitFor(() => _changes.Count == 2, "disconnect");
            Assert.IsFalse(_client.IsConnected);
        }

        [TestMethod]
        public void Heartbeat_IsNotForwarded_OtherEventsAre()
        {
            var channel = _channels.Wait();
            channel.DeliverEvent(Heartbeat, new HeartbeatEvent(1));
            var status = new CountEvent(4);
            channel.DeliverEvent(typeof(CountEvent).FullName!, status);
            channel.DeliverResponse(typeof(SelfDescriptionEvent).FullName!, new CountEvent(5));
            var messages = _messages.ToArray();
            Assert.AreEqual(2, messages.Length);
            Assert.AreEqual(typeof(CountEvent).FullName, messages[0].Type);
            CollectionAssert.AreEqual(FakeServiceChannel.Body(status), messages[0].Body);
            Assert.AreEqual(_time.GetUtcNow().UtcDateTime, messages[0].At);
            Assert.AreEqual(typeof(SelfDescriptionEvent).FullName, messages[1].Type);
        }

        [TestMethod]
        public void Buses_AreTheServicesAndOurResponses()
        {
            var channel = _channels.Wait();
            Assert.AreEqual(_bus.EventExchangeName, channel.Buses[CommunicationsType.Event]);
            Assert.AreEqual(_bus.ResponseExchangeName, channel.Buses[CommunicationsType.Response]);
            Assert.AreEqual(_bus.CommandExchangeName, channel.Buses[CommunicationsType.Command]);
        }

        [TestMethod]
        public void TrySend_PublishesToCommandExchange_WithOwnReplyTo()
        {
            var channel = _channels.Wait();
            var body = Encoding.UTF8.GetBytes("{}");
            Assert.IsTrue(_client.TrySend(typeof(StopCommand).FullName!, body));
            Assert.IsTrue(channel.Sent.TryDequeue(out var sent));
            Assert.AreEqual(typeof(StopCommand).FullName, sent.RoutingKey);
            Assert.AreEqual(_bus.CommandExchangeName, sent.ExchangeName);
            CollectionAssert.AreEqual(body, sent.Body);
            Assert.AreEqual(_bus, JsonUtility.GetObjectForJsonString<BusConfig>(sent.ReplyToRaw));
        }

        [TestMethod]
        public void TrySend_WhenClosed_ReturnsFalse()
        {
            _channels.Wait().Open = false;
            Assert.IsFalse(_client.TrySend(typeof(StopCommand).FullName!, Encoding.UTF8.GetBytes("{}")));
        }
    }
}
