using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.Messages;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Values;
using StatePipes.Test.OpcUaServer.Messages;
using System.Collections.Concurrent;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ServiceBindingRecoveryTest : ServiceBindingFixture
    {
        private async Task<StatusCode> StatusAsync(string path) => (await _client.ReadAsync(_fixture.Node(path))).StatusCode;

        /// <summary>Discovers the pump, gives it a state and one event, then lets the heartbeat time out.</summary>
        private void DiscoverThenLose()
        {
            DiscoverPump();
            Channel.DeliverResponse(typeof(AllStateStatusEvent).FullName!, new AllStateStatusEvent([new StateStatus("Pump", "Idle")]));
            Channel.DeliverEvent(Pump, Sample(5.0));
            WaitFor(() => ReadAsync($"{P}.Speed.Value").Result is 5.0, "first event");
            Advance(TimeSpan.FromSeconds(3.1));
            WaitFor(() => ReadAsync("Status.Connected").Result is false, "disconnect");
        }

        /// <summary>Heartbeat returns; waits for the binding's next GetSelfDescriptionCommand and answers it.</summary>
        private void Reconnect(TypeSerializationList description)
        {
            var before = SentCount(GetSelfDescription);
            var statusRequests = SentCount(GetAllStatus);
            SendHeartbeat();
            WaitFor(() => SentCount(GetSelfDescription) == before + 1, "rediscovery request");
            Channel.DeliverResponse(typeof(SelfDescriptionEvent).FullName!, new SelfDescriptionEvent(description));
            WaitFor(() => SentCount(GetAllStatus) == statusRequests + 1, "state request");
        }

        [TestMethod]
        public async Task HeartbeatTimeout_MarksBad_MethodsFailFast()
        {
            DiscoverThenLose();
            var speed = await _client.ReadAsync(_fixture.Node($"{P}.Speed.Value"));
            // The stack returns no value with a Bad status; the last value is kept and comes back as Uncertain on reconnect.
            Assert.AreEqual(StatusCodes.BadCommunicationError, speed.StatusCode.Code);
            Assert.AreEqual(5.0, _fixture.NodeManager.Find(_fixture.Node($"{P}.Speed.Value")) is BaseDataVariableState v ? v.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy) : null);
            var state = await _client.ReadAsync(_fixture.Node("StateMachines.Pump.CurrentState"));
            Assert.AreEqual(StatusCodes.BadCommunicationError, state.StatusCode.Code);
            Assert.AreEqual(StatusCodes.Good, (await StatusAsync("Status.Connected")).Code);
            var model = AddressSpaceModel.Build(Describe.Types(typeof(SetSpeedCommand)), null, false);
            StructureEncoder.TryEncode(JObject.Parse("""{"Value":3.0,"Units":"rpm"}"""), StructureCodec.Build(model, _fixture.NamespaceIndex).Layout(typeof(Measurement).FullName!), false, out var arg);
            var status = await _client.CallAsync(_fixture.Node("Commands"), _fixture.Node($"Commands.{SetSpeed}"), arg, new Variant(1500.0));
            Assert.AreEqual(StatusCodes.BadCommunicationError, status.Code);
            Assert.AreEqual(0, SentCount(SetSpeed));
        }

        [TestMethod]
        public async Task Reconnect_Unchanged_RefreshesState_EventsUncertain()
        {
            DiscoverThenLose();
            Reconnect(Describe.Types(typeof(PumpStatusEvent), typeof(SetSpeedCommand)));
            WaitFor(() => StatusAsync($"{P}.Speed.Value").Result.Code == StatusCodes.UncertainLastUsableValue, "uncertain events");
            Assert.AreEqual(5.0, await ReadAsync($"{P}.Speed.Value"));
            Channel.DeliverResponse(typeof(AllStateStatusEvent).FullName!, new AllStateStatusEvent([new StateStatus("Pump", "Running")]));
            WaitFor(() => StatusAsync("StateMachines.Pump.CurrentState").Result.Code == StatusCodes.Good, "state Good");
            Assert.AreEqual("Running", await ReadAsync("StateMachines.Pump.CurrentState"));
            Assert.AreEqual(StatusCodes.UncertainLastUsableValue, (await StatusAsync($"{P}.Speed.Value")).Code);
            Channel.DeliverEvent(Pump, Sample(6.0));
            WaitFor(() => StatusAsync($"{P}.Speed.Value").Result.Code == StatusCodes.Good, "event Good");
            Assert.AreEqual(6.0, await ReadAsync($"{P}.Speed.Value"));
        }

        [TestMethod]
        public async Task Reconnect_Changed_AppliesDiff_KeepsSubscriptions()
        {
            DiscoverThenLose();
            ConcurrentQueue<DataValue> running = new();
            ConcurrentQueue<NodeId> events = new();
            await _client.SubscribeAsync(_fixture.Node($"{P}.Running"), running.Enqueue);
            await _client.SubscribeEventsAsync(_fixture.Root, events.Enqueue);
            var changed = Describe.Types(typeof(PumpStatusEvent));
            foreach (var serialization in changed.TypeSerializations.Where(s => s.HasTypeDescription(Pump)))
                serialization.GetDescription(Pump).Properties.Add(new ParameterDescription("Flow", typeof(double).FullName!, false, []));
            Reconnect(changed);
            WaitFor(() => events.Contains(ObjectTypeIds.GeneralModelChangeEventType), "GeneralModelChangeEvent");
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node($"{P}.Flow"), Attributes.NodeClass)).StatusCode.Code);
            Assert.AreEqual(StatusCodes.BadNodeIdUnknown, (await _client.ReadAsync(_fixture.Node($"Commands.{SetSpeed}"), Attributes.NodeClass)).StatusCode.Code);
            while (running.TryDequeue(out _)) { }
            var next = JObject.Parse(StatePipes.Common.JsonUtility.GetJsonStringForObject(Sample(7.0) with { Running = false }, true));
            next["Flow"] = 2.5;
            Channel.EventConsumer!(System.Text.Encoding.UTF8.GetBytes(next.ToString()), Pump, ReadOnlyMemory<byte>.Empty);
            WaitFor(() => running.Any(v => StatusCode.IsGood(v.StatusCode) && v.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy) is false), "Running on the old subscription");
            Assert.AreEqual(2.5, await ReadAsync($"{P}.Flow"));
        }
    }
}
