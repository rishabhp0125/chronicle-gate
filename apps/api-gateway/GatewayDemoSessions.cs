using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChronicleGate.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace ChronicleGate.Gateway;

/// <summary>
/// Private operator bootstrap for one registered fictional identity; never public signup.
/// Only session identifiers and lifetime metadata are stored, never bearer tokens or bootstrap secrets.
/// </summary>
public sealed class GatewayDemoSessions
{
    private const int MaxSessions = 8;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly string? connection, issuer, audience;
    private readonly byte[]? key, bootstrapDigest;
    private readonly Guid workspace, actor;
    public bool Required { get; }
    public bool Enabled => connection is not null;

    private GatewayDemoSessions(bool required, string? connection = null,
        string? issuer = null, string? audience = null, byte[]? key = null,
        byte[]? bootstrapDigest = null, Guid workspace = default, Guid actor = default) =>
        (Required, this.connection, this.issuer, this.audience, this.key, this.bootstrapDigest, this.workspace, this.actor) =
            (required, connection, issuer, audience, key, bootstrapDigest, workspace, actor);

    internal static GatewayDemoSessions FromConfiguration(IConfiguration config)
    {
        var flag = config["ChronicleGate:Demo:EnableHumanSessions"];
        if (string.IsNullOrEmpty(flag) || bool.TryParse(flag, out var enabled) && !enabled)
            return new(false);
        if (!bool.TryParse(flag, out enabled) || !enabled ||
            !GatewaySyntheticCustomer.FromConfiguration(config).Enabled ||
            !Guid.TryParse(config["ChronicleGate:Demo:WorkspaceId"], out var workspace) || workspace == Guid.Empty ||
            !Guid.TryParse(config["ChronicleGate:Demo:SessionActorId"], out var actor) || actor == Guid.Empty)
            return new(true);
        var issuer = config["ChronicleGate:Auth:JwtIssuer"];
        var audience = config["ChronicleGate:Auth:JwtAudience"];
        var keyText = config["ChronicleGate:Auth:JwtKeyBase64"];
        var digestText = config["ChronicleGate:Demo:BootstrapSha256Hex"];
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) ||
            string.IsNullOrWhiteSpace(keyText) || digestText?.Length != 64)
            return new(true);
        try
        {
            var signingKey = Convert.FromBase64String(keyText);
            var digest = Convert.FromHexString(digestText);
            if (signingKey.Length < 32)
            {
                CryptographicOperations.ZeroMemory(signingKey);
                return new(true);
            }
            var settings = new NpgsqlConnectionStringBuilder(config["ChronicleGate:Auth:Postgres"]!)
            {
                Timeout = 5, CommandTimeout = 5, MaxPoolSize = 10, IncludeErrorDetail = false
            };
            return new(true, settings.ConnectionString, issuer, audience, signingKey, digest, workspace, actor);
        }
        catch (ArgumentException) { return new(true); }
        catch (FormatException) { return new(true); }
    }

    internal bool Supports(Guid requestedWorkspace) => Enabled && requestedWorkspace == workspace;

    private bool ProvesBootstrap(string authorization)
    {
        const string scheme = "ChronicleGateDemo ";
        if (bootstrapDigest is null || authorization.Length != scheme.Length + 64 ||
            !authorization.StartsWith(scheme, StringComparison.Ordinal)) return false;
        try
        {
            var secret = Convert.FromHexString(authorization[scheme.Length..]);
            try
            {
                var digest = SHA256.HashData(secret);
                return CryptographicOperations.FixedTimeEquals(digest, bootstrapDigest);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch (FormatException) { return false; }
    }

    internal async Task<bool> AcceptsAsync(HumanJwtSubject subject, DateTimeOffset now, CancellationToken ct)
    {
        // A token minted by this module must never fall back to a legacy non-session token,
        // including after disabling the module. In the configured demo, all human tokens need a live session.
        if (subject.SessionId is null)
            return !Required || Enabled && subject.WorkspaceId != workspace;
        if (!Enabled || subject.WorkspaceId != workspace || subject.IdentityId != actor) return false;
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT 1 FROM chronicle_gate.human_sessions
            WHERE workspace_id=@w AND identity_id=@a AND session_id=@s
              AND NOT is_revoked AND issued_at<=@now AND expires_at>@now
            """, db);
        cmd.Parameters.AddWithValue("w", workspace);
        cmd.Parameters.AddWithValue("a", actor);
        cmd.Parameters.AddWithValue("s", subject.SessionId.Value);
        cmd.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    internal async Task<IResult> IssueAsync(Guid requestedWorkspace, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Enabled) return Results.StatusCode(503);
        if (!context.Request.IsHttps) return Results.StatusCode(403);
        var auth = context.Request.Headers.Authorization;
        if (auth.Count != 1 || string.IsNullOrEmpty(auth[0])) return Results.StatusCode(401);
        if (!Supports(requestedWorkspace) || !ProvesBootstrap(auth[0]!)) return Results.StatusCode(403);
        try
        {
            // No user-supplied identity, role, scope, lifetime, or other input is accepted.
            if (context.Request.ContentLength is > 0 ||
                await context.Request.Body.ReadAsync(new byte[1].AsMemory(), ct) != 0) return Results.StatusCode(400);
            var now = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
            var expires = now + Lifetime;
            var session = Guid.NewGuid();
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync(ct);
            await using var tx = await db.BeginTransactionAsync(ct);
            // Serialize cap checks and pruning across replicas for this workspace. Lock the
            // configured identity in the same ordering as domain reads (actor then session).
            await using (var gate = Command("SELECT pg_advisory_xact_lock(hashtextextended(CAST(@w AS text), 8732401))"))
                await gate.ExecuteNonQueryAsync(ct);
            await using (var active = Command("""
                SELECT 1 FROM chronicle_gate.identities
                WHERE workspace_id=@w AND identity_id=@a AND identity_kind='human' AND is_active FOR SHARE
                """))
                if (await active.ExecuteScalarAsync(ct) is null) return Results.StatusCode(403);
            await using (var prune = Command("""
                DELETE FROM chronicle_gate.human_sessions WHERE workspace_id=@w AND (is_revoked OR expires_at<=@now)
                """))
                await prune.ExecuteNonQueryAsync(ct);
            await using (var count = Command("SELECT count(*) FROM chronicle_gate.human_sessions WHERE workspace_id=@w"))
                if ((long)(await count.ExecuteScalarAsync(ct))! >= MaxSessions) return Results.StatusCode(429);
            await using (var insert = Command("""
                INSERT INTO chronicle_gate.human_sessions(workspace_id,identity_id,session_id,issued_at,expires_at)
                VALUES (@w,@a,@s,@now,@expires)
                """))
            {
                insert.Parameters.AddWithValue("s", session);
                insert.Parameters.AddWithValue("expires", expires);
                await insert.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return Results.Json(new { accessToken = Mint(now, expires, session), expiresAt = expires }, statusCode: 201);

            NpgsqlCommand Command(string sql)
            {
                var cmd = new NpgsqlCommand(sql, db, tx);
                cmd.Parameters.AddWithValue("w", workspace);
                cmd.Parameters.AddWithValue("a", actor);
                cmd.Parameters.AddWithValue("now", now);
                return cmd;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); } // Never print tokens/connection details.
    }

    internal async Task<IResult> RevokeAsync(Guid requestedWorkspace, HttpContext context, TimeProvider clock, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Enabled) return Results.StatusCode(503);
        if (!context.Request.IsHttps) return Results.StatusCode(403);
        var auth = context.Request.Headers.Authorization;
        if (auth.Count != 1 || string.IsNullOrEmpty(auth[0])) return Results.StatusCode(401);
        if (!Supports(requestedWorkspace) || auth[0]!.Length > 8200 ||
            !auth[0]!.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Results.StatusCode(403);
        try
        {
            if (context.Request.ContentLength is > 0 ||
                await context.Request.Body.ReadAsync(new byte[1].AsMemory(), ct) != 0) return Results.StatusCode(400);
            var now = clock.GetUtcNow();
            var subject = new HumanJwtValidator(issuer!, audience!, key!).Validate(auth[0]![7..], now);
            if (subject?.WorkspaceId != workspace || subject.IdentityId != actor ||
                subject.SessionId is not Guid session) return Results.StatusCode(403);
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync(ct);
            // Lock conflicts with the customer and policy transaction session fences.
            await using var cmd = new NpgsqlCommand("""
                UPDATE chronicle_gate.human_sessions SET is_revoked=true
                WHERE workspace_id=@w AND identity_id=@a AND session_id=@s
                  AND issued_at<=@now AND expires_at>@now
                """, db);
            cmd.Parameters.AddWithValue("w", workspace);
            cmd.Parameters.AddWithValue("a", actor);
            cmd.Parameters.AddWithValue("s", session);
            cmd.Parameters.AddWithValue("now", now.ToUniversalTime());
            await cmd.ExecuteNonQueryAsync(ct);
            return Results.NoContent(); // Idempotent, including previously pruned sessions.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Results.StatusCode(503); }
    }

    private string Mint(DateTimeOffset issued, DateTimeOffset expires, Guid session)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"at+jwt\"}"));
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer, aud = audience, sub = actor.ToString("D"), workspace_id = workspace.ToString("D"),
            iat = issued.ToUnixTimeSeconds(), nbf = issued.ToUnixTimeSeconds(), exp = expires.ToUnixTimeSeconds(),
            jti = session.ToString("D")
        }));
        var input = $"{header}.{payload}";
        return $"{input}.{Encode(HMACSHA256.HashData(key!, Encoding.ASCII.GetBytes(input)))}";
    }
}

public static class GatewayDemoSessionEndpoints
{
    public static IEndpointRouteBuilder MapGatewayDemoSessions(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/workspaces/{workspaceId:guid}/demo/session",
            (Guid workspaceId, HttpContext context, GatewayDemoSessions sessions, TimeProvider clock, CancellationToken ct) =>
                sessions.IssueAsync(workspaceId, context, clock, ct)).RequireRateLimiting("gateway-access-probe");
        endpoints.MapPost("/api/workspaces/{workspaceId:guid}/demo/session/revoke",
            (Guid workspaceId, HttpContext context, GatewayDemoSessions sessions, TimeProvider clock, CancellationToken ct) =>
                sessions.RevokeAsync(workspaceId, context, clock, ct)).RequireRateLimiting("gateway-access-probe");
        return endpoints;
    }
}
