using Opc.Ua;
using Opc.Ua.Configuration;

namespace StatePipes.OpcUaServer.Server
{
    /// <summary>Builds the server's configuration from <see cref="ServerSettings"/> and starts it.</summary>
    internal static class ServerHost
    {
        /// <exception cref="InvalidOperationException">Neither anonymous sessions nor a username are allowed, so no client could connect.</exception>
        public static async Task<StatePipesOpcUaServer> StartAsync(ServerSettings settings, ITelemetryContext telemetry, CancellationToken ct)
        {
            // With no user token policy the stack would fall back to Anonymous, which is refused unless configured.
            if (!settings.AllowAnonymous && string.IsNullOrEmpty(settings.UserName))
                throw new InvalidOperationException("No client could open a session: set OPCUA_ANONYMOUS=true or OPCUA_USERNAME and OPCUA_PASSWORD");
            if (!string.IsNullOrEmpty(settings.UserName) && string.IsNullOrEmpty(settings.Password))
                throw new InvalidOperationException("OPCUA_USERNAME is set without a password: set OPCUA_PASSWORD or OPCUA_PASSWORD_PATH");
            var configuration = await BuildConfigurationAsync(settings, telemetry, ct);
            StatePipesOpcUaServer server = new(telemetry, settings);
            await server.StartAsync(configuration, ct);
            return server;
        }

        public static string EndpointUrl(ServerSettings settings) => $"opc.tcp://{settings.HostName}:{settings.Port}/StatePipes";

        private static async Task<ApplicationConfiguration> BuildConfigurationAsync(ServerSettings settings, ITelemetryContext telemetry, CancellationToken ct)
        {
            var pki = settings.PkiPath;
            List<ServerSecurityPolicy> policies =
            [
                new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.Sign, SecurityPolicyUri = SecurityPolicies.Basic256Sha256 },
                new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.SignAndEncrypt, SecurityPolicyUri = SecurityPolicies.Basic256Sha256 },
            ];
            if (settings.AllowInsecure) policies.Add(new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None });
            List<UserTokenPolicy> tokens = [];
            if (settings.AllowAnonymous) tokens.Add(new UserTokenPolicy { TokenType = UserTokenType.Anonymous });
            if (!string.IsNullOrEmpty(settings.UserName))
                tokens.Add(new UserTokenPolicy { TokenType = UserTokenType.UserName, SecurityPolicyUri = SecurityPolicies.Basic256Sha256 });

            ApplicationConfiguration configuration = new(telemetry)
            {
                ApplicationName = settings.ApplicationName,
                ApplicationUri = settings.ApplicationUri,
                ProductUri = "urn:statepipes:opcuaserver",
                ApplicationType = ApplicationType.Server,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = Path.Combine(pki, "own"),
                        SubjectName = $"CN={settings.ApplicationName} {settings.Exchange}, O=StatePipes, DC={settings.HostName}"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "issuer") },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "trusted") },
                    RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "rejected") },
                    AutoAcceptUntrustedCertificates = settings.AutoAcceptUntrusted,
                    AddAppCertToTrustedStore = true,
                    RejectSHA1SignedCertificates = true
                },
                TransportConfigurations = [],
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
                ServerConfiguration = new ServerConfiguration
                {
                    BaseAddresses = [EndpointUrl(settings)],
                    MinRequestThreadCount = 5,
                    MaxRequestThreadCount = 100,
                    MaxQueuedRequestCount = 200,
                    // No discovery server registration: the default LDS URL is this server's own port
                    MaxRegistrationInterval = 0,
                    SecurityPolicies = [.. policies],
                    UserTokenPolicies = [.. tokens]
                },
                TraceConfiguration = new TraceConfiguration()
            };
            await configuration.ValidateAsync(ApplicationType.Server, ct);
            ApplicationInstance application = new(configuration, telemetry);
            if (!await application.CheckApplicationInstanceCertificatesAsync(false, null, ct))
                throw new InvalidOperationException("The OPC UA server's application instance certificate is invalid");
            return configuration;
        }
    }
}
