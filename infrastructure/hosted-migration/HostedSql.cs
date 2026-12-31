// Fixed identifiers only; no interpolated secrets, roles, SQL or schema names.
internal static class HostedSql
{
    public const string Preflight = """
        DO $cg$
        DECLARE
          runtime_oid oid;
          owner_oid oid;
        BEGIN
          SELECT oid INTO STRICT owner_oid FROM pg_roles WHERE rolname = 'cg_hosted_migrator';
          SELECT oid INTO STRICT runtime_oid FROM pg_roles WHERE rolname = 'cg_hosted_runtime';
          IF current_user <> 'cg_hosted_migrator' OR session_user <> current_user OR
             EXISTS (SELECT 1 FROM pg_roles WHERE oid IN (owner_oid, runtime_oid)
               AND (NOT rolcanlogin OR rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls)) OR
             EXISTS (SELECT 1 FROM pg_auth_members WHERE member IN (owner_oid, runtime_oid)) OR
             has_database_privilege(runtime_oid, current_database(), 'CREATE') OR
             has_schema_privilege(runtime_oid, 'public', 'CREATE') THEN
            RAISE EXCEPTION 'Unsafe migration or runtime role' USING ERRCODE = 'CG001';
          END IF;

          -- Reject unsafe owner defaults before any new object can become visible.
          IF EXISTS (SELECT 1 FROM pg_default_acl d
            CROSS JOIN LATERAL aclexplode(d.defaclacl) a
            WHERE d.defaclrole = owner_oid
              AND (d.defaclnamespace = 0 OR d.defaclnamespace IN
                (SELECT oid FROM pg_namespace WHERE nspname IN ('public','chronicle_gate')))
              AND a.grantee <> owner_oid) THEN
            RAISE EXCEPTION 'Unsafe migration default privileges' USING ERRCODE = 'CG002';
          END IF;

          IF EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'chronicle_gate' AND nspowner <> owner_oid) OR
             EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE (n.nspname = 'chronicle_gate' OR
                 (n.nspname = 'public' AND c.relname IN ('__EFMigrationsHistory','__CGDemoSessionMigrations')))
               AND c.relowner <> owner_oid) THEN
            RAISE EXCEPTION 'Existing ChronicleGate objects not owned by migrator' USING ERRCODE = 'CG003';
          END IF;
          -- Do not silently adopt existing API/third-party or PUBLIC grants.
          IF EXISTS (SELECT 1 FROM pg_namespace n CROSS JOIN LATERAL
              aclexplode(coalesce(n.nspacl, acldefault('n', n.nspowner))) a
              WHERE n.nspname = 'chronicle_gate' AND a.grantee NOT IN (owner_oid, runtime_oid)) OR
             EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               CROSS JOIN LATERAL aclexplode(coalesce(c.relacl, acldefault('r', c.relowner))) a
               WHERE c.relkind IN ('r','p','v','m','f') AND
                 (n.nspname = 'chronicle_gate' OR (n.nspname = 'public'
                   AND c.relname IN ('__EFMigrationsHistory','__CGDemoSessionMigrations')))
                 AND a.grantee NOT IN (owner_oid, runtime_oid)) THEN
            RAISE EXCEPTION 'Unexpected existing ChronicleGate ACL' USING ERRCODE = 'CG004';
          END IF;
        END $cg$;
        """;

    public const string Grants = """
        REVOKE ALL ON SCHEMA chronicle_gate FROM PUBLIC, cg_hosted_runtime;
        REVOKE ALL ON ALL TABLES IN SCHEMA chronicle_gate FROM PUBLIC, cg_hosted_runtime;
        REVOKE ALL ON ALL SEQUENCES IN SCHEMA chronicle_gate FROM PUBLIC, cg_hosted_runtime;
        REVOKE ALL ON ALL FUNCTIONS IN SCHEMA chronicle_gate FROM PUBLIC, cg_hosted_runtime;
        REVOKE ALL ON TABLE public."__EFMigrationsHistory", public."__CGDemoSessionMigrations"
          FROM PUBLIC, cg_hosted_runtime;
        GRANT USAGE ON SCHEMA chronicle_gate TO cg_hosted_runtime;
        GRANT SELECT, INSERT, DELETE ON chronicle_gate.workspaces TO cg_hosted_runtime;
        GRANT SELECT, INSERT, UPDATE, DELETE ON chronicle_gate.anonymous_demo_sessions TO cg_hosted_runtime;
        GRANT SELECT, INSERT, DELETE ON chronicle_gate.anonymous_scenario_runs TO cg_hosted_runtime;
        """;

