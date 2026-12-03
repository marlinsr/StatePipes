using Opc.Ua;
using StatePipes.OpcUaServer.Server;
using StatePipes.ProcessLevelServices.Internal;
using System.Diagnostics;
using static StatePipes.ProcessLevelServices.LoggerHolder;

namespace StatePipes.OpcUaServer
{
    /// <summary>
    /// Starts the OPC UA server for the configured service, then binds the service to it until the host stops. A
    /// server that cannot start exits the process, so the container is restarted.
    /// </summary>
    internal class ServiceWorker : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var version = FileVersionInfo.GetVersionInfo(WorkerHelper.FileName()).ProductVersion;
            Log?.LogInfo($"Starting as service {WorkerHelper.ExeName()} [version {version}]...");
            ServerSettings settings;
            try { settings = ServerSettings.Load(); }
            catch (Exception ex)
            {
                Log?.LogError($"Invalid configuration: {ex.Message}");
                throw;
            }
            var telemetry = DefaultTelemetry.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
            StatePipesOpcUaServer server;
            try
            {
                server = await ServerHost.StartAsync(settings, telemetry, stoppingToken);
            }
            catch (Exception ex)
            {
                Log?.LogError($"The OPC UA server could not start: {ex.Message}");
                Environment.Exit(1);
                return;
            }
            Log?.LogInfo($"Serving {settings.Exchange} at {ServerHost.EndpointUrl(settings)}");
            try
            {
                using ServiceClient client = new(settings.BusConfig, settings.HeartbeatTimeout, TimeProvider.System);
                await new ServiceBinding(settings, client, server.NodeManager!, TimeProvider.System).RunAsync(stoppingToken);
            }
            finally
            {
                await server.StopAsync(CancellationToken.None);
                server.Dispose();
            }
        }
    }
}
