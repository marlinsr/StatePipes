using StatePipes.Interfaces;
using StatePipes.Messages;
using StatePipes.SelfDescription;

namespace StatePipes.Test.OpcUaServer.Messages
{
    public enum PumpMode { Off, Auto, Manual }

    public record Measurement(double Value, string Units);

    public record PumpStatusEvent(Measurement Speed, bool Running, PumpMode Mode, TimeSpan Uptime, decimal Cost, DateTimeOffset At,
        int? Alarm, List<Measurement> History, Dictionary<string, int> Counters, int[,] Grid) : IEvent;

    public record SetSpeedCommand(Measurement Speed, TimeSpan Ramp) : ICommand;

    public record StopCommand() : ICommand;

    public record SetModeCommand(PumpMode Mode, Measurement? Limit) : ICommand;

    public record Node(string Name, Node? Next);

    public record LinkedEvent(Node Head) : IEvent;

    public record L9(int X);
    public record L8(L9 Next);
    public record L7(L8 Next);
    public record L6(L7 Next);
    public record L5(L6 Next);
    public record L4(L5 Next);
    public record L3(L4 Next);
    public record L2(L3 Next);
    public record L1(L2 Next);
    public record DeepEvent(L1 A) : IEvent;

    public class Outer
    {
        public record InnerEvent(int X) : IEvent;
    }

    public record CountEvent(int Count) : IEvent;

    /// <summary>Fields named like the server's own per-event variables.</summary>
    public record ReservedNamesEvent(string Raw, int ReceivedCount, DateTime LastReceived) : IEvent;

    /// <summary>Builds a service's self-description from compiled message types, as the service itself does.</summary>
    internal static class Describe
    {
        public static TypeSerializationList Types(params Type[] types)
        {
            TypeSerializationConverter converter = new();
            return new TypeSerializationList([.. types.Select(converter.CreateFromType)]);
        }
    }
}

namespace StatePipes.Test.OpcUaServer.Messages.Other
{
    public record PumpStatusEvent(int Pressure) : IEvent;

    /// <summary>Same members as Messages.Measurement, in another namespace.</summary>
    public record Measurement(double Value, string Units);

    public record MeasurementHolderEvent(Measurement M) : IEvent;
}
