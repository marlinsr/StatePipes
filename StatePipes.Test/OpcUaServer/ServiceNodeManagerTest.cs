using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.Common;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Server;
using StatePipes.OpcUaServer.Values;
using StatePipes.Test.OpcUaServer.Messages;
using System.Collections.Concurrent;
using System.Text;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ServiceNodeManagerTest
    {
        private static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        private static readonly string SetSpeed = typeof(SetSpeedCommand).FullName!;
        private static readonly string P = $"Events.{Pump}";
        private ServerFixture? _fixture;
        private TestClient? _client;

        private static AddressSpaceModel PumpModel() => AddressSpaceModel.Build(Describe.Types(typeof(PumpStatusEvent), typeof(SetSpeedCommand)), null, false);

        private async Task<(ServerFixture Fixture, TestClient Client)> StartAsync(AddressSpaceModel? model = null)
        {
            _fixture = await ServerFixture.StartAsync();
            if (model != null) await _fixture.NodeManager.ApplyModelAsync(model, null);
            _client = await _fixture.ConnectAsync();
            return (_fixture, _client);
        }

        [TestCleanup]
        public async Task Cleanup()
        {
            if (_client != null) await _client.DisposeAsync();
            if (_fixture != null) await _fixture.DisposeAsync();
        }

        private static void WaitFor(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}");
                Thread.Sleep(20);
            }
        }

        private static IReadOnlyList<VariableUpdate> Updates(AddressSpaceModel model, StructureCodec codec, PumpStatusEvent message)
        {
            var body = Encoding.UTF8.GetBytes(JsonUtility.GetJsonStringForObject(message, true));
            Assert.IsTrue(new EventValueMapper(model, codec).TryMap(Pump, body, DateTime.UtcNow, 1, out var updates));
            return updates;
        }

        private static PumpStatusEvent Sample(double speed = 3.0) => new(new Measurement(speed, "rpm"), true, PumpMode.Auto, TimeSpan.FromSeconds(1), 1m,
            DateTimeOffset.UtcNow, null, [], [], new int[,] { { 1 } });

        [TestMethod]
        public async Task Startup_OnlyStatus_NotConnected()
        {
            var (fixture, client) = await StartAsync();
            CollectionAssert.AreEquivalent(new[] { "Status", "StateMachines", "Events", "Commands" }, await client.BrowseNamesAsync(fixture.Root));
            Assert.AreEqual(0, (await client.BrowseNamesAsync(fixture.Node("StateMachines"))).Count);
            Assert.AreEqual(0, (await client.BrowseNamesAsync(fixture.Node("Events"))).Count);
            Assert.AreEqual(0, (await client.BrowseNamesAsync(fixture.Node("Commands"))).Count);
            var connected = await client.ReadAsync(fixture.Node("Status.Connected"));
            Assert.AreEqual(StatusCodes.Good, connected.StatusCode.Code);
            Assert.AreEqual(false, connected.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            CollectionAssert.AreEquivalent(new[] { "Connected", "LastHeartbeat", "DiscoveredAt", "DecodeErrors" }, await client.BrowseNamesAsync(fixture.Node("Status")));
        }

        [TestMethod]
        public async Task ApplyModel_CreatesNodesAndDataTypes()
        {
            var model = PumpModel();
            var (fixture, client) = await StartAsync(model);
            foreach (var node in model.Nodes)
            {
                var nodeClass = await client.ReadAsync(fixture.Node(node.Path), Attributes.NodeClass);
                Assert.AreEqual(StatusCodes.Good, nodeClass.StatusCode.Code, node.Path);
            }
            var measurement = await client.ReadDataTypeDefinitionAsync<StructureDefinition>(fixture.Node($"DataTypes.{typeof(Measurement).FullName}"));
            Assert.IsNotNull(measurement);
            var fields = measurement.Fields.ToList();
            CollectionAssert.AreEqual(new[] { "Value", "Units" }, fields.Select(f => f.Name).ToArray());
            Assert.AreEqual(DataTypeIds.Double, fields[0].DataType);
            Assert.AreEqual(DataTypeIds.String, fields[1].DataType);
            Assert.AreEqual(fixture.Node($"DataTypes.{typeof(Measurement).FullName}.Binary"), measurement.DefaultEncodingId);
            var mode = await client.ReadDataTypeDefinitionAsync<EnumDefinition>(fixture.Node($"DataTypes.{typeof(PumpMode).FullName}"));
            Assert.IsNotNull(mode);
            CollectionAssert.AreEqual(new[] { "Off", "Auto", "Manual" }, mode.Fields.ToList().Select(f => f.Name).ToArray());
            var running = await client.ReadAsync(fixture.Node($"{P}.Running"));
            Assert.AreEqual(StatusCodes.BadWaitingForInitialData, running.StatusCode.Code);
            Assert.IsTrue(running.WrappedValue.IsNull);
            var speedType = await client.ReadAsync(fixture.Node($"{P}.Speed"), Attributes.DataType);
            Assert.AreEqual(fixture.Node($"DataTypes.{typeof(Measurement).FullName}"), speedType.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            var uptimeType = await client.ReadAsync(fixture.Node($"{P}.Uptime"), Attributes.DataType);
            Assert.AreEqual(DataTypeIds.Duration, uptimeType.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
        }

        [TestMethod]
        public async Task ApplyUpdates_IsAtomic()
        {
            var model = PumpModel();
            _fixture = await ServerFixture.StartAsync();
            var codec = await _fixture.NodeManager.ApplyModelAsync(model, null);
            _client = await _fixture.ConnectAsync();
            ConcurrentQueue<DataValue> speed = new(), value = new();
            await _client.SubscribeAsync(_fixture.Node($"{P}.Speed"), speed.Enqueue);
            await _client.SubscribeAsync(_fixture.Node($"{P}.Speed.Value"), value.Enqueue);
            var at = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
            _fixture.NodeManager.ApplyUpdates(Updates(model, codec, Sample(7.5)), at);
            WaitFor(() => speed.Any(v => StatusCode.IsGood(v.StatusCode)) && value.Any(v => StatusCode.IsGood(v.StatusCode)), "notifications");
            var s = speed.Last();
            var v = value.Last();
            Assert.AreEqual(at, s.SourceTimestamp.ToDateTime());
            Assert.AreEqual(s.SourceTimestamp, v.SourceTimestamp);
            Assert.AreEqual(7.5, v.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            var decoded = StructureDecoder.ToJToken(s.WrappedValue, codec.Layout(typeof(Measurement).FullName!), false);
            Assert.AreEqual(7.5, (double)decoded["Value"]!);
        }

        [TestMethod]
        public async Task SetStateMachine_TracksTransitions()
        {
            var (fixture, client) = await StartAsync();
            var t1 = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
            var t2 = t1.AddSeconds(5);
            fixture.NodeManager.SetStateMachine("Pump", "Idle", false, t1);
            fixture.NodeManager.SetStateMachine("Pump", "Running", true, t2);
            CollectionAssert.AreEqual(new[] { "Pump" }, await client.BrowseNamesAsync(fixture.Node("StateMachines")));
            async Task<object?> Read(string name) => (await client.ReadAsync(fixture.Node($"StateMachines.Pump.{name}"))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy);
            Assert.AreEqual("Running", await Read("CurrentState"));
            Assert.AreEqual("Idle", await Read("PreviousState"));
            Assert.AreEqual(1UL, await Read("TransitionCount"));
            Assert.AreEqual(t2, ((DateTimeUtc)(await Read("LastTransition"))!).ToDateTime());
        }

        [TestMethod]
        public async Task MethodCall_InvokesOnCommand()
        {
            var model = PumpModel();
            _fixture = await ServerFixture.StartAsync();
            var codec = await _fixture.NodeManager.ApplyModelAsync(model, null);
            _client = await _fixture.ConnectAsync();
            ConcurrentQueue<(string Type, IList<Variant> Arguments)> calls = new();
            StatusCode result = StatusCodes.Good;
            _fixture.NodeManager.OnCommand = (type, arguments) => { calls.Enqueue((type, arguments)); return result; };
            StructureEncoder.TryEncode(JObject.Parse("""{"Value":3.0,"Units":"rpm"}"""), codec.Layout(typeof(Measurement).FullName!), false, out var speed);
            var method = _fixture.Node($"Commands.{SetSpeed}");
            Assert.AreEqual(StatusCodes.Good, (await _client.CallAsync(_fixture.Node("Commands"), method, speed, new Variant(1500.0))).Code);
            Assert.IsTrue(calls.TryDequeue(out var call));
            Assert.AreEqual(SetSpeed, call.Type);
            Assert.AreEqual(2, call.Arguments.Count);
            Assert.AreEqual(1500.0, call.Arguments[1].AsBoxedObject(Variant.BoxingBehavior.Legacy));
            var decoded = StructureDecoder.ToJToken(call.Arguments[0], codec.Layout(typeof(Measurement).FullName!), false);
            Assert.AreEqual("rpm", (string?)decoded["Units"]);
            // The stack decodes the TypeId with a namespace URI; OnCommand gets it with this namespace's index.
            var typeId = ((ExtensionObject)call.Arguments[0].AsBoxedObject(Variant.BoxingBehavior.Legacy)!).TypeId;
            Assert.IsNull(typeId.NamespaceUri);
            Assert.AreEqual(_fixture.NamespaceIndex, typeId.NamespaceIndex);
            Assert.AreEqual(StatusCodes.Good, new CommandEncoder(model, codec).TryEncode(SetSpeed, call.Arguments, out _).Code);
            result = StatusCodes.BadCommunicationError;
            Assert.AreEqual(StatusCodes.BadCommunicationError, (await _client.CallAsync(_fixture.Node("Commands"), method, speed, new Variant(1500.0))).Code);
        }

        [TestMethod]
        public async Task SetQuality_EventsOnly_LeavesStateMachines()
        {
            var model = PumpModel();
            _fixture = await ServerFixture.StartAsync();
            var codec = await _fixture.NodeManager.ApplyModelAsync(model, null);
            _client = await _fixture.ConnectAsync();
            _fixture.NodeManager.ApplyUpdates(Updates(model, codec, Sample(4.0)), DateTime.UtcNow);
            _fixture.NodeManager.SetStateMachine("Pump", "Idle", false, DateTime.UtcNow);
            _fixture.NodeManager.SetQuality(StatusCodes.UncertainLastUsableValue, QualityScope.EventsOnly);
            var value = await _client.ReadAsync(_fixture.Node($"{P}.Speed.Value"));
            Assert.AreEqual(StatusCodes.UncertainLastUsableValue, value.StatusCode.Code);
            Assert.AreEqual(4.0, value.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node("StateMachines.Pump.CurrentState"))).StatusCode.Code);
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node("Status.Connected"))).StatusCode.Code);
            _fixture.NodeManager.SetQuality(StatusCodes.BadCommunicationError, QualityScope.All);
            Assert.AreEqual(StatusCodes.BadCommunicationError, (await _client.ReadAsync(_fixture.Node("StateMachines.Pump.CurrentState"))).StatusCode.Code);
            Assert.AreEqual(StatusCodes.Good, (await _client.ReadAsync(_fixture.Node("Status.Connected"))).StatusCode.Code);
        }

        [TestMethod]
        public async Task SetStatus_SetsStatusVariables()
        {
            var (fixture, client) = await StartAsync();
            var heartbeat = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
            fixture.NodeManager.SetStatus(true, heartbeat, heartbeat.AddSeconds(1), 3);
            Assert.AreEqual(true, (await client.ReadAsync(fixture.Node("Status.Connected"))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            Assert.AreEqual(3UL, (await client.ReadAsync(fixture.Node("Status.DecodeErrors"))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy));
            Assert.AreEqual(heartbeat, ((DateTimeUtc)(await client.ReadAsync(fixture.Node("Status.LastHeartbeat"))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy)!).ToDateTime());
        }

        private static void AssertRefused(ServiceResultException ex) =>
            CollectionAssert.Contains(new[] { StatusCodes.BadIdentityTokenInvalid.Code, StatusCodes.BadIdentityTokenRejected.Code, StatusCodes.BadUserAccessDenied.Code }, ex.StatusCode.Code, ex.Message);

        private List<EndpointDescription> Endpoints() => [.. _fixture!.Server.GetEndpoints().ToList()];

        [TestMethod]
        public async Task Security_Defaults_RefuseAnonymousAndNone()
        {
            _fixture = await ServerFixture.StartAsync(allowInsecure: false, allowAnonymous: false, userName: "u", password: "p");
            Assert.IsFalse(Endpoints().Any(e => e.SecurityMode == MessageSecurityMode.None));
            Assert.IsTrue(Endpoints().Any(e => e.SecurityMode == MessageSecurityMode.SignAndEncrypt && e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
            Assert.IsTrue(Endpoints().Any(e => e.SecurityMode == MessageSecurityMode.Sign && e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
            AssertRefused(await Assert.ThrowsExactlyAsync<ServiceResultException>(() => _fixture.ConnectAsync(MessageSecurityMode.SignAndEncrypt)));
        }

        [TestMethod]
        public async Task Security_NoAnonymousAndNoUser_RefusesToStart()
        {
            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ServerFixture.StartAsync(allowAnonymous: false));
            StringAssert.Contains(ex.Message, "OPCUA_ANONYMOUS");
        }

        [TestMethod]
        public async Task Security_UserWithoutPassword_RefusesToStart()
        {
            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ServerFixture.StartAsync(allowAnonymous: false, userName: "scada"));
            StringAssert.Contains(ex.Message, "OPCUA_PASSWORD");
        }

        [TestMethod]
        public async Task Security_InsecureAndAnonymous_WhenAllowed()
        {
            _fixture = await ServerFixture.StartAsync(allowInsecure: true, allowAnonymous: true);
            Assert.IsTrue(Endpoints().Any(e => e.SecurityMode == MessageSecurityMode.None));
            await using var insecure = await _fixture.ConnectAsync(MessageSecurityMode.None);
            await using var secure = await _fixture.ConnectAsync(MessageSecurityMode.SignAndEncrypt);
        }

        [TestMethod]
        public async Task Security_UserName_ChecksPassword()
        {
            _fixture = await ServerFixture.StartAsync(allowInsecure: false, allowAnonymous: false, userName: "u", password: "p");
            AssertRefused(await Assert.ThrowsExactlyAsync<ServiceResultException>(() =>
                _fixture.ConnectAsync(MessageSecurityMode.SignAndEncrypt, new UserIdentity("u", Encoding.UTF8.GetBytes("wrong")))));
            await using var client = await _fixture.ConnectAsync(MessageSecurityMode.SignAndEncrypt, new UserIdentity("u", Encoding.UTF8.GetBytes("p")));
            Assert.AreEqual(StatusCodes.Good, (await client.ReadAsync(_fixture.Node("Status.Connected"))).StatusCode.Code);
        }
    }
}
