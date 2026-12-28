using System.Text.Json;
using ChronicleGate.Demo.PolicyScenarios;
using ChronicleGate.Policy;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class SyntheticPolicyScenariosTests
{
    [Theory]
    [InlineData(PolicyScenario.AgentOverPermission, 4)]
    [InlineData(PolicyScenario.SensitiveFieldExposure, 2)]
    [InlineData(PolicyScenario.CrossTenantAttempt, 3)]
    [InlineData(PolicyScenario.PolicyRegression, 3)]
    public void RegisteredScenariosRunActualChecksAndReturnOnlyDeterministicMetadata(PolicyScenario scenario,int count)
    {
        var workspace=Guid.NewGuid(); var run=Guid.NewGuid();
        var controller=new SyntheticPolicyScenarios(workspace);
        var result=controller.Run(run,scenario);
        Assert.Equal(count,result.Observations.Count);
        Assert.True(result.Passed);
        Assert.All(result.Checks, c=>Assert.True(c.Passed,c.Name));
        var serialized=JsonSerializer.Serialize(result);
        Assert.Equal(serialized,JsonSerializer.Serialize(controller.Run(run,scenario)));
        Assert.DoesNotContain("fictional@example.invalid",serialized);
        Assert.DoesNotContain("FICTIONAL-RESTRICTED",serialized);
        Assert.DoesNotContain("Fictional Customer",serialized);
        Assert.DoesNotContain("DigestHex",serialized);
        Assert.DoesNotContain("Secret",serialized);
        var foreign=new SyntheticPolicyScenarios(Guid.NewGuid()).Run(run,scenario);
        Assert.NotEqual(result.Observations.First(x=>x.PolicyVersion.HasValue).PolicyVersion,
            foreign.Observations.First(x=>x.PolicyVersion.HasValue).PolicyVersion);
        Assert.All(result.Observations.Where(x=>!x.Allowed), x=>Assert.Empty(x.VisibleFields));
    }

    [Fact]
    public void AgentScopeGrantAndPolicyAreIndependentAndRegressionIsPreviewOnly()
    {
        var controller=new SyntheticPolicyScenarios(Guid.NewGuid());
        var support=controller.Run(Guid.NewGuid(),PolicyScenario.AgentOverPermission).Observations;
        Assert.True(support[0].Allowed);
        Assert.False(support[1].CredentialAllowed);
        Assert.True(support[1].GrantAllowed);
        Assert.Null(support[1].Reason);
        Assert.True(support[2].CredentialAllowed);
        Assert.False(support[2].GrantAllowed);
        Assert.Null(support[2].Reason);
        Assert.True(support[3].Allowed);
        var foreign=controller.Run(Guid.NewGuid(),PolicyScenario.CrossTenantAttempt).Observations;
        Assert.Equal(DecisionReason.TenantMismatch,foreign[1].Reason);
        var regression=controller.Run(Guid.NewGuid(),PolicyScenario.PolicyRegression).Observations;
        Assert.Equal(DecisionReason.ExplicitDeny,regression[1].Reason);
        Assert.NotEqual(regression[0].PolicyVersion,regression[1].PolicyVersion);
        Assert.Equal(regression[0].PolicyVersion,regression[2].PolicyVersion);
        Assert.Throws<ArgumentException>(()=>controller.Run(Guid.Empty,PolicyScenario.PolicyRegression));
        Assert.Throws<ArgumentException>(()=>controller.Run(Guid.NewGuid(),(PolicyScenario)999));
        Assert.Throws<ArgumentException>(()=>new SyntheticPolicyScenarios(Guid.Empty));
    }
}
