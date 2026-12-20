using System.Net;
using System.Net.Sockets;
using System.Text;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class UpdateProxyTests
{
    [Theory]
    [InlineData("")]
    [InlineData("http://host:70000")]
    [InlineData("http://name:pass@host")]
    [InlineData("https://host/path")]
    [InlineData("file:///C:/proxy")]
    [InlineData("127.0.0.1:0")]
    public void InvalidAddressesRejected(string value) => Assert.Null(UpdateProxy.Parse(value));

    [Fact]
    public async Task AddressAndSwitchPersist()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new StateStoreService(new AppPaths(dir.FullName));
            var state = store.Load();
            Assert.False(state.UpdateProxyEnabled);
            Assert.Equal("http://127.0.0.1:7897", state.UpdateProxyAddress);
            state.UpdateProxyEnabled = true;
            state.UpdateProxyAddress = "127.0.0.1:8090";
            await store.SaveAsync(state);
            var copy = new AppState();
            copy.CopyFrom(store.Load());
            Assert.True(copy.UpdateProxyEnabled);
            Assert.Equal("127.0.0.1:8090", copy.UpdateProxyAddress);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ExistingClientRoutesToChangedProxyAndScopesHelperVariables()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var proxy = new UpdateProxy();
        using var client = new HttpClient(proxy.CreateHandler());
        foreach (var round in new[] { 1, 2 })
        {
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var endpoint = server.LocalEndpoint.ToString()!;
            proxy.Configure(UpdateProxy.Parse(endpoint));
            var env = proxy.EnvironmentForUpdate(new() { ["PYTHONHOME"] = "" });
            Assert.Equal("http://" + endpoint, env["HTTPS_PROXY"]);
            Assert.Equal(env["HTTPS_PROXY"], env["HTTP_PROXY"]);
            Assert.True(env.ContainsKey("PYTHONHOME"));
            var request = client.GetStringAsync("http://example.invalid/releases", cts.Token);
            using var connection = await server.AcceptTcpClientAsync(cts.Token);
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            Assert.StartsWith("GET http://example.invalid/releases ", await reader.ReadLineAsync(cts.Token));
            while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: 1\r\nConnection: close\r\n\r\n{round}"), cts.Token);
            Assert.Equal(round.ToString(), await request);
        }
        proxy.Configure(null);
        Assert.Empty(proxy.EnvironmentForUpdate());
    }
}
