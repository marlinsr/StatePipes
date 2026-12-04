using Microsoft.Extensions.Logging;
using Opc.Ua;
using StatePipes.Comms;
using StatePipes.OpcUaServer;
using StatePipes.OpcUaServer.Server;
using System.Net;
using System.Net.Sockets;

namespace StatePipes.Test.OpcUaServer
{
    /// <summary>The StatePipes OPC UA server hosted in the test process on a free port, with a PKI of its own.</summary>
    internal sealed class ServerFixture : IAsyncDisposable
    {
        public const string Exchange = "PumpService";
        private readonly ITelemetryContext _telemetry = DefaultTelemetry.Create(builder => builder.SetMinimumLevel(LogLevel.Warning));
        private readonly string _root = Path.Combine(Path.GetTempPath(), "OpcUaServerFixture", Guid.NewGuid().ToString("N"));
        private StatePipesOpcUaServer? _server;

        public ServerSettings Settings { get; private set; } = null!;
        public StatePipesOpcUaServer Server => _server!;
        public ServiceNodeManager NodeManager => _server!.NodeManager!;
        public ushort NamespaceIndex => NodeManager.NamespaceIndex;
        public string EndpointUrl => $"opc.tcp://localhost:{Settings.Port}/StatePipes";
        public string ClientPkiPath => Path.Combine(_root, "client-pki");
        public NodeId Node(string path) => new(path, NamespaceIndex);
        public NodeId Root => new(Settings.Exchange, NamespaceIndex);

        public static async Task<ServerFixture> StartAsync(bool allowInsecure = true, bool allowAnonymous = true, string? userName = null, string? password = null, BusConfig? busConfig = null)
        {
            ServerFixture fixture = new();
            fixture.Settings = new ServerSettings
            {
                BusConfig = busConfig ?? new BusConfig("amqps://broker", Exchange, "c.p12", "p.txt"),
                HostName = "localhost",
                Port = FreePort(),
                PkiPath = Path.Combine(fixture._root, "server-pki"),
                AutoAcceptUntrusted = true,
                AllowInsecure = allowInsecure,
                AllowAnonymous = allowAnonymous,
                UserName = userName,
                Password = password,
            };
            fixture._server = await ServerHost.StartAsync(fixture.Settings, fixture._telemetry, CancellationToken.None);
            return fixture;
        }

        private static int FreePort()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public Task<TestClient> ConnectAsync(MessageSecurityMode mode = MessageSecurityMode.None, IUserIdentity? identity = null) =>
            TestClient.ConnectAsync(EndpointUrl, ClientPkiPath, mode, identity, _telemetry);

        public async ValueTask DisposeAsync()
        {
            if (_server != null)
            {
                await _server.StopAsync(CancellationToken.None);
                _server.Dispose();
                _server = null;
            }
            try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
