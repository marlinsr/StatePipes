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
    public class CommandEncoderTest
    {
        private readonly AddressSpaceModel _model = AddressSpaceModel.Build(Describe.Types(typeof(SetSpeedCommand), typeof(StopCommand), typeof(SetModeCommand)), null, false);
        private StructureCodec Codec => StructureCodec.Build(_model, 2);
        private CommandEncoder NewEncoder() => new(_model, Codec);

        private Variant MeasurementArgument(double value, string units)
        {
            StructureEncoder.TryEncode(JObject.Parse($$"""{"Value":{{value}},"Units":"{{units}}"}"""), Codec.Layout(typeof(Measurement).FullName!), false, out var variant);
            return variant;
        }

        private static JToken Json(byte[] body) => JToken.Parse(Encoding.UTF8.GetString(body));

        [TestMethod]
        public void StructureAndDuration_EncodeToServiceJson()
        {
            var status = NewEncoder().TryEncode(typeof(SetSpeedCommand).FullName!, [MeasurementArgument(3.0, "rpm"), new Variant(1500.0)], out var body);
            Assert.AreEqual(StatusCodes.Good, status.Code);
            var expected = JObject.Parse("""{"Speed":{"Value":3.0,"Units":"rpm"},"Ramp":"00:00:01.5000000"}""");
            Assert.IsTrue(JToken.DeepEquals(expected, Json(body)), Encoding.UTF8.GetString(body));
            var command = (SetSpeedCommand)JsonUtility.GetObjectFromJson(Encoding.UTF8.GetString(body), typeof(SetSpeedCommand))!;
            Assert.AreEqual(new SetSpeedCommand(new Measurement(3.0, "rpm"), TimeSpan.FromMilliseconds(1500)), command);
        }

        [TestMethod]
        public void NoArguments_EncodesEmptyObject()
        {
            Assert.AreEqual(StatusCodes.Good, NewEncoder().TryEncode(typeof(StopCommand).FullName!, [], out var body).Code);
            Assert.IsTrue(JToken.DeepEquals(new JObject(), Json(body)));
        }

        [TestMethod]
        public void NullNullableStructure_IsJsonNull()
        {
            Assert.AreEqual(StatusCodes.Good, NewEncoder().TryEncode(typeof(SetModeCommand).FullName!, [new Variant(1), Variant.Null], out var body).Code);
            Assert.AreEqual(JTokenType.Null, Json(body)["Limit"]!.Type);
        }

        [TestMethod]
        public void WrongType_IsInvalidArgument()
        {
            var status = NewEncoder().TryEncode(typeof(SetSpeedCommand).FullName!, [MeasurementArgument(3.0, "rpm"), new Variant("soon")], out _);
            Assert.AreEqual(StatusCodes.BadInvalidArgument, status.Code);
        }

        [TestMethod]
        public void WrongStructure_IsInvalidArgument()
        {
            ExtensionObject other = new(new ExpandedNodeId("DataTypes.Other.Binary", 2), new byte[] { 0, 0, 0, 0 }.ToByteString());
            var status = NewEncoder().TryEncode(typeof(SetSpeedCommand).FullName!, [new Variant(other), new Variant(1500.0)], out _);
            Assert.AreEqual(StatusCodes.BadInvalidArgument, status.Code);
        }

        [TestMethod]
        public void WrongArgumentCount_IsInvalidArgument()
        {
            Assert.AreEqual(StatusCodes.BadInvalidArgument, NewEncoder().TryEncode(typeof(SetSpeedCommand).FullName!, [new Variant(1500.0)], out _).Code);
        }

        [TestMethod]
        public void Enum_EncodesAsInteger()
        {
            Assert.AreEqual(StatusCodes.Good, NewEncoder().TryEncode(typeof(SetModeCommand).FullName!, [new Variant(1), MeasurementArgument(5, "bar")], out var body).Code);
            Assert.AreEqual(1, (int)Json(body)["Mode"]!);
            var command = (SetModeCommand)JsonUtility.GetObjectFromJson(Encoding.UTF8.GetString(body), typeof(SetModeCommand))!;
            Assert.AreEqual(PumpMode.Auto, command.Mode);
        }
    }
}
