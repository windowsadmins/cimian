using System.Net;
using System.Net.Sockets;
using Cimian.CLI.managedsoftwareupdate.Services;
using Cimian.Core.Services;
using Xunit;

namespace Cimian.Tests.GUI;

public class StatusReporterRestartTests
{
    [Fact]
    public async Task RestartAndLogoutReachTheGui()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var reporter = new StatusReporter(0, ((IPEndPoint)listener.LocalEndpoint).Port);
            Assert.True(reporter.TryConnect());
            using var client = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream());

            reporter.RestartRequired();
            reporter.LogoutRequired();

            Assert.Equal($"{{\"type\":\"{StatusMessageTypes.RestartRequired}\"}}", await reader.ReadLineAsync());
            Assert.Equal($"{{\"type\":\"{StatusMessageTypes.LogoutRequired}\"}}", await reader.ReadLineAsync());
        }
        finally
        {
            listener.Stop();
        }
    }
}
