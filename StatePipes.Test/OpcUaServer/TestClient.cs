using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;

namespace StatePipes.Test.OpcUaServer
{
    /// <summary>A plain OPC UA client session, as a SCADA client would open one, for testing the server end to end.</summary>
    internal sealed class TestClient : IAsyncDisposable
    {
        private readonly ISession _session;
        private readonly ITelemetryContext _telemetry;

        private TestClient(ISession session, ITelemetryContext telemetry)
        {
            _session = session;
            _telemetry = telemetry;
        }

        public ISession Session => _session;

        public static async Task<TestClient> ConnectAsync(string endpointUrl, string pkiPath, MessageSecurityMode mode, IUserIdentity? identity, ITelemetryContext telemetry)
        {
            ApplicationConfiguration configuration = new(telemetry)
            {
                ApplicationName = "StatePipes.OpcUaServer.Test",
                ApplicationUri = $"urn:{Utils.GetHostName()}:StatePipes.OpcUaServer.Test",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = Path.Combine(pkiPath, "own"),
                        SubjectName = $"CN=StatePipes.OpcUaServer.Test, O=StatePipes, DC={Utils.GetHostName()}"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pkiPath, "issuer") },
                    TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pkiPath, "trusted") },
                    RejectedCertificateStore = new CertificateStoreIdentifier(Path.Combine(pkiPath, "rejected")),
                    AutoAcceptUntrustedCertificates = true,
                    AddAppCertToTrustedStore = true
                },
                TransportQuotas = new TransportQuotas { OperationTimeout = 15_000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60_000 }
            };
            await configuration.ValidateAsync(ApplicationType.Client, CancellationToken.None);
            ApplicationInstance application = new(configuration, telemetry);
            await application.CheckApplicationInstanceCertificatesAsync(false, null, CancellationToken.None);
            configuration.CertificateManager.AcceptError = (_, error) => error.StatusCode == StatusCodes.BadCertificateUntrusted;
            var description = await CoreClientUtils.SelectEndpointAsync(configuration, endpointUrl, mode != MessageSecurityMode.None, telemetry, CancellationToken.None)
                ?? throw new InvalidOperationException($"No endpoint at {endpointUrl}");
            if (description.SecurityMode != mode) throw new InvalidOperationException($"Endpoint {description.SecurityMode} is not {mode}");
            ConfiguredEndpoint endpoint = new(null, description, EndpointConfiguration.Create(configuration));
            var session = await new DefaultSessionFactory(telemetry).CreateAsync(configuration, endpoint, false, false, "Test", 60_000, identity ?? new UserIdentity(), default, CancellationToken.None);
            return new TestClient(session, telemetry);
        }

        public async Task<DataValue> ReadAsync(NodeId nodeId, uint attributeId = Attributes.Value)
        {
            List<ReadValueId> toRead = [new ReadValueId { NodeId = nodeId, AttributeId = attributeId }];
            var response = await _session.ReadAsync(null, 0, TimestampsToReturn.Both, toRead, CancellationToken.None);
            return response.Results[0];
        }

        public async Task<List<string>> BrowseNamesAsync(NodeId nodeId)
        {
            List<BrowseDescription> toBrowse =
            [
                new BrowseDescription
                {
                    NodeId = nodeId,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable | NodeClass.Method),
                    ResultMask = (uint)BrowseResultMask.All
                }
            ];
            var response = await _session.BrowseAsync(null, null, 0, toBrowse, CancellationToken.None);
            return [.. response.Results[0].References.ToList().Select(r => r.BrowseName.Name ?? string.Empty)];
        }

        public async Task<StatusCode> CallAsync(NodeId objectId, NodeId methodId, params Variant[] inputs)
        {
            List<CallMethodRequest> toCall = [new CallMethodRequest { ObjectId = objectId, MethodId = methodId, InputArguments = [.. inputs] }];
            var response = await _session.CallAsync(null, toCall, CancellationToken.None);
            return response.Results[0].StatusCode;
        }

        public async Task SubscribeAsync(NodeId nodeId, Action<DataValue> onValue)
        {
            Subscription subscription = new(_telemetry, new SubscriptionOptions
            {
                DisplayName = $"Test {nodeId}",
                PublishingInterval = 50,
                PublishingEnabled = true,
                KeepAliveCount = 10,
                LifetimeCount = 100,
                TimestampsToReturn = TimestampsToReturn.Both
            });
            _session.AddSubscription(subscription);
            await subscription.CreateAsync(CancellationToken.None);
            MonitoredItem item = new(_telemetry, new MonitoredItemOptions
            {
                StartNodeId = nodeId,
                AttributeId = Attributes.Value,
                MonitoringMode = MonitoringMode.Reporting,
                SamplingInterval = 0,
                QueueSize = 10,
                DiscardOldest = true
            });
            item.Notification += (_, e) => { if (e.NotificationValue is MonitoredItemNotification n) onValue(n.Value); };
            subscription.AddItem(item);
            await subscription.ApplyChangesAsync(CancellationToken.None);
        }

        /// <summary>Subscribes to the events <paramref name="notifier"/> reports, passing each event's EventType.</summary>
        public async Task SubscribeEventsAsync(NodeId notifier, Action<NodeId> onEvent)
        {
            Subscription subscription = new(_telemetry, new SubscriptionOptions
            {
                DisplayName = $"Events {notifier}",
                PublishingInterval = 50,
                PublishingEnabled = true,
                KeepAliveCount = 10,
                LifetimeCount = 100
            });
            _session.AddSubscription(subscription);
            await subscription.CreateAsync(CancellationToken.None);
            EventFilter filter = new();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, new QualifiedName(BrowseNames.EventType));
            MonitoredItem item = new(_telemetry, new MonitoredItemOptions
            {
                StartNodeId = notifier,
                AttributeId = Attributes.EventNotifier,
                MonitoringMode = MonitoringMode.Reporting,
                SamplingInterval = 0,
                QueueSize = 100,
                Filter = filter
            });
            item.Notification += (_, e) =>
            {
                if (e.NotificationValue is EventFieldList fields && fields.EventFields.Count > 0 && fields.EventFields[0].TryGetValue(out NodeId eventType))
                    onEvent(eventType);
            };
            subscription.AddItem(item);
            await subscription.ApplyChangesAsync(CancellationToken.None);
        }

        public async Task<T?> ReadDataTypeDefinitionAsync<T>(NodeId dataTypeId) where T : class, IEncodeable
        {
            var value = await ReadAsync(dataTypeId, Attributes.DataTypeDefinition);
            return value.WrappedValue.GetStructure<T>();
        }

        public async ValueTask DisposeAsync()
        {
            try { await _session.CloseAsync(); } catch { }
            _session.Dispose();
        }
    }
}
