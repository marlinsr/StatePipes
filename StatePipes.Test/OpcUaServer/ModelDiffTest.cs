using StatePipes.Messages;
using StatePipes.OpcUaServer.Model;
using StatePipes.Test.OpcUaServer.Messages;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ModelDiffTest
    {
        private static readonly string Pump = typeof(PumpStatusEvent).FullName!;
        private static readonly string Count = typeof(CountEvent).FullName!;
        private static readonly string SetSpeed = typeof(SetSpeedCommand).FullName!;

        private static AddressSpaceModel Model(TypeSerializationList description) => AddressSpaceModel.Build(description, null, false);

        /// <summary>A copy of a description that can be edited without touching the original.</summary>
        private static TypeSerializationList Copy(TypeSerializationList description) => TypeSerializationList.JsonDeserialize(description.JsonSerialize())!;

        private static IEnumerable<TypeDescription> Descriptions(TypeSerializationList description, string fullName) =>
            description.TypeSerializations.Where(s => s.HasTypeDescription(fullName)).Select(s => s.GetDescription(fullName));

        private static TypeSerializationList V1() => Describe.Types(typeof(PumpStatusEvent), typeof(CountEvent), typeof(SetSpeedCommand), typeof(StopCommand));

        [TestMethod]
        public void SameModel_IsEmpty()
        {
            var diff = ModelDiff.Between(Model(V1()), Model(Copy(V1())));
            Assert.IsTrue(diff.IsEmpty);
        }

        [TestMethod]
        public void AddedEvent_AddsItsNodes()
        {
            var current = Model(Describe.Types(typeof(PumpStatusEvent)));
            var next = Model(Describe.Types(typeof(PumpStatusEvent), typeof(CountEvent)));
            var diff = ModelDiff.Between(current, next);
            Assert.IsFalse(diff.IsEmpty);
            CollectionAssert.AreEqual(
                new[] { $"Events.{Count}", $"Events.{Count}.Count", $"Events.{Count}.LastReceived", $"Events.{Count}.ReceivedCount", $"Events.{Count}.Raw" },
                diff.AddedNodes.Select(n => n.Path).ToArray());
            Assert.AreEqual(0, diff.RemovedNodes.Count);
            Assert.AreEqual(0, diff.ReplacedNodes.Count);
        }

        [TestMethod]
        public void RemovedCommand_RemovesItsMethod()
        {
            var next = Copy(V1());
            next.TypeSerializations.RemoveAll(s => s.FullName == SetSpeed);
            var diff = ModelDiff.Between(Model(V1()), Model(next));
            CollectionAssert.AreEqual(new[] { $"Commands.{SetSpeed}" }, diff.RemovedNodes.Select(n => n.Path).ToArray());
            Assert.AreEqual(0, diff.AddedNodes.Count);
        }

        [TestMethod]
        public void FieldTypeChanged_ReplacesVariable_KeepsSiblings()
        {
            var next = Copy(V1());
            foreach (var description in Descriptions(next, Count))
                description.Properties = [new ParameterDescription("Count", typeof(double).FullName!, false, [])];
            var diff = ModelDiff.Between(Model(V1()), Model(next));
            CollectionAssert.AreEqual(new[] { $"Events.{Count}.Count" }, diff.ReplacedNodes.Select(n => n.Path).ToArray());
            Assert.AreEqual(0, diff.AddedNodes.Count);
            Assert.AreEqual(0, diff.RemovedNodes.Count);
        }

        [TestMethod]
        public void StructureFieldTypeChanged_ReplacesItsChildrenToo()
        {
            var next = Copy(V1());
            next.TypeSerializations.AddRange(Describe.Types(typeof(Messages.Other.MeasurementHolderEvent)).TypeSerializations);
            foreach (var description in Descriptions(next, Pump))
            {
                var index = description.Properties.FindIndex(p => p.Name == "Speed");
                description.Properties[index] = new ParameterDescription("Speed", typeof(Messages.Other.Measurement).FullName!, false, []);
            }
            var replaced = ModelDiff.Between(Model(V1()), Model(next)).ReplacedNodes.Select(n => n.Path).ToList();
            CollectionAssert.IsSubsetOf(new[] { $"Events.{Pump}.Speed", $"Events.{Pump}.Speed.Value", $"Events.{Pump}.Speed.Units" }, replaced);
            Assert.IsTrue(replaced.IndexOf($"Events.{Pump}.Speed") < replaced.IndexOf($"Events.{Pump}.Speed.Value"), "parents before children");
        }

        [TestMethod]
        public void StructureFieldAdded_ReplacesDataType_AndAddsChildVariable()
        {
            var next = Copy(V1());
            var measurement = typeof(Measurement).FullName!;
            foreach (var description in Descriptions(next, measurement))
                description.Properties.Add(new ParameterDescription("Min", typeof(double).FullName!, false, []));
            var diff = ModelDiff.Between(Model(V1()), Model(next));
            CollectionAssert.AreEqual(new[] { measurement }, diff.ReplacedDataTypes.ToArray());
            CollectionAssert.AreEqual(new[] { $"Events.{Pump}.Speed.Min" }, diff.AddedNodes.Select(n => n.Path).ToArray());
        }

        [TestMethod]
        public void EnumValueAdded_ReplacesEnumeration()
        {
            var next = Copy(V1());
            var mode = typeof(PumpMode).FullName!;
            foreach (var description in Descriptions(next, mode)) description.EnumValues.Add(new EnumValue("Service", 3));
            var diff = ModelDiff.Between(Model(V1()), Model(next));
            CollectionAssert.AreEqual(new[] { mode }, diff.ReplacedDataTypes.ToArray());
            Assert.AreEqual(0, diff.ReplacedNodes.Count);
        }

        [TestMethod]
        public void DataTypes_AddedAndRemoved()
        {
            var current = Model(Describe.Types(typeof(CountEvent)));
            var next = Model(Describe.Types(typeof(SetSpeedCommand)));
            var diff = ModelDiff.Between(current, next);
            CollectionAssert.AreEqual(new[] { typeof(Measurement).FullName }, diff.AddedDataTypes.ToArray());
            Assert.AreEqual(0, diff.RemovedDataTypes.Count);
            var back = ModelDiff.Between(next, current);
            CollectionAssert.AreEqual(new[] { typeof(Measurement).FullName }, back.RemovedDataTypes.ToArray());
        }

        [TestMethod]
        public void Removed_ChildrenBeforeParents()
        {
            var current = Model(Describe.Types(typeof(PumpStatusEvent)));
            var diff = ModelDiff.Between(current, AddressSpaceModel.Empty);
            var removed = diff.RemovedNodes.Select(n => n.Path).ToList();
            Assert.IsTrue(removed.IndexOf($"Events.{Pump}.Speed.Value") < removed.IndexOf($"Events.{Pump}.Speed"));
            Assert.IsTrue(removed.IndexOf($"Events.{Pump}.Speed") < removed.IndexOf($"Events.{Pump}"));
            Assert.AreEqual($"Events.{Pump}", removed[^1]);
        }
    }
}
