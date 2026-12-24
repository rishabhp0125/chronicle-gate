using System.Text.Json;
using ChronicleGate.Contracts;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class DeploymentProfileTests
{
    [Theory]
    [InlineData(null, DeploymentProfile.Local)]
    [InlineData("local", DeploymentProfile.Local)]
    [InlineData("consolidated", DeploymentProfile.Consolidated)]
    public void SupportedProfilesAreParsed(string? value, DeploymentProfile expected)
        => Assert.Equal(expected, DeploymentProfiles.Parse(value));

    [Theory]
    [InlineData("")]
    [InlineData("Local")]
    [InlineData("production")]
    [InlineData(" local ")]
    public void UnknownProfilesFailClosed(string value)
        => Assert.Throws<ArgumentException>(() => DeploymentProfiles.Parse(value));

    [Fact]
    public void UnexpectedEnumCannotBecomeAProfile()
        => Assert.Throws<ArgumentOutOfRangeException>(() => ((DeploymentProfile)99).ToWireName());

    [Theory]
    [InlineData(DeploymentProfile.Local, "local")]
    [InlineData(DeploymentProfile.Consolidated, "consolidated")]
    public void LivenessContractHasOnlyExpectedFields(DeploymentProfile profile, string wireName)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(
            GatewayHealth.For(profile), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var root = document.RootElement;
        Assert.Equal(3, root.EnumerateObject().Count());
        Assert.Equal("chronicle-gate", root.GetProperty("service").GetString());
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(wireName, root.GetProperty("profile").GetString());
    }
}
