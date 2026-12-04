using Opc.Ua;
using StatePipes.Messages;
using StatePipes.OpcUaServer.Model;
using StatePipes.Test.OpcUaServer.Messages;
using System.Text.RegularExpressions;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class AddressSpaceModelTest
    {
        private static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        private static readonly string MeasurementName = typeof(Measurement).FullName!;

        private static AddressSpaceModel Build(params Type[] types) => AddressSpaceModel.Build(Describe.Types(types), null, false);

        private static NodeSpec Node(AddressSpaceModel model, string path) =>
            model.Nodes.SingleOrDefault(n => n.Path == path) ?? throw new AssertFailedException($"No node {path}");

        [TestMethod]
        public void BuiltIns_MapToOpcUaTypes()
        {
            var model = Build(typeof(PumpStatusEvent));
            Assert.AreEqual(DataTypeIds.Boolean, Node(model, $"Events.{Pump}.Running").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.Duration, Node(model, $"Events.{Pump}.Uptime").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.Double, Node(model, $"Events.{Pump}.Cost").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.DateTime, Node(model, $"Events.{Pump}.At").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.Int32, Node(model, $"Events.{Pump}.Alarm").Type!.BuiltInDataTypeId);
            var alarm = model.EventFields[Pump].Single(f => f.Name == "Alarm");
            Assert.IsTrue(alarm.IsNullable);
            Assert.AreEqual(MappedKind.BuiltIn, alarm.Type.Kind);
        }

        [TestMethod]
        public void Enum_IsDeclaredEnumeration()
        {
            var model = Build(typeof(PumpStatusEvent));
            var mode = Node(model, $"Events.{Pump}.Mode").Type!;
            Assert.AreEqual(MappedKind.Enumeration, mode.Kind);
            Assert.AreEqual(typeof(PumpMode).FullName, mode.DeclaredTypeFullName);
            var declared = model.Enumerations.Single(e => e.FullName == typeof(PumpMode).FullName);
            CollectionAssert.AreEqual(new[] { "Off=0", "Auto=1", "Manual=2" }, declared.Values.Select(v => $"{v.Name}={v.Value}").ToArray());
        }

        [TestMethod]
        public void ValueObject_IsDeclaredStructure_WithMemberChildren()
        {
            var model = Build(typeof(PumpStatusEvent));
            var speed = Node(model, $"Events.{Pump}.Speed");
            Assert.AreEqual(NodeSpecKind.Variable, speed.Kind);
            Assert.AreEqual(MappedKind.Structure, speed.Type!.Kind);
            Assert.AreEqual(MeasurementName, speed.Type.DeclaredTypeFullName);
            Assert.AreEqual("Speed", speed.JsonPath);
            var value = Node(model, $"Events.{Pump}.Speed.Value");
            Assert.AreEqual($"Events.{Pump}.Speed", value.ParentPath);
            Assert.AreEqual(DataTypeIds.Double, value.Type!.BuiltInDataTypeId);
            Assert.AreEqual("Speed.Value", value.JsonPath);
            Assert.AreEqual(DataTypeIds.String, Node(model, $"Events.{Pump}.Speed.Units").Type!.BuiltInDataTypeId);
            var measurement = model.Structures.Single(s => s.FullName == MeasurementName);
            CollectionAssert.AreEqual(new[] { "Value", "Units" }, measurement.Fields.Select(f => f.Name).ToArray());
            Assert.AreEqual("Measurement", measurement.BrowseName);
        }

        [TestMethod]
        public void ListOfValueObjects_IsStructureArray_WithoutChildren()
        {
            var model = Build(typeof(PumpStatusEvent));
            var history = Node(model, $"Events.{Pump}.History").Type!;
            Assert.AreEqual(MappedKind.Structure, history.Kind);
            Assert.AreEqual(MeasurementName, history.DeclaredTypeFullName);
            Assert.IsTrue(history.IsArray);
            Assert.IsFalse(model.Nodes.Any(n => n.Path.StartsWith($"Events.{Pump}.History.")));
        }

        [TestMethod]
        public void JsonFallbacks()
        {
            var model = Build(typeof(PumpStatusEvent));
            var counters = Node(model, $"Events.{Pump}.Counters").Type!;
            var grid = Node(model, $"Events.{Pump}.Grid").Type!;
            Assert.AreEqual(MappedKind.JsonString, counters.Kind);
            Assert.AreEqual(DataTypeIds.String, counters.BuiltInDataTypeId);
            Assert.IsFalse(counters.IsArray);
            Assert.AreEqual(MappedKind.JsonString, grid.Kind);
        }

        [TestMethod]
        public void RecursiveType_IsJsonString()
        {
            var model = Build(typeof(LinkedEvent));
            Assert.AreEqual(MappedKind.JsonString, Node(model, $"Events.{typeof(LinkedEvent).FullName}.Head").Type!.Kind);
            Assert.IsFalse(model.Structures.Any(s => s.FullName == typeof(Messages.Node).FullName));
        }

        [TestMethod]
        public void TooDeep_IsJsonString()
        {
            var model = Build(typeof(DeepEvent));
            Assert.AreEqual(MappedKind.JsonString, Node(model, $"Events.{typeof(DeepEvent).FullName}.A").Type!.Kind);
            Assert.IsFalse(model.Structures.Any(s => s.FullName == typeof(L1).FullName));
        }

        [TestMethod]
        public void EightLevels_AreStillStructures()
        {
            // L2 holds L3 ... L9: eight levels of structure, the deepest allowed.
            var model = Build(typeof(L2Holder));
            Assert.AreEqual(MappedKind.Structure, Node(model, $"Events.{typeof(L2Holder).FullName}.A").Type!.Kind);
            Assert.AreEqual(8, model.Structures.Count);
        }

        [TestMethod]
        public void Structures_InDependencyOrder()
        {
            var model = Build(typeof(L2Holder));
            var order = model.Structures.Select(s => s.FullName).ToList();
            foreach (var structure in model.Structures)
                foreach (var field in structure.Fields.Where(f => f.Type.Kind == MappedKind.Structure))
                    Assert.IsTrue(order.IndexOf(field.Type.DeclaredTypeFullName!) < order.IndexOf(structure.FullName),
                        $"{field.Type.DeclaredTypeFullName} must come before {structure.FullName}");
            Assert.AreEqual(typeof(L9).FullName, order[0]);
        }

        [TestMethod]
        public void FrameworkMessages_Excluded()
        {
            var model = Build(typeof(HeartbeatEvent), typeof(GetSelfDescriptionCommand), typeof(StateStatusEvent), typeof(PumpStatusEvent));
            CollectionAssert.AreEqual(new[] { Pump }, model.EventFields.Keys.ToArray());
            Assert.AreEqual(0, model.CommandArguments.Count);
            Assert.IsFalse(model.Nodes.Any(n => n.Path.StartsWith("Commands.")));
        }

        [TestMethod]
        public void Commands_AreMethodsWithTopLevelArguments()
        {
            var model = Build(typeof(SetSpeedCommand), typeof(StopCommand));
            var setSpeed = Node(model, $"Commands.{typeof(SetSpeedCommand).FullName}");
            Assert.AreEqual(NodeSpecKind.Method, setSpeed.Kind);
            Assert.AreEqual("Commands", setSpeed.ParentPath);
            Assert.AreEqual("SetSpeedCommand", setSpeed.BrowseName);
            CollectionAssert.AreEqual(new[] { "Speed", "Ramp" }, setSpeed.Arguments.Select(a => a.Name).ToArray());
            Assert.AreEqual(MappedKind.Structure, setSpeed.Arguments[0].Type.Kind);
            Assert.AreEqual(MeasurementName, setSpeed.Arguments[0].Type.DeclaredTypeFullName);
            Assert.AreEqual(DataTypeIds.Duration, setSpeed.Arguments[1].Type.BuiltInDataTypeId);
            Assert.AreEqual(0, Node(model, $"Commands.{typeof(StopCommand).FullName}").Arguments.Count);
            Assert.IsTrue(model.Structures.Any(s => s.FullName == MeasurementName));
        }

        [TestMethod]
        public void CommandFilter_And_ReadOnly()
        {
            var description = Describe.Types(typeof(SetSpeedCommand), typeof(StopCommand));
            var filtered = AddressSpaceModel.Build(description, new Regex("Stop"), false);
            CollectionAssert.AreEqual(new[] { typeof(StopCommand).FullName }, filtered.CommandArguments.Keys.ToArray());
            var readOnly = AddressSpaceModel.Build(description, null, true);
            Assert.AreEqual(0, readOnly.CommandArguments.Count);
            Assert.IsFalse(readOnly.Nodes.Any(n => n.Kind == NodeSpecKind.Method));
        }

        [TestMethod]
        public void NestedTypeAndCollision_Names()
        {
            var model = Build(typeof(Outer.InnerEvent), typeof(PumpStatusEvent), typeof(Messages.Other.PumpStatusEvent));
            var inner = Node(model, $"Events.{typeof(Outer.InnerEvent).FullName}");
            Assert.AreEqual("InnerEvent", inner.BrowseName);
            var first = Node(model, $"Events.{Pump}");
            var second = Node(model, $"Events.{typeof(Messages.Other.PumpStatusEvent).FullName}");
            Assert.AreEqual(Pump, first.BrowseName);
            Assert.AreEqual(typeof(Messages.Other.PumpStatusEvent).FullName, second.BrowseName);
            Assert.AreNotEqual(first.Path, second.Path);
        }

        [TestMethod]
        public void EventExtras_Exist()
        {
            var model = Build(typeof(CountEvent));
            var e = typeof(CountEvent).FullName;
            Assert.AreEqual(DataTypeIds.DateTime, Node(model, $"Events.{e}.LastReceived").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.UInt64, Node(model, $"Events.{e}.ReceivedCount").Type!.BuiltInDataTypeId);
            Assert.AreEqual(DataTypeIds.String, Node(model, $"Events.{e}.Raw").Type!.BuiltInDataTypeId);
            Assert.IsNull(Node(model, $"Events.{e}.Raw").JsonPath);
        }

        [TestMethod]
        public void Paths_AreStable()
        {
            var a = Build(typeof(PumpStatusEvent), typeof(SetSpeedCommand));
            var b = Build(typeof(PumpStatusEvent), typeof(SetSpeedCommand));
            CollectionAssert.AreEqual(a.Nodes.Select(n => n.Path).ToArray(), b.Nodes.Select(n => n.Path).ToArray());
        }

        [TestMethod]
        public void Nodes_ParentsBeforeChildren()
        {
            var model = Build(typeof(PumpStatusEvent), typeof(SetSpeedCommand));
            HashSet<string> seen = [AddressSpaceModel.EventsPath, AddressSpaceModel.CommandsPath];
            foreach (var node in model.Nodes)
            {
                Assert.IsTrue(seen.Contains(node.ParentPath), $"{node.Path} before its parent {node.ParentPath}");
                seen.Add(node.Path);
            }
        }

        [TestMethod]
        public void Empty_HasNothing()
        {
            Assert.AreEqual(0, AddressSpaceModel.Empty.Nodes.Count);
            Assert.AreEqual(0, AddressSpaceModel.Empty.Structures.Count);
        }

        [TestMethod]
        public void FieldsNamedLikeServerVariables_KeepPathsUnique()
        {
            var model = AddressSpaceModel.Build(Describe.Types(typeof(ReservedNamesEvent)), null, false);
            var paths = model.Nodes.Select(n => n.Path).ToList();
            Assert.AreEqual(paths.Count, paths.Distinct().Count(), string.Join(", ", paths));
            Assert.AreEqual(3, model.EventFields[typeof(ReservedNamesEvent).FullName!].Count);
            Assert.IsTrue(ModelDiff.Between(model, model).IsEmpty);
        }
    }

    public record L2Holder(L2 A) : StatePipes.Interfaces.IEvent;
}
