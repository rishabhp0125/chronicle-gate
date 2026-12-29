using System.Text.Json;
using Xunit;

namespace ChronicleGate.Replay.Tests;

public sealed class RegisteredAnonymousOrderScenarioTests
{
    [Fact]
    public void DuplicateScenarioConsumesStockOnce()
    {
        var result = RegisteredAnonymousOrderScenarios.Run(Guid.NewGuid(), Guid.NewGuid(), "duplicate-order");
        Assert.True(result.Passed);
        Assert.Equal(new[] {
            new AnonymousOrderScenarioObservation("attempt-1", "Pending", 0, 5, true, true, false),
            new AnonymousOrderScenarioObservation("attempt-2", "Pending", 0, 5, false, false, false),
            new AnonymousOrderScenarioObservation("attempt-3", "Paid", 2, 3, true, true, false)
        }, result.Observations.ToArray());
        Assert.Contains(result.Checks, check => check.Name == "inventory-consumed-once" && check.Passed);
    }

    [Fact]
    public void PaymentOutageExhaustsAttemptsWithoutConsumingStock()
    {
        var result = RegisteredAnonymousOrderScenarios.Run(Guid.NewGuid(), Guid.NewGuid(), "payment-outage");
        Assert.True(result.Passed);
        Assert.Equal(new[] {
            new AnonymousOrderScenarioObservation("attempt-1", "Pending", 0, 5, false, false, false),
            new AnonymousOrderScenarioObservation("attempt-2", "Pending", 0, 5, false, false, false),
            new AnonymousOrderScenarioObservation("attempt-3", "Exhausted", 0, 5, false, true, false)
        }, result.Observations.ToArray());
        Assert.Contains(result.Checks, check => check.Name == "outage-differs-from-fixture-recovery" && check.Passed);
    }

    [Theory]
    [InlineData("duplicate-order")]
    [InlineData("payment-outage")]
    public void ResponsesAreDeterministicAndExposeNoWorkspaceIdentity(string slug)
    {
        var workspace = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var result = RegisteredAnonymousOrderScenarios.Run(workspace, runId, slug);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(result, options);
        Assert.Equal(json, JsonSerializer.Serialize(RegisteredAnonymousOrderScenarios.Run(workspace, runId, slug), options));
        Assert.Equal(json, JsonSerializer.Serialize(RegisteredAnonymousOrderScenarios.Run(Guid.NewGuid(), runId, slug), options));
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("synthetic-fixture", root.GetProperty("evidence").GetString());
        Assert.Equal(runId, root.GetProperty("runId").GetGuid());
        Assert.Equal(slug, root.GetProperty("scenario").GetString());
        Assert.Equal(new[] { "checks", "evidence", "observations", "passed", "runId", "scenario" },
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.InRange(root.GetProperty("checks").GetArrayLength(), 1, 10);
        Assert.Equal(3, root.GetProperty("observations").GetArrayLength());
        Assert.DoesNotContain(workspace.ToString(), json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Duplicate-order")]
    [InlineData("arbitrary-fault")]
    public void RejectsNonRegisteredSlugs(string slug) =>
        Assert.Throws<ArgumentException>(() => RegisteredAnonymousOrderScenarios.Run(Guid.NewGuid(), Guid.NewGuid(), slug));

    [Fact]
    public void RequiresTrustedWorkspaceAndRunIdentity()
    {
        Assert.Throws<ArgumentException>(() => RegisteredAnonymousOrderScenarios.Run(Guid.Empty, Guid.NewGuid(), "duplicate-order"));
        Assert.Throws<ArgumentException>(() => RegisteredAnonymousOrderScenarios.Run(Guid.NewGuid(), Guid.Empty, "payment-outage"));
    }
}
