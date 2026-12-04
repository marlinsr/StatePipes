using StatePipes.BrokerProxy;
using StatePipes.Comms;
using StatePipes.Comms.Internal;
using StatePipes.Common;
using System.Collections.Concurrent;
using System.Text;

namespace StatePipes.Test.OpcUaServer
{
    /// <summary>Stands in for the broker side of a service: keeps the event and response consumers and records sends.</summary>
    internal sealed class FakeServiceChannel : ISimpleConnectionChannel
    {
        public bool Open { get; set; } = true;
        public bool IsOpen => Open;
        public SimpleMessageReceived? EventConsumer { get; private set; }
        public SimpleMessageReceived? ResponseConsumer { get; private set; }
        public ConcurrentDictionary<CommunicationsType, string> Buses { get; } = new();
        public ConcurrentQueue<(byte[] Body, string RoutingKey, string ReplyToRaw, string ExchangeName)> Sent { get; } = new();

        public void ConfigureBus(Guid id, CommunicationsType commsType, string exchangeName, SimpleMessageReceived? consumeMethod = null, List<string>? routingKeys = null, bool autoDelete = false)
        {
            Buses[commsType] = exchangeName;
            if (commsType == CommunicationsType.Event) EventConsumer = consumeMethod;
            if (commsType == CommunicationsType.Response) ResponseConsumer = consumeMethod;
        }

        public void Send(byte[] body, string routingKey, ReadOnlyMemory<byte> replyToRaw, string exchangeName) =>
            Sent.Enqueue((body, routingKey, Encoding.UTF8.GetString(replyToRaw.Span), exchangeName));

        public Task<bool> BusExistsAsync(string exchangeName, CancellationToken ct) => Task.FromResult(true);

        public void DeliverEvent(string type, object message) => EventConsumer!(Body(message), type, ReadOnlyMemory<byte>.Empty);
        public void DeliverResponse(string type, object message) => ResponseConsumer!(Body(message), type, ReadOnlyMemory<byte>.Empty);
        public static byte[] Body(object message) => Encoding.UTF8.GetBytes(JsonUtility.GetJsonStringForObject(message, true));

        public void Dispose() => Open = false;
    }

    /// <summary>Hands out <see cref="FakeServiceChannel"/>s and can be told to fail.</summary>
    internal sealed class FakeServiceChannelFactory
    {
        public List<FakeServiceChannel> Created { get; } = [];
        public bool Fail { get; set; }

        public ISimpleConnectionChannel Create(BusConfig busConfig, Action<ISimpleConnectionChannel>? configureBuses, CancellationToken ct)
        {
            if (Fail) throw new InvalidOperationException("broker unreachable");
            FakeServiceChannel channel = new();
            configureBuses?.Invoke(channel);
            lock (Created) Created.Add(channel);
            return channel;
        }

        public FakeServiceChannel Wait(int index = 0)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (Created) if (Created.Count > index) return Created[index];
                if (DateTime.UtcNow > deadline) Assert.Fail($"Channel {index} was never created");
                Thread.Sleep(10);
            }
        }
    }
}
