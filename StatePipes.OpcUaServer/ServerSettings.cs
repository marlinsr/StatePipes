using Opc.Ua;
using StatePipes.Comms;
using System.Text.RegularExpressions;

namespace StatePipes.OpcUaServer
{
    /// <summary>
    /// Everything the server needs to know, read once at startup. Each value comes from an environment variable
    /// (the docker way) and falls back to a <c>--NAME=value</c> command line argument, matching the bridge.
    ///
    /// <para>The StatePipes side reuses the bridge's names (<c>BROKER</c>, <c>EXCHANGE</c>, <c>CERTPATH</c>,
    /// <c>PWPATH</c>), so the two containers are described the same way. <c>ssl://</c> is Kafka, anything else
    /// RabbitMQ.</para>
    /// </summary>
    internal sealed class ServerSettings
    {
        private const string ArgPrefix = "--";

        public required BusConfig BusConfig { get; init; }
        /// <summary>The served service's name, which names the namespace and the root folder.</summary>
        public string Exchange => BusConfig.ExchangeNamePrefix;
        public int Port { get; init; } = 4840;
        public required string HostName { get; init; }
        public string ApplicationName { get; init; } = "StatePipes.OpcUaServer";
        public string ApplicationUri => $"urn:statepipes:opcuaserver:{Exchange}";
        public string NamespaceUri => $"urn:statepipes:{Exchange}";
        public required string PkiPath { get; init; }
        /// <summary>Trust any client certificate. Development only.</summary>
        public bool AutoAcceptUntrusted { get; init; }
        /// <summary>Also offer the None security policy.</summary>
        public bool AllowInsecure { get; init; }
        public bool AllowAnonymous { get; init; }
        /// <summary>The one username/password user; null when none is configured.</summary>
        public string? UserName { get; init; }
        public string? Password { get; init; }
        /// <summary>When set, only commands whose full name matches become methods.</summary>
        public Regex? CommandFilter { get; init; }
        /// <summary>Leave out Commands/ entirely.</summary>
        public bool ReadOnly { get; init; }
        public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

        /// <param name="environment">Reads an environment variable; the process environment by default.</param>
        /// <param name="args">Command line arguments; the process's by default.</param>
        public static ServerSettings Load(Func<string, string?>? environment = null, string[]? args = null)
        {
            environment ??= Environment.GetEnvironmentVariable;
            args ??= Environment.GetCommandLineArgs();
            string Get(string name)
            {
                var envValue = environment(name);
                if (!string.IsNullOrEmpty(envValue)) return envValue;
                var prefix = ArgPrefix + name + "=";
                return args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..] ?? string.Empty;
            }
            bool GetBool(string name) => bool.TryParse(Get(name), out var value) && value;
            int GetInt(string name, int defaultValue) => int.TryParse(Get(name), out var value) && value > 0 ? value : defaultValue;

            var broker = Get("BROKER");
            var exchange = Get("EXCHANGE");
            if (string.IsNullOrEmpty(broker) || string.IsNullOrEmpty(exchange)) throw new InvalidOperationException("BROKER and EXCHANGE must be set");
            var commandFilter = Get("OPCUA_COMMAND_FILTER");
            var passwordPath = Get("OPCUA_PASSWORD_PATH");
            return new ServerSettings
            {
                BusConfig = new BusConfig(broker, exchange, Get("CERTPATH"), Get("PWPATH")),
                Port = GetInt("OPCUA_PORT", 4840),
                HostName = NullIfEmpty(Get("OPCUA_HOSTNAME")) ?? Utils.GetHostName(),
                ApplicationName = NullIfEmpty(Get("OPCUA_APPLICATION_NAME")) ?? "StatePipes.OpcUaServer",
                PkiPath = NullIfEmpty(Get("OPCUA_PKI_PATH")) ?? Path.Combine(AppContext.BaseDirectory, "pki"),
                AutoAcceptUntrusted = GetBool("OPCUA_AUTO_ACCEPT_UNTRUSTED"),
                AllowInsecure = GetBool("OPCUA_ALLOW_INSECURE"),
                AllowAnonymous = GetBool("OPCUA_ANONYMOUS"),
                UserName = NullIfEmpty(Get("OPCUA_USERNAME")),
                Password = NullIfEmpty(Get("OPCUA_PASSWORD")) ?? (string.IsNullOrEmpty(passwordPath) ? null : File.ReadAllText(passwordPath).Trim()),
                CommandFilter = string.IsNullOrEmpty(commandFilter) ? null : new Regex(commandFilter, RegexOptions.Compiled | RegexOptions.CultureInvariant),
                ReadOnly = GetBool("OPCUA_READ_ONLY"),
                HeartbeatTimeout = TimeSpan.FromSeconds(GetInt("HEARTBEAT_TIMEOUT_SECONDS", 3)),
                ReconnectDelay = TimeSpan.FromSeconds(GetInt("RECONNECT_SECONDS", 5)),
            };
        }

        private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
