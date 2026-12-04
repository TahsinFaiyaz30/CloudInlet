using System.Text.Json;
using CloudInlet.Core;
using CloudInlet.Core.Connectors;
using CloudInlet.WebGateway;

if (args.Length < 2)
{
    Console.Error.WriteLine("Use serve CONFIG, protect CONFIG, roots CONFIG, or import CONFIG PACKAGE PUBLISHER_FINGERPRINT.");
    return 2;
}
try
{
    var settings = GatewaySettings.Load(args[1]);
    switch (args)
    {
        case ["protect", _]:
            if (!Console.IsInputRedirected) throw new InvalidDataException("Supply the connector credential through redirected standard input.");
            await settings.SaveCredentialAsync((await Console.In.ReadToEndAsync()).TrimEnd('\r', '\n'), default);
            Console.WriteLine("Saved the protected credential for this Windows user and connection.");
            break;
        case ["import", _, var package, var signer]:
            var reviewed = ConnectorManager.InspectLocal(package);
            if (!string.Equals(reviewed.Manifest.Fingerprint, signer, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The package does not match the expected publisher fingerprint.");
            var manager = settings.CreateManager();
            var plan = manager.Plan([reviewed.Manifest.Id], imports: [reviewed]);
            await manager.InstallAsync(plan);
            Console.WriteLine($"Installed {reviewed.Manifest.Name} {reviewed.Manifest.Version}.");
            break;
        case ["roots", _]:
            var (session, _) = await settings.OpenSession(default);
            using (session as IDisposable)
            {
                Console.WriteLine(JsonSerializer.Serialize(await session.GetRootsAsync(settings.Location.AccountId, default),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            }
            break;
        case ["serve", _]:
            var (connection, capabilities) = await settings.OpenSession(default);
            using (connection as IDisposable)
            using (var api = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
                   { BaseAddress = new(settings.ApiOrigin), Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 8 * 1024 * 1024 })
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseUrls(settings.ListenOrigin);
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.AddServerHeader = false;
                    // Leave room for chunk framing and the sentinel byte so the application can
                    // return HTTP 413 for oversized input. Only 1 MiB may reach a connector.
                    k.Limits.MaxRequestBodySize = GatewayEdit.MaxBytes + 64 * 1024;
                });
                builder.Logging.ClearProviders();
                builder.Services.AddCors(c => c.AddDefaultPolicy(policy => policy
                    .WithOrigins(new Uri(settings.WebOrigin).GetLeftPart(UriPartial.Authority))
                    .WithMethods("GET", "HEAD", "POST", "PUT").WithHeaders("Authorization", "Range", "If-Range", "If-Match", "Content-Type")
                    .WithExposedHeaders("Content-Range", "Content-Length", "ETag", "Accept-Ranges", "X-CloudInlet-Version")));
                await using var app = builder.Build();
                app.UseCors();
                app.Use(async (context, next) =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                    try { await next(); }
                    catch (Exception) { GatewayHttp.Fail(context, 503); }
                });
                var gateway = new GatewayHttp(settings, new(settings, connection), api, connection as ICloudStore, capabilities, app.Lifetime.ApplicationStopping);
                app.MapGet("/v1/location", (HttpContext http) => gateway.Handle(http, GatewayRoute.Location));
                app.MapGet("/v1/files", (HttpContext http) => gateway.Handle(http, GatewayRoute.Files));
                app.MapMethods("/v1/content/{id}", ["GET", "HEAD"], (HttpContext http, string id) => gateway.Handle(http, GatewayRoute.Content, id));
                app.MapPut("/v1/content/{id}", (HttpContext http, string id) => gateway.Handle(http, GatewayRoute.Edit, id));
                app.MapGet("/v1/versions/{id}", (HttpContext http, string id) => gateway.Handle(http, GatewayRoute.Versions, id));
                app.MapGet("/v1/trash", (HttpContext http) => gateway.Handle(http, GatewayRoute.Trash));
                app.MapPost("/v1/restore/{id}", (HttpContext http, string id) => gateway.Handle(http, GatewayRoute.Restore, id));
                app.MapPost("/v1/organize", (HttpContext http) => gateway.Handle(http, GatewayRoute.Organize));
                app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine("Gateway ready " + app.Urls.Single()));
                await app.RunAsync();
            }
            break;
        default:
            throw new InvalidDataException("Unknown gateway command or arguments.");
    }
    return 0;
}
catch (Exception ex)
{
    // Upstream connector exceptions can contain credential-bearing provider URLs.
    Console.Error.WriteLine($"The gateway command failed ({ex.GetType().Name}). Check the configuration, connector, and provider access.");
    return 1;
}
