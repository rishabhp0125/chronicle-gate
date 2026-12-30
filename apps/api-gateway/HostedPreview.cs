using System.Net;
using ChronicleGate.Contracts;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;

namespace ChronicleGate.Gateway;

// Explicitly opt-in, anonymous-only consolidated host behind one verified TLS proxy.
public static class HostedPreview
{
    public static bool Configure(WebApplicationBuilder builder, DeploymentProfile profile)
    {
        var config = builder.Configuration;
        var flag = config["ChronicleGate:Hosted:Enabled"];
        if (string.IsNullOrEmpty(flag)) return false;
        if (!bool.TryParse(flag, out var enabled))
            throw new InvalidOperationException("Invalid hosted preview flag.");
        if (!enabled) return false;

        if (profile != DeploymentProfile.Consolidated ||
            !IsTrue(config["ChronicleGate:Demo:EnableAnonymousSessions"]) ||
            !IsTrue(config["ChronicleGate:Demo:EnableAnonymousRetention"]) ||
            string.IsNullOrWhiteSpace(config["ChronicleGate:Web:DistPath"]) ||
            !string.IsNullOrWhiteSpace(config["ChronicleGate:Auth:Postgres"]) ||
            IsTrue(config["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]) ||
            IsTrue(config["FORWARDEDHEADERS_ENABLED"]))
            throw new InvalidOperationException("Hosted preview requires the anonymous-only consolidated profile and explicit proxy configuration.");

        var portText = config["PORT"] ?? "10000";
        if (!int.TryParse(portText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is < 1024 or > 65535 or 18012 or 18013 or 19099)
            throw new InvalidOperationException("Invalid hosted preview port.");

        if (!IPAddress.TryParse(config["ChronicleGate:Hosted:TrustedProxyIp"], out var proxy))
            throw new InvalidOperationException("A single verified TLS proxy IP is required.");
        if (proxy.IsIPv4MappedToIPv6) proxy = proxy.MapToIPv4();
        if (proxy.Equals(IPAddress.Any) || proxy.Equals(IPAddress.IPv6Any) ||
            proxy.Equals(IPAddress.Broadcast) || proxy.IsIPv6Multicast ||
            (proxy.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                proxy.GetAddressBytes()[0] >= 224))
            throw new InvalidOperationException("A single verified TLS proxy IP is required.");

        // Deployment must verify edge header overwrite and lack of direct bypass.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(proxy);
        });

        try
        {
            var cs = new NpgsqlConnectionStringBuilder(config["ChronicleGate:Demo:AnonymousPostgres"]);
            if (cs.SslMode != SslMode.VerifyFull || string.IsNullOrWhiteSpace(cs.Host) ||
                cs.Host.StartsWith('/') || cs.Host.Contains(',') ||
                string.IsNullOrWhiteSpace(cs.Username) || string.IsNullOrWhiteSpace(cs.Password) ||
                string.IsNullOrWhiteSpace(cs.Database))
                throw new ArgumentException();
            cs["GSS Encryption Mode"] = "Disable";
            cs.Remove("Trust Server Certificate");
            cs["Log Parameters"] = false;
            cs.IncludeErrorDetail = false;
            cs.PersistSecurityInfo = false;
            cs.Pooling = true;
            cs.MinPoolSize = 0;
            cs.MaxPoolSize = 4;
            cs.KeepAlive = 0;
            cs.ConnectionIdleLifetime = 60;
            config["ChronicleGate:Demo:AnonymousPostgres"] = cs.ConnectionString;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Hosted preview requires a valid certificate-verified PostgreSQL connection.");
        }

        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        return true;
    }

    public static void MapHostedReadiness(this WebApplication app)
    {
        app.MapGet("/health/ready", async (HttpContext context, GatewayAnonymousDemo gateway,
            CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.StatusCode(await gateway.ReadyAsync(ct) ? 200 : 503);
        });
    }

    private static bool IsTrue(string? value) => bool.TryParse(value, out var enabled) && enabled;
}
