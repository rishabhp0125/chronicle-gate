namespace ChronicleGate.Contracts;

/// <summary>Supported topology selections, not proof of dependency readiness.</summary>
public enum DeploymentProfile
{
    Local,
    Consolidated
}

public static class DeploymentProfiles
{
    public static DeploymentProfile Parse(string? value) => value switch
    {
        null or "local" => DeploymentProfile.Local,
        "consolidated" => DeploymentProfile.Consolidated,
        _ => throw new ArgumentException("ChronicleGate profile must be local or consolidated.")
    };

    public static string ToWireName(this DeploymentProfile profile) => profile switch
    {
        DeploymentProfile.Local => "local",
        DeploymentProfile.Consolidated => "consolidated",
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    };
}
