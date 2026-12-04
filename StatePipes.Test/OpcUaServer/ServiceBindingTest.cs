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
    public class ServiceBindingTest : ServiceBindingFixture
    {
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
        public async Task StatusRefresh_IsNotATransition()
        {
            DiscoverPump();
            // What GetAllStateMachineStatusCommand answers: each machine's StateStatusEvent as a response, then AllStateStatusEvent.
            Channel.DeliverResponse(typeof(StateStatusEvent).FullName!, new StateStatusEvent("Idle", "Pump"));
            Channel.DeliverResponse(typeof(AllStateStatusEvent).FullName!, new AllStateStatusEvent([new StateStatus("Pump", "Idle")]));
            WaitFor(() => ReadAsync("StateMachines.Pump.CurrentState").Result as string == "Idle", "Idle");
            Assert.AreEqual(0UL, await ReadAsync("StateMachines.Pump.TransitionCount"));
            Assert.IsNull(await ReadAsync("StateMachines.Pump.PreviousState"));
            Channel.DeliverEvent(typeof(StateStatusEvent).FullName!, new StateStatusEvent("Running", "Pump"));
            WaitFor(() => ReadAsync("StateMachines.Pump.CurrentState").Result as string == "Running", "Running");
            Assert.AreEqual(1UL, await ReadAsync("StateMachines.Pump.TransitionCount"));
            Assert.AreEqual("Idle", await ReadAsync("StateMachines.Pump.PreviousState"));
        }

        [TestMethod]
        public async Task StaleDisconnectNotification_DoesNotMarkValuesBad()
        {
            DiscoverPump();
            Channel.DeliverResponse(typeof(AllStateStatusEvent).FullName!, new AllStateStatusEvent([new StateStatus("Pump", "Idle")]));
            WaitFor(() => ReadAsync("StateMachines.Pump.CurrentState").Result as string == "Idle", "Idle");
            // A late heartbeat and the timeout check can deliver their notifications out of order.
            _service.OnConnectedChanged!(false);
            Channel.DeliverEvent(Pump, Sample(3));
            WaitFor(() => ReadAsync($"{P}.ReceivedCount").Result is 1UL, "the event after the notification");
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node("StateMachines.Pump.CurrentState"))).StatusCode.Code);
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
