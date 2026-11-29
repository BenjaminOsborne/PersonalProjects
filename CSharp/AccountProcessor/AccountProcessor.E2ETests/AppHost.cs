using System.Net;
using System.Net.Sockets;
using AccountProcessor.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AccountProcessor.E2ETests;

/// <summary>
/// Hosts the real app on Kestrel (so a browser can reach it), in WebAssembly render mode,
/// with the match model loaded from the given json file.
/// </summary>
public sealed class AppHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public string BaseUrl { get; }

    private AppHost(WebApplicationFactory<Program> factory, string baseUrl)
    {
        _factory = factory;
        BaseUrl = baseUrl;
    }

    public static AppHost Start(string modelJsonPath)
    {
        //Model path is read per request from the environment (ModelPersistence is static)
        Environment.SetEnvironmentVariable(ModelPersistence.ModelPathEnvironmentVariable, modelJsonPath);

        var port = _GetFreePort();
        var baseUrl = $"http://127.0.0.1:{port}";

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseUrls(baseUrl);
                builder.UseEnvironment("Development"); //Serves static web assets (incl. WASM _framework) from build output
                builder.UseSetting("UseServerMode", "false"); //The "true" test: run the UI through WebAssembly
                builder.UseSetting("BackendUrl", baseUrl); //Server-side (pre-render) HttpClient calls back to this host
                builder.UseSetting("FrontendUrl", baseUrl);
                builder.UseSetting("Slack:Enabled", "false"); //Never touch real Slack (Development loads user-secrets, which may hold tokens)
            });
        factory.UseKestrel();
        factory.StartServer();

        return new AppHost(factory, baseUrl);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable(ModelPersistence.ModelPathEnvironmentVariable, null);
    }

    private static int _GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
