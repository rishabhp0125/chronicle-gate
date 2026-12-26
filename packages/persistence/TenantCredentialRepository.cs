using ChronicleGate.Identity;
using Npgsql;

namespace ChronicleGate.Persistence;

/// <summary>
/// Trusted server-side persistence for machine credentials, bound to one verified workspace.
/// The scope must originate from a trusted tenant context, never an arbitrary request parameter.
/// No raw bearer token is accepted or persisted. Stored hashes must never be logged or returned
/// by a public endpoint. Role/policy checks and issuer/revoker authorization remain mandatory.
/// </summary>
public sealed class TenantCredentialRepository
{
    private readonly string connectionString;
    private readonly Guid workspaceId;

    public TenantCredentialRepository(string connectionString, Guid workspaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("A verified workspace is required.", nameof(workspaceId));
        this.connectionString = connectionString;
        this.workspaceId = workspaceId;
    }

    // Only insert newly issued credentials for an existing active machine identity.
    // Duplicate IDs/digests are errors, never an upsert that could undo revocation.
    public async Task<bool> StoreAsync(ScopedCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (credential.WorkspaceId != workspaceId || credential.IsRevoked) return false;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.machine_credentials
                (workspace_id, credential_id, identity_id, issued_at, expires_at, scopes, digest_hex)
            SELECT i.workspace_id, @credential, i.identity_id, @issued, @expires, @scopes, @digest
            FROM chronicle_gate.identities i
            WHERE i.workspace_id = @workspace AND i.identity_id = @identity
                AND i.is_active AND i.identity_kind IN ('service','application','agent')
            """, connection);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("credential", credential.CredentialId);
        command.Parameters.AddWithValue("identity", credential.IdentityId);
        command.Parameters.AddWithValue("issued", credential.IssuedAt.ToUniversalTime());
        command.Parameters.AddWithValue("expires", credential.ExpiresAt.ToUniversalTime());
        command.Parameters.AddWithValue("scopes", credential.Scopes.ToArray());
        command.Parameters.AddWithValue("digest", credential.DigestHex);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // Lookup of a credential identifier is not authentication. Callers must check current
    // identity, exact workspace/scope, expiry/revocation and role/policy via the domain gates
    // against fresh metadata, not cached authentication decisions.
    public async Task<ScopedCredential?> GetAsync(Guid credentialId, CancellationToken cancellationToken = default)
    {
        if (credentialId == Guid.Empty) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT c.identity_id, c.issued_at, c.expires_at, c.is_revoked, c.scopes, c.digest_hex
            FROM chronicle_gate.machine_credentials c
            JOIN chronicle_gate.identities i
              ON i.workspace_id = c.workspace_id AND i.identity_id = c.identity_id
            WHERE c.workspace_id = @workspace AND c.credential_id = @credential
                AND i.is_active AND i.identity_kind IN ('service','application','agent')
            """, connection);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("credential", credentialId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ScopedCredential.Restore(credentialId, workspaceId, reader.GetGuid(0),
            reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetBoolean(3), reader.GetFieldValue<string[]>(4), reader.GetString(5));
    }

    // Monotonic operation: false means no change (missing, wrong tenant or already revoked).
    public async Task<bool> RevokeAsync(Guid credentialId, CancellationToken cancellationToken = default)
    {
        if (credentialId == Guid.Empty) return false;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE chronicle_gate.machine_credentials SET is_revoked = true
            WHERE workspace_id = @workspace AND credential_id = @credential AND NOT is_revoked
            """, connection);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("credential", credentialId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
