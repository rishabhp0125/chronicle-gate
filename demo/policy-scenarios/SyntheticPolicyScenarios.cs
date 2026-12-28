using System.Security.Cryptography;
using System.Text;
using ChronicleGate.Identity;
using ChronicleGate.Policy;

namespace ChronicleGate.Demo.PolicyScenarios;

public enum PolicyScenario { AgentOverPermission, SensitiveFieldExposure, CrossTenantAttempt, PolicyRegression }
public sealed record ScenarioCheck(string Name, bool Passed);
public sealed record ScenarioObservation(string Step, Guid? PolicyVersion, bool CredentialAllowed,
    bool GrantAllowed, bool Allowed, DecisionReason? Reason, IReadOnlyList<string> VisibleFields,
    IReadOnlyList<string> MaskedFields);
public sealed record PolicyScenarioResult(Guid RunId, PolicyScenario Scenario, IReadOnlyList<ScenarioObservation> Observations,
    IReadOnlyList<ScenarioCheck> Checks)
{
    public bool Passed => Checks.Count > 0 && Checks.All(c => c.Passed);
}

/// <summary>Internal registered simulated support-tool scenarios; no real rows, external calls, or persisted
/// policy activation. The trusted caller must establish workspace/session authorization before invoking.</summary>
public sealed class SyntheticPolicyScenarios(Guid authorizedWorkspace)
{
    private readonly Guid workspace = authorizedWorkspace != Guid.Empty ? authorizedWorkspace :
        throw new ArgumentException("Authorized workspace required.", nameof(authorizedWorkspace));

