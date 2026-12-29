using Microsoft.Extensions.FileProviders;

namespace ChronicleGate.Gateway;

/// <summary>Opt-in same-origin console hosting from a trusted, prebuilt Vite dist folder.
/// Only index.html and its assets are exposed; no API fallback, directory browser,
/// forwarded-header trust, or automatic provisioning.</summary>
public static class GatewayBuiltConsole
{
    public static void MapBuiltConsole(this WebApplication app, IConfiguration configuration)
    {
        var configured = configuration["ChronicleGate:Web:DistPath"];
        if (string.IsNullOrWhiteSpace(configured)) return;
        if (!Path.IsPathFullyQualified(configured))
            throw new InvalidOperationException("Console dist path must be absolute.");
        var root = Path.GetFullPath(configured);
        var index = Path.Combine(root, "index.html");
        var assets = Path.Combine(root, "assets");
        if (!File.Exists(index) || !Directory.Exists(assets))
            throw new InvalidOperationException("Console dist must contain index.html and assets.");

        var provider = new PhysicalFileProvider(assets);
        app.Lifetime.ApplicationStopped.Register(provider.Dispose);
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = provider,
            RequestPath = "/assets",
            OnPrepareResponse = context =>
            {
                context.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            }
        });
        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(index, "text/html; charset=utf-8");
        });
    }
}
