using ChronicleGate.Contracts;

var builder = WebApplication.CreateBuilder(args);
// Fail closed on unknown profile rather than silently selecting a topology.
var profile = DeploymentProfiles.Parse(builder.Configuration["ChronicleGate:Profile"]);
var app = builder.Build();

// Intentionally expose liveness only; no data, identity, policy or dependency details.
app.MapGet("/health/live", () => Results.Ok(GatewayHealth.For(profile)));
app.Run();