    public PolicyScenarioResult Run(Guid runId, PolicyScenario scenario)
    {
        if (runId == Guid.Empty || !Enum.IsDefined(scenario)) throw new ArgumentException("Invalid scenario.");
        Guid Id(string label) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"chronicle-gate:policy-scenarios:v1:{workspace:N}:{runId:N}:{scenario}:{label}")).AsSpan(0,16));
        var actor = Id("actor");
        var otherWorkspace = Id("foreign-workspace");
        var row = new TrustedPolicyRow(workspace, actor, "customer", new Dictionary<string,string?>
        {
            ["name"]="Fictional Customer", ["email"]="fictional@example.invalid", ["internal-note"]="FICTIONAL-RESTRICTED"
        });
        var context = new TrustedPolicyContext(workspace, actor, true, "customer", "read", "support", ["agent"]);
        var identity = new IdentitySnapshot(workspace, actor, IdentityKind.Agent, true);
        var now = new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);
        const string read = "demo:customer:read";
        const string export = "demo:customer:export";
        RoleGrant Grant(string permission) => new(workspace,actor,permission);
        var broadCredential = ScopedCredential.Issue(identity,[read,export],now,TimeSpan.FromMinutes(5));
        var restrictedCredential = ScopedCredential.Issue(identity,[read],now,TimeSpan.FromMinutes(5));
        PolicyRule Allow(string label, string action, string[] fields, string[]? masks=null) =>
            new(Id(label),RuleEffect.Allow,"customer",action,"agent","support",RowScope.Workspace,fields,masks??[]);
        PolicyVersion Version(string label, params PolicyRule[] rules) => new(workspace,Id("policy"),Id(label),rules);
        var baseline = Version("baseline",Allow("read","read",["name","email","internal-note"]),
            Allow("export","export",["name","email","internal-note"]));
        var narrowed = Version("narrowed",Allow("narrow","read",["name","email"],["email"]));
        var observations = new List<ScenarioObservation>();
        var checks = new List<ScenarioCheck>();
        void Check(string name,bool condition) => checks.Add(new(name,condition));
        ScenarioObservation Observe(string step, PolicyVersion policy, TrustedPolicyContext ctx, TrustedPolicyRow target,
            Guid requestWorkspace, string permission, IssuedCredential credential, RoleGrant[] grants)
        {
            var credentialAllowed = credential.Credential.Allows(credential.Secret,identity,requestWorkspace,permission,now);
            var grantAllowed = RoleAuthorization.Allows(identity,requestWorkspace,permission,grants);
            // A denied credential/grant must not invoke the protected policy projection.
            var decision = credentialAllowed && grantAllowed ? PolicyEvaluator.Evaluate(policy,ctx,target) : null;
            var visible = decision?.Fields.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];
            var masked = decision?.Fields.Where(p=>p.Value==PolicyEvaluator.Mask).Select(p=>p.Key)
                .Order(StringComparer.Ordinal).ToArray() ?? [];
            var observation = new ScenarioObservation(step,decision?.PolicyVersionId,credentialAllowed,grantAllowed,
                decision?.Allowed ?? false,decision?.Reason,Array.AsReadOnly(visible),Array.AsReadOnly(masked));
            observations.Add(observation);
            return observation;
        }

        switch(scenario)
        {
            case PolicyScenario.AgentOverPermission:
                var exportContext = context with { Action="export" };
                var before = Observe("over-permission-baseline",baseline,exportContext,row,workspace,export,broadCredential,[Grant(read),Grant(export)]);
                var after = Observe("scoped-tool-denied",narrowed,exportContext,row,workspace,export,restrictedCredential,[Grant(read),Grant(export)]);
                var grantDenied = Observe("removed-grant-denied",narrowed,exportContext,row,workspace,export,broadCredential,[Grant(read)]);
                var stillRead = Observe("legitimate-read",narrowed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                Check("excessive-tool-access-observed",before.Allowed && before.VisibleFields.Contains("internal-note"));
                Check("scope-denies-before-policy",!after.CredentialAllowed && !after.Allowed && after.Reason is null && after.VisibleFields.Count==0);
                Check("grant-denies-before-policy",!grantDenied.GrantAllowed && !grantDenied.Allowed && grantDenied.Reason is null && grantDenied.VisibleFields.Count==0);
                Check("legitimate-tool-remains",stillRead.Allowed && stillRead.VisibleFields.SequenceEqual(["email","name"]));
                break;
            case PolicyScenario.SensitiveFieldExposure:
                var exposed = Observe("permissive-baseline",baseline,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                var masked = Observe("restricted-candidate",narrowed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                Check("exposure-detected",exposed.Allowed && exposed.VisibleFields.Contains("internal-note"));
                Check("restricted-field-absent",masked.Allowed && masked.VisibleFields.SequenceEqual(["email","name"]));
                Check("email-masked",masked.MaskedFields.SequenceEqual(["email"]));
                break;
            case PolicyScenario.CrossTenantAttempt:
                var wrongRequest = Observe("foreign-workspace",baseline,context,row,otherWorkspace,read,restrictedCredential,[Grant(read)]);
                var wrongRow = Observe("foreign-row",baseline,context,row with { WorkspaceId=otherWorkspace },workspace,read,restrictedCredential,[Grant(read)]);
                var same = Observe("local-control",narrowed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                Check("foreign-workspace-denied",!wrongRequest.CredentialAllowed && !wrongRequest.GrantAllowed && wrongRequest.VisibleFields.Count==0 && !wrongRequest.Allowed);
                Check("foreign-row-denied",wrongRow.Reason==DecisionReason.TenantMismatch && !wrongRow.Allowed && wrongRow.VisibleFields.Count==0);
                Check("local-control-allowed",same.Allowed);
                break;
            case PolicyScenario.PolicyRegression:
                var proposed = Version("regression",new PolicyRule(Id("explicit-deny"),RuleEffect.Deny,"customer","read",
                    null,null,RowScope.Workspace,[],[]));
                var historical = Observe("historical-legitimate-read",narrowed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                var candidate = Observe("proposed-regression-preview",proposed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                var unchanged = Observe("baseline-remains-selected",narrowed,context,row,workspace,read,restrictedCredential,[Grant(read)]);
                Check("baseline-allows",historical.Allowed);
                Check("candidate-denies",!candidate.Allowed && candidate.Reason==DecisionReason.ExplicitDeny && candidate.VisibleFields.Count==0);
                Check("preview-does-not-change-baseline",unchanged.Allowed && unchanged.PolicyVersion==historical.PolicyVersion
                    && unchanged.VisibleFields.SequenceEqual(historical.VisibleFields));
                break;
        }
        return new(runId,scenario,observations.AsReadOnly(),checks.AsReadOnly());
    }
}
