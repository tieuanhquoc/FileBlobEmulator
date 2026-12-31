using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Queue;
using FileBlobEmulator.Share;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Backup;
using FileBlobEmulator.Table;
using FileBlobEmulator.Ui;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
    .WriteTo.Console(formatProvider: System.Globalization.CultureInfo.InvariantCulture)
    .WriteTo.File(
        path: "logs/blobserver-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        formatter: new Serilog.Formatting.Compact.CompactJsonFormatter())
    .CreateLogger();

try
{
    using var loggers = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
    if (await StoreCommands.RunAsync(args, loggers) is { } exitCode)
        return exitCode;
    var options = ServerOptions.FromEnvironment();

    // Opened before the server listens, so a problem with the data stops the start instead of failing requests.
    using var replaced = new CancellationTokenSource();
    var storage = await StorageEngine.OpenAsync(options.Storage, loggers, replaced.Cancel);
    await using (storage.ConfigureAwait(false))
    {
        using var accounts = await Accounts.LoadAsync(storage, options.Account, loggers.CreateLogger<Accounts>());
        var app = Build(args, options, storage, accounts);
        await using (app.ConfigureAwait(false))
        {
            Log.Information("Account {Account}, {Storage}, {Scheme} on {Address}, ports {Ports}, web page {UiPort}, static website {WebPort}, gateway {GatewayPort}",
                options.Account.Name, options.Storage.ToString(), options.Certificate is null ? "http" : "https", options.ListenAddress,
                options.Ports, PortText(options.UiPort), PortText(options.WebPort), PortText(options.Gateway?.Port));
            await app.RunAsync(replaced.Token);
        }
    }

    // Stopping because another server has taken over the store is a failure for whoever watches this process.
    return replaced.IsCancellationRequested ? 1 : 0;
}
catch (Exception ex) when (ex is ConfigurationException or StoreException or StorageUnavailableException or BackupException)
{
    // The message says what to do, a stack trace would only hide it.
    Log.Fatal("{Message}", ex.Message);
    return 1;
}
catch (Exception ex)
{
    Log.Fatal(ex, "The server stopped because of an unexpected error");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static WebApplication Build(string[] args, ServerOptions options, StorageEngine storage, Accounts accounts)
{
    var builder = WebApplication.CreateSlimBuilder(args);
    builder.Host.UseSerilog();
    builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(kestrel => Listen(kestrel, options));
    builder.Services
        .AddSingleton(storage)
        .AddSingleton(options)
        .AddSingleton(accounts)
        .AddSingleton<RequestAuthenticator>()
        .AddSingleton<ServiceProperties>()
        .AddSingleton<StorageDispatcher>()
        .AddSingleton<BlobProtocol>()
        .AddSingleton<IStorageProtocol>(services => services.GetRequiredService<BlobProtocol>())
        .AddSingleton<IStorageProtocol, QueueProtocol>()
        .AddSingleton<IStorageProtocol, TableProtocol>()
        .AddSingleton<IStorageProtocol, ShareProtocol>()
        .AddSingleton<WebsiteEndpoint>()
        .AddHostedService<KeyUseRecorder>()
        .AddHostedService<ExpiredDataCleanup>();
    AddPage(builder.Services);

    var app = builder.Build();
    // The ports close after this, and the tool uses them.
    app.Lifetime.ApplicationStopping.Register(app.Services.GetRequiredService<MigrationRunner>().StopWithServer);
    app.UseSerilogRequestLogging();
    if (options.Gateway is { } gateway)
    {
        app.Use((http, next) =>
        {
            if (http.Connection.LocalPort == gateway.Port)
                gateway.RestoreAddress(http.Request);
            return next(http);
        });
    }

    app.MapWhen(http => IsHealthCheck(http, options, accounts), health => health.Run(http => AnswerHealthAsync(http, storage)));
    app.MapWhen(http => options.FindSite(http, accounts.Current) is { Kind: SiteKind.Page }, UiPage.Map);
    app.MapWhen(http => options.FindSite(http, accounts.Current) is { Kind: SiteKind.Website },
        site => site.Run(http => http.RequestServices.GetRequiredService<WebsiteEndpoint>().HandleAsync(http)));
    app.Run(async http =>
    {
        if (options.FindSite(http, accounts.Current) is not { } site)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            await http.Response.WriteAsync(options.Gateway is { GoesByPath: true }
                ? "The web page is turned off.\n"
                : "The gateway does not know this host name. A proxy in front of it has to pass on the Host header unchanged.\n",
                http.RequestAborted);
            return;
        }

        if (site.Mount is not null)
            PathRouting.Isolate(http.Response);
        await http.RequestServices.GetRequiredService<StorageDispatcher>().HandleAsync(http, site.Service, mount: site.Mount);
    });
    return app;
}

static void AddPage(IServiceCollection services) => services
    .AddSingleton<UiSessions>()
    .AddSingleton<PasswordCheck>()
    .AddSingleton<SessionApi>()
    .AddSingleton<AccountsApi>()
    .AddSingleton<MigrationRunner>()
    .AddSingleton<UiEndpoint>();

static bool IsHealthCheck(HttpContext http, ServerOptions options, Accounts accounts)
{
    var byPath = options.Gateway is { GoesByPath: true } gateway && http.Connection.LocalPort == gateway.Port;
    if (!HttpMethods.IsGet(http.Request.Method) || !http.Request.Path.Equals(byPath ? PathRouting.HealthPath : "/health", StringComparison.Ordinal))
        return false;
    if (byPath)
        return true;
    // Where the account is in the path, it cannot collide, because a request for an account alone is never a plain GET.
    // In the gateway the same path is a blob or a file of the website. The other names are left for the check of a proxy.
    return http.Connection.LocalPort == options.Gateway?.Port
        ? options.FindSite(http, accounts.Current) is null or { Kind: SiteKind.Page }
        : options.FindSite(http, accounts.Current) is { Kind: SiteKind.Storage };
}

static void Listen(KestrelServerOptions kestrel, ServerOptions options)
{
    kestrel.AddServerHeader = false;
    kestrel.ResponseHeaderEncodingSelector = _ => Encoding.UTF8;
    // Every operation checks its own limit. Blob uploads can be several gigabytes.
    kestrel.Limits.MaxRequestBodySize = null;
    // A blob name of 1024 characters takes up to 12 bytes each when percent-encoded, and a SAS comes on top.
    kestrel.Limits.MaxRequestLineSize = 32 * 1024;
    foreach (var port in options.Ports.Keys.Concat(new[] { options.UiPort, options.WebPort, options.Gateway?.Port }.OfType<int>()))
    {
        kestrel.Listen(options.ListenAddress, port, listen =>
        {
            // HTTP/2 sends the names of headers in lower case, which would change the names of metadata.
            listen.Protocols = HttpProtocols.Http1;
            if (options.Certificate is not null)
                listen.UseHttps(options.Certificate);
        });
    }
}

static string PortText(int? port) => port?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "off";

static async Task AnswerHealthAsync(HttpContext http, StorageEngine storage)
{
    // The ports open one after the other. Whoever waits for this answer goes on to use any of them.
    if (!http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested)
    {
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return;
    }

    try
    {
        await storage.Database.ReadAsync(db => db.Scalar<string>("""SELECT value FROM meta WHERE "key" = 'store_id'"""));
        await http.Response.WriteAsync("ok", http.RequestAborted);
    }
    catch (StorageUnavailableException)
    {
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
}
