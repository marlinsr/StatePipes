using Autofac;
using StatePipes.Comms;
using StatePipes.Interfaces;
using StatePipes.StateMachine;

namespace StatePipes.Test.IntegrationService
{
    /// <summary>A pump that starts on command and announces it is running: the smallest service with a command, a state change and an event.</summary>
    public interface ITestPumpMachine : IStateMachine { }

    public class StartPumpCommand : BaseTriggerCommand<ITestPumpMachine> { }

    public class PumpRunningEvent(int speed) : IEvent
    {
        public int Speed { get; } = speed;
    }

    internal class IdleState : BaseStateMachineState<ITestPumpMachine>, IFirstStateForStateMachine
    {
        [PermitIf(typeof(RunningState))]
        private bool OnStart(StartPumpCommand trigger, BusConfig? responseInfo) => true;
    }

    internal class RunningState : BaseStateMachineState<ITestPumpMachine>
    {
        public const int Speed = 42;

        [IgnoreIf]
        private bool OnStart(StartPumpCommand trigger, BusConfig? responseInfo) => true;

        public override void OnEntry() => PublishEvent(new PumpRunningEvent(Speed));
    }

    public class TestPumpSetup : IContainerSetup
    {
        public void Register(ContainerBuilder containerBuilder) { }
        public void Build(IContainer container) { }
    }
}
