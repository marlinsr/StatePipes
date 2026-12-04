using StatePipes.OpcUaServer;

namespace StatePipes.Test.OpcUaServer
{
    [TestClass]
    [TestCategory(TestCategories.Unit)]
    public class ServerSettingsTest
    {
        private static Func<string, string?> Env(params (string Name, string Value)[] values)
        {
            var map = values.ToDictionary(v => v.Name, v => v.Value);
            return name => map.TryGetValue(name, out var value) ? value : null;
        }

        private static readonly (string, string)[] Required = [("BROKER", "amqps://b/v"), ("EXCHANGE", "Acme.Pumps")];

        [TestMethod]
        public void Load_RequiresBrokerAndExchange()
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => ServerSettings.Load(Env(("EXCHANGE", "Acme.Pumps")), []));
            Assert.ThrowsExactly<InvalidOperationException>(() => ServerSettings.Load(Env(("BROKER", "amqps://b/v")), []));
        }

        [TestMethod]
        public void Load_Defaults()
        {
            var settings = ServerSettings.Load(Env(Required), []);
            Assert.AreEqual("Acme.Pumps", settings.Exchange);
            Assert.AreEqual(4840, settings.Port);
            Assert.AreEqual(TimeSpan.FromSeconds(3), settings.HeartbeatTimeout);
            Assert.AreEqual(TimeSpan.FromSeconds(5), settings.ReconnectDelay);
            Assert.IsFalse(settings.AllowInsecure);
            Assert.IsFalse(settings.AllowAnonymous);
            Assert.IsFalse(settings.AutoAcceptUntrusted);
            Assert.IsFalse(settings.ReadOnly);
            Assert.IsNull(settings.CommandFilter);
            Assert.IsNull(settings.UserName);
            Assert.AreEqual("StatePipes.OpcUaServer", settings.ApplicationName);
            Assert.AreEqual("urn:statepipes:opcuaserver:Acme.Pumps", settings.ApplicationUri);
            Assert.AreEqual("urn:statepipes:Acme.Pumps", settings.NamespaceUri);
            Assert.IsFalse(string.IsNullOrEmpty(settings.HostName));
            Assert.IsFalse(string.IsNullOrEmpty(settings.PkiPath));
        }

        [TestMethod]
        public void Load_EnvironmentWinsOverArgument()
        {
            var both = ServerSettings.Load(Env([.. Required, ("OPCUA_PORT", "4841")]), ["--OPCUA_PORT=4999"]);
            Assert.AreEqual(4841, both.Port);
            var argOnly = ServerSettings.Load(Env(Required), ["--OPCUA_PORT=4999"]);
            Assert.AreEqual(4999, argOnly.Port);
        }

        [TestMethod]
        public void Load_PasswordFromFile()
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "secret\n");
                var settings = ServerSettings.Load(Env([.. Required, ("OPCUA_USERNAME", "u"), ("OPCUA_PASSWORD_PATH", path)]), []);
                Assert.AreEqual("u", settings.UserName);
                Assert.AreEqual("secret", settings.Password);
            }
            finally { File.Delete(path); }
        }

        [TestMethod]
        public void Load_CommandFilterIsRegex()
        {
            var settings = ServerSettings.Load(Env([.. Required, ("OPCUA_COMMAND_FILTER", @"^Acme\.Pumps\.Start")]), []);
            Assert.IsTrue(settings.CommandFilter!.IsMatch("Acme.Pumps.StartCommand"));
            Assert.IsFalse(settings.CommandFilter.IsMatch("Acme.Pumps.StopCommand"));
        }

        [TestMethod]
        public void Load_BooleansAndTimes()
        {
            var settings = ServerSettings.Load(Env([.. Required, ("OPCUA_ALLOW_INSECURE", "true"), ("OPCUA_ANONYMOUS", "true"),
                ("OPCUA_READ_ONLY", "true"), ("HEARTBEAT_TIMEOUT_SECONDS", "10"), ("RECONNECT_SECONDS", "2")]), []);
            Assert.IsTrue(settings.AllowInsecure);
            Assert.IsTrue(settings.AllowAnonymous);
            Assert.IsTrue(settings.ReadOnly);
            Assert.AreEqual(TimeSpan.FromSeconds(10), settings.HeartbeatTimeout);
            Assert.AreEqual(TimeSpan.FromSeconds(2), settings.ReconnectDelay);
        }
    }
}
