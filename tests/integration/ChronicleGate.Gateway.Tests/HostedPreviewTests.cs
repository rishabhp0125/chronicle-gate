using ChronicleGate.Contracts;
using ChronicleGate.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class HostedPreviewTests
{
    private static WebApplicationBuilder Build()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["PORT"] = "10000",
            ["ChronicleGate:Hosted:Enabled"] = "true",
            ["ChronicleGate:Hosted:TrustedProxyIp"] = "192.0.2.10",
            ["ChronicleGate:Demo:EnableAnonymousSessions"] = "true",
            ["ChronicleGate:Demo:EnableAnonymousRetention"] = "true",
            ["ChronicleGate:Web:DistPath"] = "/app/web",
            ["ChronicleGate:Demo:AnonymousPostgres"] =
                "Host=localhost;Database=fixture;Username=fixture;Password=fixture-only;SSL Mode=VerifyFull"
        });
        return builder;
    }

    [Fact]
    public async Task HostedConfigurationRestrictsProxyAndDatabase()
    {
        var builder = Build();
        Assert.True(HostedPreview.Configure(builder, DeploymentProfile.Consolidated));
        await using var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal(1, options.ForwardLimit);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), Assert.Single(options.KnownProxies));
        Assert.Empty(options.KnownIPNetworks);
        var cs = new NpgsqlConnectionStringBuilder(builder.Configuration["ChronicleGate:Demo:AnonymousPostgres"]);
        Assert.Equal(SslMode.VerifyFull, cs.SslMode);
        Assert.False(cs.IncludeErrorDetail);
        Assert.Equal(4, cs.MaxPoolSize);
        Assert.Equal(0, cs.MinPoolSize);
        Assert.Equal(0, cs.KeepAlive);
    }

    [Theory]
    [InlineData("ChronicleGate:Hosted:TrustedProxyIp", null)]
    [InlineData("ChronicleGate:Hosted:TrustedProxyIp", "0.0.0.0")]
    [InlineData("ChronicleGate:Hosted:TrustedProxyIp", "::ffff:0.0.0.0")]
    [InlineData("ChronicleGate:Hosted:TrustedProxyIp", "192.0.2.0/24")]
    [InlineData("ChronicleGate:Hosted:Enabled", "on")]
    [InlineData("ChronicleGate:Demo:EnableAnonymousRetention", "false")]
    [InlineData("ChronicleGate:Auth:Postgres", "operator-fixture-only")]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true")]
    [InlineData("PORT", "18012")]
    [InlineData("PORT", "65536")]
    [InlineData("ChronicleGate:Demo:AnonymousPostgres",
        "Host=localhost;Database=fixture;Username=fixture;Password=fixture-only;SSL Mode=Require")]
    [InlineData("ChronicleGate:Demo:AnonymousPostgres", "bad-field=fixture-only")]
    public void InvalidHostedConfigurationFailsClosed(string key, string? value)
    {
        var builder = Build();
        builder.Configuration[key] = value;
        var exception = Assert.Throws<InvalidOperationException>(() =>
            HostedPreview.Configure(builder, DeploymentProfile.Consolidated));
        Assert.DoesNotContain("fixture-only", exception.Message);
    }

    [Fact]
    public void HostedProfileIsOptInAndCannotUseLocalTopology()
    {
        var builder = Build();
        Assert.Throws<InvalidOperationException>(() => HostedPreview.Configure(builder, DeploymentProfile.Local));
        builder.Configuration["ChronicleGate:Hosted:Enabled"] = "false";
        Assert.False(HostedPreview.Configure(builder, DeploymentProfile.Local));
    }
}
