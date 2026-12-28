using NUnit.Framework;
using NUnit.Framework.Legacy;
using System;
using System.Net;
using System.Net.Http;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Infrastructure.Http;

namespace Flow.Launcher.Test
{
    [TestFixture]
    class HttpTest
    {
        [Test]
        public void GivenHttpProxy_WhenUpdated_ThenWebProxyShouldAlsoBeUpdatedToTheSame()
        {
            HttpProxy proxy = new HttpProxy();
            Http.Proxy = proxy;

            proxy.Enabled = true;
            proxy.Server = "127.0.0.1";
            ClassicAssert.AreEqual(Http.WebProxy.Address, new Uri($"http://{proxy.Server}:{proxy.Port}"));
            ClassicAssert.IsNull(Http.WebProxy.Credentials);
            Assert.That(HttpClient.DefaultProxy, Is.SameAs(Http.WebProxy));

            proxy.UserName = "test";
            ClassicAssert.NotNull(Http.WebProxy.Credentials);
            ClassicAssert.AreEqual(Http.WebProxy.Credentials.GetCredential(Http.WebProxy.Address, "Basic").UserName, proxy.UserName);
            ClassicAssert.AreEqual(Http.WebProxy.Credentials.GetCredential(Http.WebProxy.Address, "Basic").Password, "");

            proxy.Password = "test password";
            ClassicAssert.AreEqual(Http.WebProxy.Credentials.GetCredential(Http.WebProxy.Address, "Basic").Password, proxy.Password);

            proxy.Enabled = false;
            Assert.That(HttpClient.DefaultProxy, Is.Not.SameAs(Http.WebProxy));
            Assert.That(Http.WebProxy.Address, Is.Null);
        }

        [Test]
        public void GivenHttpStaticInitializer_WhenInitialized_ThenDeprecatedTls10And11AreDisabled()
        {
            // Touch Http to ensure its static constructor has executed.
            Assert.That(Http.WebProxy, Is.Not.Null);

#pragma warning disable SYSLIB0014 // ServicePointManager is intentionally inspected for TLS regression
#pragma warning disable SYSLIB0039 // Tls and Tls11 are intentionally checked to ensure they are absent
            Assert.Multiple(() =>
            {
                Assert.That(
                    ServicePointManager.SecurityProtocol & (SecurityProtocolType.Tls | SecurityProtocolType.Tls11),
                    Is.EqualTo((SecurityProtocolType)0));
                Assert.That(ServicePointManager.SecurityProtocol, Is.EqualTo(SecurityProtocolType.SystemDefault));
            });
#pragma warning restore SYSLIB0039
#pragma warning restore SYSLIB0014
        }
    }
}
