using Opc.Ua;
using StatePipes.Comms;
using StatePipes.Comms.Internal;
using StatePipes.OpcUaServer;
using StatePipes.ProcessLevelServices;
using StatePipes.Test.IntegrationService;
using System.Net.Sockets;

namespace StatePipes.Test.OpcUaServer
{
    /// <summary>
    /// A real StatePipes service on a real broker, served by the OPC UA server and driven by an OPC UA client. The
    /// broker comes from <c>STATEPIPES_TEST_BROKER</c> (default <c>amqps://amqp09-broker/VirtualHardware</c>); the test
    /// is inconclusive when it cannot be reached. The client certificate and password file are taken from
    /// <c>STATEPIPES_TEST_CERTS</c>, or else from the first StatePipes tool's Certs folder under ProgramData that holds
    /// both (StatePipes.Explorer's first), because inside the test host StatePipes would look in the test host's own folders.
    /// </summary>
    [TestClass]
    [TestCategory(TestCategories.Integration)]
    public class OpcUaServerIntegrationTest
    {
        private const string DefaultBroker = "amqps://amqp09-broker/VirtualHardware";
        private const string CertFile = "amqpuser.amqp09-broker.client.p12";
        private const string PasswordFile = "CommonPassword.txt";

        private static async Task<bool> ReachableAsync(Uri broker)
        {
            var port = broker.IsDefaultPort || broker.Port <= 0 ? (broker.Scheme == "ssl" ? 9093 : 5671) : broker.Port;
            try
            {
                using TcpClient tcp = new();
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                await tcp.ConnectAsync(broker.Host, port, timeout.Token);
                return true;
            }
            catch (Exception) { return false; }
        }

        private static string? FindCertsDirectory()
        {
            if (Environment.GetEnvironmentVariable("STATEPIPES_TEST_CERTS") is { Length: > 0 } configured) return configured;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StatePipes");
            if (!Directory.Exists(root)) return null;
            // StatePipes.Explorer's first: it is the tool the DeveloperGuide sets up with the broker's client certificate.
            return Directory.GetDirectories(root).OrderBy(d => Path.GetFileName(d) == "StatePipes.Explorer" ? 0 : 1).Select(d => Path.Combine(d, "Certs"))
                .FirstOrDefault(d => File.Exists(Path.Combine(d, CertFile)) && File.Exists(Path.Combine(d, PasswordFile)));
        }

        private static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan within, string what)
        {
            var deadline = DateTime.UtcNow + within;
            while (!await condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for {what}");
                await Task.Delay(100);
            }
        }

        [TestMethod]
        public async Task CommandRoundTrip_ShowsEventAndStateChange()
        {
            var brokerUri = Environment.GetEnvironmentVariable("STATEPIPES_TEST_BROKER") is { Length: > 0 } b ? b : DefaultBroker;
            if (!await ReachableAsync(new Uri(brokerUri))) Assert.Inconclusive($"Broker {brokerUri} is not reachable");
            var certs = FindCertsDirectory();
            if (certs == null) Assert.Inconclusive($"No folder with {CertFile} and {PasswordFile}; set STATEPIPES_TEST_CERTS");
            var cert = Path.Combine(certs, CertFile);
            var password = Path.Combine(certs, PasswordFile);
            var exchange = $"StatePipes.Test.OpcUaServer.{Guid.NewGuid():N}";
            ServiceConfiguration configuration = new(new BusConfig(brokerUri, exchange, cert, password),
                typeof(TestPumpSetup).Assembly.GetName().Name!, typeof(TestPumpSetup).FullName!, [], [], new ServiceArgs(null));
            StatePipesService service = new("OpcUaServerIntegration", configuration);
            service.Start();
            using CancellationTokenSource cts = new();
            await using var fixture = await ServerFixture.StartAsync(busConfig: new BusConfig(brokerUri, exchange, cert, password));
            using ServiceClient client = new(fixture.Settings.BusConfig, fixture.Settings.HeartbeatTimeout, TimeProvider.System);
            var run = new ServiceBinding(fixture.Settings, client, fixture.NodeManager, TimeProvider.System).RunAsync(cts.Token);
            try
            {
                await using var opcUa = await fixture.ConnectAsync();
                async Task<object?> Read(string path) => (await opcUa.ReadAsync(fixture.Node(path))).WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy);
                var start = $"Commands.{typeof(StartPumpCommand).FullName}";
                await WaitForAsync(async () => await Read("Status.Connected") is true, TimeSpan.FromSeconds(10), "Connected");
                await WaitForAsync(async () => StatusCode.IsGood((await opcUa.ReadAsync(fixture.Node(start), Attributes.NodeClass)).StatusCode), TimeSpan.FromSeconds(10), "discovery");
                Assert.AreEqual(StatusCodes.Good, (await opcUa.CallAsync(fixture.Node("Commands"), fixture.Node(start))).Code);

                var machines = await opcUa.BrowseNamesAsync(fixture.Node("StateMachines"));
                await WaitForAsync(async () => (machines = await opcUa.BrowseNamesAsync(fixture.Node("StateMachines"))).Count == 1, TimeSpan.FromSeconds(5), "the state machine");
                await WaitForAsync(async () => await Read($"StateMachines.{machines[0]}.CurrentState") as string == "RunningState", TimeSpan.FromSeconds(5), "RunningState");
                // Discovery's status refresh is not a transition; the start is the only one.
                Assert.AreEqual("IdleState", await Read($"StateMachines.{machines[0]}.PreviousState"));
                Assert.AreEqual(1UL, await Read($"StateMachines.{machines[0]}.TransitionCount"));
                await WaitForAsync(async () => await Read($"Events.{typeof(PumpRunningEvent).FullName}.Speed") is 42, TimeSpan.FromSeconds(5), "PumpRunningEvent.Speed");
            }
            finally
            {
                cts.Cancel();
                try { await run; } catch (OperationCanceledException) { }
                service.Stop();
            }
        }
    }
}
