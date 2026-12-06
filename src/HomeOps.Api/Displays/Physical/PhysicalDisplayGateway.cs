using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayGateway(
    IConfiguration configuration,
    IWebHostEnvironment environment,
    OperationsCollector collector,
    DisplayDeliveryHealth health,
    ILogger<PhysicalDisplayGateway> logger,
    U1ThumbnailCache thumbnailCache,
    RoborockMapCache? vacuumMaps = null) : IHostedService
{
    private WebApplication? _listener;
    private PhysicalDisplayRequests? _requests;

    internal bool CanServeFeeds() => Volatile.Read(ref _requests)?.CanServeFeeds() == true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        PhysicalDisplayOptions options;
        try
        {
            options = configuration.GetSection(PhysicalDisplayOptions.Section).Get<PhysicalDisplayOptions>() ?? new();
        }
        catch (InvalidOperationException)
        {
            InvalidConfiguration();
            return;
        }

        if (!options.Enabled)
        {
            health.SetListener("disabled");
            return;
        }

        var network = options.Network();
        var profile = PhysicalDisplayProfile.Find(options.Profile);
        if (network is null || profile is null)
        {
            InvalidConfiguration();
            return;
        }

        WebApplication? listener = null;
        try
        {
            var requests = new PhysicalDisplayRequests(network, profile,
                profile.LoadAssets(environment.WebRootFileProvider), collector, health, logger,
                PhysicalDisplayProfile.OfficeTemperaturePointId(configuration),
                PhysicalDisplayProfile.DeveloperContextualLayout(configuration), thumbnailCache, vacuumMaps);
            listener = CreateListener(network, requests);
            await listener.StartAsync(cancellationToken);
            _listener = listener;
            Volatile.Write(ref _requests, requests);
            health.SetListener("listening", profile.Id);
            logger.LogInformation("Physical display delivery listening on {Address}:{Port} for profile {Profile}",
                network.ListenAddress, network.Port, profile.Id);
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            if (listener is not null)
                await listener.DisposeAsync();
            health.SetListener("startup-failed", profile.Id);
            logger.LogWarning("Physical display delivery failed to start ({FailureType})", error.GetType().Name);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _requests, null);
        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener is null)
            return;

        try
        {
            await listener.StopAsync(cancellationToken);
        }
        finally
        {
            await listener.DisposeAsync();
            health.SetListener("stopped");
        }
    }

    private void InvalidConfiguration()
    {
        health.SetListener("invalid-configuration");
        logger.LogWarning("Physical display delivery requires distinct private IPv4 addresses, a port and a supported profile");
    }

    internal static WebApplication CreateListener(PhysicalDisplayNetwork network, PhysicalDisplayRequests requests)
    {
        // This host has its own server, terminal handler and no ambient ASP.NET Core endpoints.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(PhysicalDisplayGateway).Assembly.GetName().Name,
            EnvironmentName = Environments.Production
        });
        if (OperatingSystem.IsWindows())
            builder.Services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = BindExclusiveSocket);

        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 16;
            options.Limits.MaxRequestBodySize = PhysicalDisplayRequests.MaxHeartbeatBytes;
            options.Limits.MaxRequestLineSize = 1024;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Listen(network.ListenAddress, network.Port, listen => listen.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        app.Run(requests.HandleAsync);
        return app;
    }

    private static Socket BindExclusiveSocket(EndPoint endpoint)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try
        {
            socket.Bind(endpoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
