using Newtonsoft.Json.Linq;
using Opc.Ua;
using StatePipes.Common;
using StatePipes.OpcUa.Common;
using StatePipes.OpcUaServer.Model;
using StatePipes.OpcUaServer.Values;
using StatePipes.Test.OpcUaServer.Messages;
using System.Text;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class EventValueMapperTest
    {
        private static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        private static readonly string P = $"Events.{Pump}";
        private static readonly DateTime Received = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

        private readonly AddressSpaceModel _model = AddressSpaceModel.Build(Describe.Types(typeof(PumpStatusEvent)), null, false);
        private StructureCodec Codec => StructureCodec.Build(_model, 2);

        private static PumpStatusEvent Sample(Measurement? speed = null) => new(
            speed ?? new Measurement(3.0, "rpm"), true, PumpMode.Manual, TimeSpan.FromMilliseconds(1500), 12.5m,
            new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.FromHours(2)), null,
            [new Measurement(1, "a"), new Measurement(2, "b")], new Dictionary<string, int> { ["a"] = 1 }, new int[,] { { 1 } });

        private static byte[] Body(object message) => Encoding.UTF8.GetBytes(JsonUtility.GetJsonStringForObject(message, true));

        private Dictionary<string, object?> Map(byte[] body, ulong count = 1)
        {
            Assert.IsTrue(new EventValueMapper(_model, Codec).TryMap(Pump, body, Received, count, out var updates));
            return updates.ToDictionary(u => u.Path, u => u.Value.AsBoxedObject(Variant.BoxingBehavior.Legacy));
        }

        [TestMethod]
        public void Leaves_AreMapped()
        {
            var values = Map(Body(Sample()));
            Assert.AreEqual(true, values[$"{P}.Running"]);
            Assert.AreEqual(1500.0, values[$"{P}.Uptime"]);
            Assert.AreEqual(12.5, values[$"{P}.Cost"]);
            var at = ((DateTimeUtc)values[$"{P}.At"]!).ToDateTime();
            Assert.AreEqual(new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc), at);
            Assert.AreEqual(DateTimeKind.Utc, at.Kind);
            Assert.IsNull(values[$"{P}.Alarm"]);
        }

        [TestMethod]
        public void Structure_EmitsExtensionObjectAndChildren()
        {
            var values = Map(Body(Sample()));
            var speed = values[$"{P}.Speed"] as ExtensionObject?;
            Assert.IsNotNull(speed);
            Assert.AreEqual(new ExpandedNodeId($"DataTypes.{typeof(Measurement).FullName}.Binary", 2), speed.Value.TypeId);
            var decoded = StructureDecoder.ToJToken(speed.Value, Codec.Layout(typeof(Measurement).FullName!), false);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse("""{"Value":3.0,"Units":"rpm"}"""), decoded), decoded.ToString());
            Assert.AreEqual(3.0, values[$"{P}.Speed.Value"]);
            Assert.AreEqual("rpm", values[$"{P}.Speed.Units"]);
        }

        [TestMethod]
        public void NullStructure_NullsStructureAndLeaves()
        {
            var json = JObject.Parse(JsonUtility.GetJsonStringForObject(Sample(), true));
            json["Speed"] = JValue.CreateNull();
            var values = Map(Encoding.UTF8.GetBytes(json.ToString()));
            Assert.IsTrue(values[$"{P}.Speed"] == null);
            Assert.IsTrue(values[$"{P}.Speed.Value"] == null);
            Assert.IsTrue(values[$"{P}.Speed.Units"] == null);
        }

        [TestMethod]
        public void StructureArray_IsOneArrayVariable()
        {
            var values = Map(Body(Sample()));
            var history = values[$"{P}.History"];
            Assert.IsInstanceOfType<Array>(history);
            Assert.AreEqual(2, ((Array)history!).Length);
            Assert.IsFalse(values.Keys.Any(k => k.StartsWith($"{P}.History.")));
        }

        [TestMethod]
        public void JsonStringField_HoldsJson()
        {
            var values = Map(Body(Sample()));
            Assert.AreEqual("""{"a":1}""", values[$"{P}.Counters"]);
            Assert.AreEqual("[[1]]", values[$"{P}.Grid"]);
        }

        [TestMethod]
        public void Extras_AreSet()
        {
            var body = Body(Sample());
            var values = Map(body, 7);
            Assert.AreEqual(Received, ((DateTimeUtc)values[$"{P}.LastReceived"]!).ToDateTime());
            Assert.AreEqual(7UL, values[$"{P}.ReceivedCount"]);
            Assert.AreEqual(Encoding.UTF8.GetString(body), values[$"{P}.Raw"]);
        }

        [TestMethod]
        public void VersionSkew_ExtraAndMissingProperties()
        {
            var json = JObject.Parse(JsonUtility.GetJsonStringForObject(Sample(), true));
            json["NewField"] = 1;
            json.Remove("Cost");
            ((JObject)json["Speed"]!)["Extra"] = "x";
            var values = Map(Encoding.UTF8.GetBytes(json.ToString()));
            Assert.IsTrue(values[$"{P}.Cost"] == null);
            Assert.IsFalse(values.Keys.Any(k => k.EndsWith(".NewField")));
            Assert.AreEqual(3.0, values[$"{P}.Speed.Value"]);
            Assert.IsNotNull(values[$"{P}.Speed"] as ExtensionObject?);
        }

        [TestMethod]
        public void EnumOnTheWire()
        {
            foreach (var (wire, expected) in new (JToken, int)[] { ("Manual", 2), (2, 2), (7, 7) })
            {
                var json = JObject.Parse(JsonUtility.GetJsonStringForObject(Sample(), true));
                json["Mode"] = wire;
                var values = Map(Encoding.UTF8.GetBytes(json.ToString()));
                Assert.AreEqual(expected, values[$"{P}.Mode"], $"wire value {wire}");
            }
        }

        [TestMethod]
        public void NullMemberOfValueType_EncodesStructureWithDefault()
        {
            var json = JObject.Parse(JsonUtility.GetJsonStringForObject(Sample(), true));
            ((JObject)json["Speed"]!)["Value"] = JValue.CreateNull();
            var values = Map(Encoding.UTF8.GetBytes(json.ToString()));
            Assert.IsNotNull(values[$"{P}.Speed"] as ExtensionObject?);
            Assert.IsTrue(values[$"{P}.Speed.Value"] == null);
        }

        [TestMethod]
        public void NotAnObject_ReturnsFalse()
        {
            var mapper = new EventValueMapper(_model, Codec);
            Assert.IsFalse(mapper.TryMap(Pump, Encoding.UTF8.GetBytes("[1,2]"), Received, 1, out _));
            Assert.IsFalse(mapper.TryMap(Pump, Encoding.UTF8.GetBytes("not json"), Received, 1, out _));
            Assert.IsFalse(mapper.TryMap("Unknown.Event", Body(Sample()), Received, 1, out _));
        }

        [TestMethod]
        public void WrongValueType_ReturnsFalse()
        {
            var json = JObject.Parse(JsonUtility.GetJsonStringForObject(Sample(), true));
            json["Running"] = "yes";
            Assert.IsFalse(new EventValueMapper(_model, Codec).TryMap(Pump, Encoding.UTF8.GetBytes(json.ToString()), Received, 1, out _));
        }
    }
}
