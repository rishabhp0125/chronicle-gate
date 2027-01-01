using ChronicleGate.Contracts;
using ChronicleGate.Gateway;

var builder = WebApplication.CreateBuilder(args);
// Fail closed on unknown profile rather than silently selecting a topology.
var profile = DeploymentProfiles.Parse(builder.Configuration["ChronicleGate:Profile"]);
var hostedPreview = HostedPreview.Configure(builder, profile);
builder.Services.AddGatewayAccessProbe(builder.Configuration);
builder.Services.AddSyntheticCustomerAccess(builder.Configuration);
builder.Services.AddGatewayPolicyManagement(builder.Configuration);
builder.Services.AddGatewayLineageRead(builder.Configuration);
builder.Services.AddGatewayOrderReplay(builder.Configuration);
builder.Services.AddGatewayAnonymousDemo(builder.Configuration);
var app = builder.Build();

if (hostedPreview)
{
    app.UseForwardedHeaders();
    app.MapHostedReadiness();
}
app.UseRateLimiter();
app.MapBuiltConsole(builder.Configuration);
app.MapGet("/health/live", () => Results.Ok(GatewayHealth.For(profile)));
app.MapGatewayAccessProbe();
app.MapSyntheticCustomerAccess();
app.MapGatewayPolicyManagement();
app.MapGatewayLineageRead();
app.MapGatewayOrderReplay();
app.MapGatewayDemoSessions();
app.MapGatewayAnonymousDemo();
app.Run();

