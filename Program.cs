using HotReloadServer;
using Microsoft.Extensions.FileProviders;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(
    new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
        WebRootPath = "wwwroot"
    });

// An optional external configuration file can be supplied with --config.
// Command-line arguments are added again so they keep the highest precedence.
var hotReloadConfigFile = builder.Configuration["config"];

if (!string.IsNullOrWhiteSpace(hotReloadConfigFile))
{

    Console.WriteLine($"Using external configuration file: {hotReloadConfigFile}");

    if (Path.IsPathRooted(hotReloadConfigFile))
    {
        hotReloadConfigFile = Path.GetFullPath(hotReloadConfigFile);
    }
    else
    {
        Console.WriteLine($"Resolving relative path from current directory: {Environment.CurrentDirectory}");

        hotReloadConfigFile = Path.GetFullPath(hotReloadConfigFile, Environment.CurrentDirectory);

        Console.WriteLine($"Resolved external configuration file path: {hotReloadConfigFile}");
    }

    var configDirectory = Path.GetDirectoryName(hotReloadConfigFile)!;
    var configFileName = Path.GetFileName(hotReloadConfigFile);

    builder.Configuration
           .AddJsonFile(new PhysicalFileProvider(configDirectory, Microsoft.Extensions.FileProviders.Physical.ExclusionFilters.None), configFileName, optional: false, reloadOnChange: true)
           .AddCommandLine(args);
}

builder.Services.AddHttpLogging(options =>
{
    options.LoggingFields = Microsoft.AspNetCore.HttpLogging.HttpLoggingFields.RequestPropertiesAndHeaders |
                            Microsoft.AspNetCore.HttpLogging.HttpLoggingFields.ResponsePropertiesAndHeaders;
});

builder.Services.Configure<HotReloadOptions>(configureOptions =>
{
    builder.Configuration.GetSection(HotReloadOptions.SectionName).Bind(configureOptions);

    // Resolve relative paths from the external configuration file's directory.
    // Without an external file, paths are relative to the application's content root.
    var rootBasePath = string.IsNullOrWhiteSpace(hotReloadConfigFile)
    ? Environment.CurrentDirectory
    : Path.GetDirectoryName(hotReloadConfigFile)!;

    if (string.IsNullOrWhiteSpace(configureOptions.RootPath))
        throw new ArgumentException("A directory path is required.", nameof(configureOptions.RootPath));

    configureOptions.WatchPath = Path.GetFullPath(Path.IsPathRooted(configureOptions.RootPath)
        ? configureOptions.RootPath
        : Path.Combine(rootBasePath, configureOptions.RootPath));

    ArgumentOutOfRangeException.ThrowIfNegative(configureOptions.DebounceMilliseconds);
});

builder.Services.AddSingleton<FileWatcher>();
builder.Services.AddSingleton<HotReloadService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<HotReloadService>());

var app = builder.Build();
var hotReload = app.Services.GetRequiredService<HotReloadService>();
var fileProvider = new PhysicalFileProvider(hotReload.RootPath);

app.UseHttpLogging();

app.Use(async (context, next) =>
{
    var request = context.Request;
    var response = context.Response;

    // Skip SSE, hot-reload assets and HTMX requests.
    if (request.Path == "/hot-reload"
        || request.Path.StartsWithSegments("/_hotreload")
        || request.Headers["X-HTML-Fragment"] == "true"
        || HttpMethods.IsHead(request.Method))
    {
        await next();
        return;
    }

    var originalBody = response.Body;

    await using var buffer = new MemoryStream();
    response.Body = buffer;

    try
    {
        await next();

        buffer.Position = 0;
        response.Body = originalBody;

        var canHaveBody = response.StatusCode is not (
            StatusCodes.Status204NoContent
            or StatusCodes.Status205ResetContent
            or StatusCodes.Status304NotModified);

        var isHtml = response.ContentType?.StartsWith(
            "text/html",
            StringComparison.OrdinalIgnoreCase) == true;

        if (canHaveBody && isHtml)
        {
            using var reader = new StreamReader(
                buffer, leaveOpen: true);

            var html = await reader.ReadToEndAsync();

            var bodyEnd = html.LastIndexOf(
                "</body>",
                StringComparison.OrdinalIgnoreCase);

            // Inject scripts only into full HTML documents.
            if (bodyEnd >= 0)
            {
                const string script =
                    """
                    <script src="/_hotreload/morphdom-umd.js"></script>
                    <script src="/_hotreload/hot-reload.js"></script>
                    """;

                html = html.Insert(bodyEnd, script);

                response.ContentLength = null;

                await response.WriteAsync(html);
                return;
            }
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(originalBody);
    }
    finally
    {
        response.Body = originalBody;
    }
});

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = app.Environment.WebRootFileProvider,
    RequestPath = "/_hotreload",
    // OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-store"
});

// Serve files from the hot reload root path.
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = fileProvider,
    OnPrepareResponse = context =>
        context.Context.Response.Headers.CacheControl = "no-store"
});

// Used by the browser client to distinguish an SSE interruption from a stopped server.
app.MapGet("/_hotreload/health", () => Results.Ok());

app.MapGet("/hot-reload", async (HttpContext context, HotReloadService service, IHostApplicationLifetime lifetime) =>
{
    // Keep one SSE subscription open per browser until it disconnects or the host stops.
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache, no-store";
    context.Response.Headers["X-Accel-Buffering"] = "no";

    using var subscription = service.Subscribe();

    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);

    var cancellationToken = cancellation.Token;

    // Send an initial SSE comment immediately so the browser knows the connection is live.
    await context.Response.WriteAsync(": connected\n\n", cancellationToken);
    await context.Response.Body.FlushAsync(cancellationToken);

    try
    {
        await foreach (var message in subscription.Reader.ReadAllAsync(cancellationToken))
        {
            // Each file-system event is emitted as one JSON-encoded SSE data message.
            var json = JsonSerializer.Serialize(message, JsonSerializerOptions.Web);
            await context.Response.WriteAsync($"data: {json}\n\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
        }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    { }
});

app.Run();
