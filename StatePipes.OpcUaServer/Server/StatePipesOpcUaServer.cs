using Opc.Ua;
using Opc.Ua.Server;
using System.Security.Cryptography;
using System.Text;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer.Server
{
    /// <summary>
    /// The OPC UA server for one StatePipes service: a standard server with one node manager for the service's
    /// namespace, and the username check when a username is configured.
    /// </summary>
    internal sealed class StatePipesOpcUaServer : StandardServer
    {
        private readonly ServerSettings _settings;

        public StatePipesOpcUaServer(ITelemetryContext telemetry, ServerSettings settings) : base(telemetry)
        {
            _settings = settings;
            AddNodeManager(new NodeManagerFactory(this));
        }

        /// <summary>Set when the server starts and its node manager factory runs.</summary>
        public ServiceNodeManager? NodeManager { get; private set; }

        private sealed class NodeManagerFactory(StatePipesOpcUaServer owner) : INodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [owner._settings.NamespaceUri];

            public INodeManager Create(IServerInternal server, ApplicationConfiguration configuration) =>
                owner.NodeManager = new ServiceNodeManager(server, configuration, owner._settings);
        }

        protected override void OnServerStarted(IServerInternal server)
        {
            base.OnServerStarted(server);
            // Anonymous tokens are accepted only on endpoints that offer the Anonymous policy, which AllowAnonymous controls.
            server.IdentityRegistry.RegisterDefaultAuthenticators(VerifyUserName, null, null);
        }

        /// <summary>Accepts only the one configured user; the stack only offers UserName tokens when one is configured.</summary>
        private ValueTask<IUserIdentity> VerifyUserName(UserNameIdentityTokenHandler token, CancellationToken ct)
        {
            var password = token.DecryptedPassword ?? [];
            if (_settings.UserName != null && !string.IsNullOrEmpty(_settings.Password) && token.UserName == _settings.UserName
                && CryptographicOperations.FixedTimeEquals(password, Encoding.UTF8.GetBytes(_settings.Password)))
                return ValueTask.FromResult<IUserIdentity>(new UserIdentity(token));
            Log?.LogWarning($"Refused OPC UA user {token.UserName}");
            throw new ServiceResultException(StatusCodes.BadUserAccessDenied, "Invalid username or password");
        }

        protected override ServerProperties LoadServerProperties() => new()
        {
            ManufacturerName = "StatePipes",
            ProductName = "StatePipes.OpcUaServer",
            ProductUri = "urn:statepipes:opcuaserver",
            SoftwareVersion = Utils.GetAssemblySoftwareVersion(),
            BuildNumber = Utils.GetAssemblyBuildNumber(),
            BuildDate = Utils.GetAssemblyTimestamp()
        };
    }
}
