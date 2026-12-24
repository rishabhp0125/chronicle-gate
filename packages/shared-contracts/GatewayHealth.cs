namespace ChronicleGate.Contracts;

/// <summary>Process liveness only. Does not assert authorization or dependency readiness.</summary>
public sealed record GatewayHealth(string Service, string Status, string Profile)
{
    public static GatewayHealth For(DeploymentProfile profile) =>
        new("chronicle-gate", "ok", profile.ToWireName());
}