    public const string Verify = """
        DO $cg$
        DECLARE
          runtime_oid oid;
          owner_oid oid;
          obj record;
          privilege text;
          expected boolean;
        BEGIN
          SELECT oid INTO STRICT owner_oid FROM pg_roles WHERE rolname = 'cg_hosted_migrator';
          SELECT oid INTO STRICT runtime_oid FROM pg_roles WHERE rolname = 'cg_hosted_runtime';
          IF NOT has_schema_privilege(runtime_oid, 'chronicle_gate', 'USAGE') OR
             has_schema_privilege(runtime_oid, 'chronicle_gate', 'CREATE') OR
             NOT has_database_privilege(runtime_oid, current_database(), 'CONNECT') OR
             NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname = 'chronicle_gate' AND c.relkind = 'r'
               AND c.relname NOT IN ('workspaces','anonymous_demo_sessions','anonymous_scenario_runs')) OR
             (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname = 'chronicle_gate' AND c.relkind = 'r'
               AND c.relname IN ('workspaces','anonymous_demo_sessions','anonymous_scenario_runs')) <> 3 OR
             (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE n.nspname = 'public' AND c.relkind = 'r'
               AND c.relname IN ('__EFMigrationsHistory','__CGDemoSessionMigrations')) <> 2 THEN
            RAISE EXCEPTION 'Unexpected hosted database schema or schema privileges' USING ERRCODE = 'CG005';
          END IF;

          FOR obj IN SELECT c.oid, c.relname, c.relowner, c.relacl, n.nspname
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r','p','v','m','f') AND (n.nspname = 'chronicle_gate'
              OR (n.nspname = 'public' AND c.relname IN ('__EFMigrationsHistory','__CGDemoSessionMigrations')))
          LOOP
            IF obj.relowner <> owner_oid OR EXISTS (
              SELECT 1 FROM aclexplode(coalesce(obj.relacl, acldefault('r', obj.relowner))) a
              WHERE a.grantee NOT IN (owner_oid, runtime_oid) OR (a.grantee = runtime_oid AND a.is_grantable)
            ) THEN RAISE EXCEPTION 'Unexpected table ACL or grant option' USING ERRCODE = 'CG006'; END IF;

            FOREACH privilege IN ARRAY ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER','MAINTAIN']
            LOOP
              expected := obj.nspname = 'chronicle_gate' AND (
                (obj.relname IN ('workspaces','anonymous_demo_sessions','anonymous_scenario_runs')
                  AND privilege IN ('SELECT','INSERT','DELETE')) OR
                (obj.relname = 'anonymous_demo_sessions' AND privilege = 'UPDATE'));
              IF has_table_privilege(runtime_oid, obj.oid, privilege) IS DISTINCT FROM expected THEN
                RAISE EXCEPTION 'Unexpected effective runtime table privilege' USING ERRCODE = 'CG007';
              END IF;
              IF privilege IN ('SELECT','INSERT','UPDATE','REFERENCES') AND NOT expected THEN
                IF has_any_column_privilege(runtime_oid, obj.oid, privilege) THEN
                  RAISE EXCEPTION 'Unexpected effective runtime column privilege' USING ERRCODE = 'CG008';
                END IF;
              END IF;
            END LOOP;
            IF EXISTS (SELECT 1 FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) p
              WHERE a.attrelid = obj.oid AND p.grantee <> owner_oid) THEN
              RAISE EXCEPTION 'Unexpected column ACL' USING ERRCODE = 'CG009';
            END IF;
          END LOOP;

          -- The optimizer may evaluate WHERE predicates in any order. Restrict
          -- sequence-specific privilege functions using CASE, never call them on tables.
          IF EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
              WHERE CASE WHEN n.nspname = 'chronicle_gate' AND c.relkind = 'S'
                THEN has_sequence_privilege(runtime_oid, c.oid, 'SELECT,UPDATE,USAGE')
                ELSE false END) OR
             EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
              WHERE n.nspname = 'chronicle_gate' AND has_function_privilege(runtime_oid, p.oid, 'EXECUTE')) OR
             EXISTS (SELECT 1 FROM pg_namespace n CROSS JOIN LATERAL
              aclexplode(coalesce(n.nspacl, acldefault('n', n.nspowner))) a
              WHERE n.nspname = 'chronicle_gate' AND
                (a.grantee NOT IN (owner_oid, runtime_oid) OR (a.grantee = runtime_oid AND a.is_grantable))) THEN
            RAISE EXCEPTION 'Unexpected sequence, function or schema privilege' USING ERRCODE = 'CG010';
          END IF;
        END $cg$;
        """;
}
