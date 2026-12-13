using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using ShiftSoftware.ADP.Darlastic.Shared;

namespace ShiftSoftware.ADP.Darlastic.Engine;

/// <summary>
/// Darlastic V0 — the SQL registry that turns the spike's stateless clustering into STABLE golden
/// identities, plus the hash-guarded projection staging (the delta-out discipline).
///
/// Contract (Golden-ID stability):
///   - Golden IDs are append-only and never reused. A merge writes a redirect (old -> surviving),
///     never a delete; a split keeps the ID with the max-overlap fragment and mints for the rest.
///     Redirect rows are chain-compressed on write, so a single hop always lands on a live identity.
///   - Reconciliation is MAX-OVERLAP: each prior identity elects the current cluster holding most of
///     its members; each cluster inherits the strongest claimant that elected it (ties broken
///     deterministically), else mints. Minting order is deterministic (clusters sorted by their
///     smallest member key), so identical input state yields identical IDs.
///   - Projection is DELTA-ONLY: every would-be Cosmos artifact is canonically serialized and
///     content-hashed into ProjectionState; only hash changes mark Pending. Two consecutive runs on
///     unchanged sources must mark ZERO deltas of any kind (the D3 acceptance test).
///
/// Resilience (2026-07-18 adversarial review):
///   - Profiles are SOFT-removed (Removed flag), never deleted — a record that reappears after a
///     transient source glitch votes for (and reactivates) its old identity instead of minting.
///   - A source system with prior rows but ZERO current records is treated as ABSENT (skipped for
///     removal/deactivation/tombstoning), not as "every customer left" — a missing dealer file must
///     freeze that dealer's state, not destroy it.
///   - Empty input against a non-empty registry aborts; so does a removal/deactivation wave above
///     MassChangeThreshold, unless DARLASTIC_FORCE=1.
///   - Resolve runs are serialized via sp_getapplock — concurrent runs would corrupt the
///     read-compute-write cycle. The lock is Session-owned and released explicitly when the resolve
///     ends, or when a check right after taking it fails (a pooled connection would otherwise carry
///     the session, and the lock, back into the pool; an undisposed one would keep it for good).
///
/// Storage: SQL Server, schema [Darlastic], created idempotently on first run. Connection via the
/// DARLASTIC_SQL env var; defaults to localhost\SQLEXPRESS, database Darlastic (created if absent).
/// Key columns use a BIN2 collation to match the code's Ordinal string semantics. All writes are
/// set-based: bulk-copy into #temp tables, then MERGE/INSERT deltas only.
/// </summary>
public static partial class Registry
{
    private const string DefaultServer = @"Server=localhost\SQLEXPRESS;Integrated Security=true;TrustServerCertificate=true";
    // One registry per tenant. DARLASTIC_DB names the tenant's registry database (auto-created);
    // DARLASTIC_SQL still overrides the whole connection string for managed deployments.
    private static string DbName => Environment.GetEnvironmentVariable("DARLASTIC_DB") ?? "Darlastic";
    private const string KeyCollation = "Latin1_General_100_BIN2";
    private const double MassChangeThreshold = 0.05;   // removals+deactivations beyond this fraction of prior profiles abort
    private const string Tombstone = "TOMBSTONE";

    // Projected artifact families (ProjectionState.ArtifactType). One staging discipline, four shapes:
    //   golden   — key = goldenId; the GoldenCustomerModel doc (Customers/Customers)
    //   vinlinks — key = goldenId; the by-customer ownership-link doc (Customers/Customers, golden's partition)
    //   vinowner — key = VIN;      the by-VIN ownership-timeline doc (CompanyData/Vehicles)
    //   stamp    — key = "src|recId"; the GoldenCustomerID forward-link patch for the landing CustomerModel doc.
    //              ContentHash IS the golden id (readable ledger; the guard only needs equality). Never tombstoned:
    //              a soft-removed profile keeps its last assignment, so its landing doc keeps its last stamp —
    //              but the stamp FOLLOWS REDIRECTS: when that assignment's identity is merged away, the stamp
    //              re-stages onto the surviving id (the retired golden doc gets deleted; a frozen forward link
    //              to it would dangle on a 404 forever).
    internal const string ArtGolden = "golden";
    internal const string ArtVinLinks = "vinlinks";
    internal const string ArtVinOwner = "vinowner";
    internal const string ArtStamp = "stamp";
    //   events   — key = goldenId; the golden's timeline events (GoldenEventsPayload). Staged ONLY when
    //              the host passes event feeds to RunResolve; with none, the family is never read,
    //              staged or tombstoned. Served from this table (GoldenCustomer/{id}/events) — the
    //              Cosmos drain skips it (see Projector).
    internal const string ArtEvents = GoldenEventsPayload.ArtifactType;
    //   matchconfig — key = "effective"; ONE row: the match configuration the run scored with
    //              (MatchSettings.ToJson — every switch and list that moves a score, including the
    //              attested name parts the host computed). Recorded so a surface that re-scores a staged
    //              pair in another process (the hosted case browser) scores it the way the resolve did.
    //              Staged only once the configuration is not the engine's defaults (MatchSettings.
    //              WorthRecording), so a tenant on the defaults gains no row. Hash-guarded like every
    //              family: the same configuration re-stages nothing. Never drained (see Projector).
    internal const string ArtMatchConfig = MatchSettings.ArtifactType;

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("DARLASTIC_SQL")
        ?? $"{DefaultServer};Database={DbName}";

    private static bool Forced => Environment.GetEnvironmentVariable("DARLASTIC_FORCE") == "1";

    /// <summary>
    /// The host owns the schema (DARLASTIC_SCHEMA_MANAGED=1): its migrations create and version the
    /// [Darlastic] tables, and this engine must not also issue DDL. Two schema authorities against
    /// one database is how a deploy and a bootstrap silently disagree — the bootstrap's
    /// IF-OBJECT_ID-IS-NULL guards mean the disagreement shows up as a missing column mid-resolve,
    /// not as a failed migration. Deliberately NOT inferred from DARLASTIC_SQL: pointing at a
    /// managed server and wanting the dev bootstrap is a legitimate combination.
    /// </summary>
    private static bool HostManagedSchema => Environment.GetEnvironmentVariable("DARLASTIC_SCHEMA_MANAGED") == "1";

    /// <summary>Every table a resolve touches — the contract a host migration has to satisfy.
    /// Kept in sync with <c>ADP.Darlastic.Data</c>'s EF model, which is what hosts migrate from.</summary>
    private static readonly string[] RequiredTables =
    [
        "Identity", "IdentityRedirect", "SourceProfile", "ProjectionState",
        "AuditEntry", "StewardDecision", "StewardDecisionRecord", "StewardQueue", "StewardRecord",
        "ResolveRun", "TenantMarker",
        "IdentityEdge", "CaseCatalog", "CaseCategoryCount",
        "ReviewFlag", "LabelAudit", "IdentitySummary",
    ];

    // ------------------------------------------------------------------ bootstrap

    public static SqlConnection Open()
    {
        EnsureDatabase();
        var conn = new SqlConnection(ConnectionString);
        bool locked = false;
        try
        {
            conn.Open();
            AcquireResolveLock(conn);
            locked = true;
            EnsureSchema(conn);
            AssertTenant(conn, stampIfMissing: true);
            return conn;
        }
        catch
        {
            // A check after the lock failed (the schema check, the tenant assert, a command timeout). The caller
            // never receives this connection, so nothing else would end its session: release the lock and close
            // it, or every later resolve in this process reads "another resolve is running" until it exits.
            if (locked) ReleaseResolveLock(conn);
            conn.Dispose();
            throw;
        }
    }

    /// <summary>The tenant this process believes it is (DARLASTIC_TENANT; "default" when unset).</summary>
    private static string ExpectedTenant =>
        (Environment.GetEnvironmentVariable("DARLASTIC_TENANT") is { Length: > 0 } t ? t : "default").ToLowerInvariant();

    /// <summary>
    /// Cross-tenant guard (adversarial review 2026-07-19): the ONLY thing pairing a feed set with
    /// a registry is ambient environment variables, and a stale DARLASTIC_SQL/DARLASTIC_DB would
    /// let a resolve run one tenant's feeds against ANOTHER tenant's registry — every outage guard
    /// is structurally neutralized (disjoint source sets mean every victim source reads as ABSENT
    /// and frozen), the steward queue is destructively replaced, and ProjectionState is poisoned
    /// with the foreign corpus. The registry therefore carries its tenant name in a marker row,
    /// stamped on first resolve and asserted on every open/read thereafter.
    /// </summary>
    private static void AssertTenant(SqlConnection conn, bool stampIfMissing)
    {
        if (stampIfMissing && !HostManagedSchema)
            Exec(conn, "IF OBJECT_ID('Darlastic.TenantMarker') IS NULL CREATE TABLE Darlastic.TenantMarker (Tenant NVARCHAR(64) NOT NULL)");
        else if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.TenantMarker') IS NULL THEN 0 ELSE 1 END")) == 0)
            return;   // pre-marker registry read by a display surface — tolerate; the next resolve stamps it
        var current = Scalar(conn, "SELECT TOP 1 Tenant FROM Darlastic.TenantMarker") as string;
        if (current is null)
        {
            if (!stampIfMissing) return;
            using var cmd = new SqlCommand("INSERT INTO Darlastic.TenantMarker (Tenant) VALUES (@t)", conn);
            cmd.Parameters.AddWithValue("@t", ExpectedTenant);
            cmd.ExecuteNonQuery();
        }
        else if (!string.Equals(current, ExpectedTenant, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"This registry belongs to tenant '{current}' but the process is tenant '{ExpectedTenant}' — " +
                "DARLASTIC_TENANT / DARLASTIC_SQL / DARLASTIC_DB point at mismatched tenants. Refusing to touch it.");
    }

    /// <summary>Tenant assert for connections the Projector (or other surfaces) open directly —
    /// read-only against the marker, never stamps.</summary>
    public static void AssertTenantReadOnly(SqlConnection conn) => AssertTenant(conn, stampIfMissing: false);

    /// <summary>The registry database this process resolves to (display / reset surfaces).</summary>
    public static string DatabaseName => DbName;

    /// <summary>
    /// Dev-only re-mint: DROP this tenant's entire registry database, so the next resolve starts from
    /// nothing (fresh golden IDs, empty ProjectionState, empty steward queue). Four guards, because the
    /// name of the database to drop comes from ambient environment:
    ///   1. refuses when DARLASTIC_SCHEMA_MANAGED is set — a host's migrations own that schema;
    ///   2. refuses when DARLASTIC_SQL is set — a managed/hosted registry is never ours to drop;
    ///   3. asserts the tenant marker FIRST, so a stale DARLASTIC_DB cannot drop another tenant's registry;
    ///   4. refuses any database containing non-Darlastic tables — guards 1–3 trust configuration,
    ///      this one inspects the database itself, so a host database survives even a fully stale env.
    /// Returns the dropped database name, or null when it did not exist.
    /// </summary>
    public static string? DropDatabase()
    {
        if (HostManagedSchema)
            throw new InvalidOperationException(
                "Refusing to drop: DARLASTIC_SCHEMA_MANAGED=1, so the schema belongs to the host's migrations. Dropping it would leave the host's migration history claiming tables that no longer exist.");

        if (Environment.GetEnvironmentVariable("DARLASTIC_SQL") is not null)
            throw new InvalidOperationException(
                "Refusing to drop: DARLASTIC_SQL is set, so the registry is an externally-managed database. Drop it yourself if that is really the intent.");

        using (var probe = new SqlConnection(ConnectionString))
        {
            try
            {
                probe.Open();
                AssertTenant(probe, stampIfMissing: false);   // throws on a cross-tenant mismatch
                // Structural guard, deliberately independent of configuration: every flag above
                // reflects what the environment CLAIMS this database is, but a spike-owned registry
                // is recognizable by what it CONTAINS — Darlastic tables and nothing else. Any table
                // outside the schema means this is some application's own database (a host that
                // mounted the registry), and no combination of stale env vars may drop that.
                var foreign = Scalar(probe,
                    "SELECT TOP 1 SCHEMA_NAME(schema_id) + '.' + name FROM sys.tables WHERE SCHEMA_NAME(schema_id) <> 'Darlastic'") as string;
                if (foreign is not null)
                    throw new InvalidOperationException(
                        $"Refusing to drop {DbName}: it contains non-Darlastic objects (e.g. {foreign}) — this is an application's database that the registry is mounted IN, not a registry database.");
            }
            catch (SqlException) { return null; }             // database absent — nothing to drop
        }
        SqlConnection.ClearAllPools();                        // pooled connections would block the drop

        using var master = new SqlConnection($"{DefaultServer};Database=master");
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText = $"""
            IF DB_ID('{DbName}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{DbName}];
            END
            """;
        cmd.ExecuteNonQuery();
        return DbName;
    }

    private static void EnsureDatabase()
    {
        if (HostManagedSchema) return;                                              // host owns the database too
        if (Environment.GetEnvironmentVariable("DARLASTIC_SQL") is not null) return; // custom string: DB assumed managed
        using var master = new SqlConnection($"{DefaultServer};Database=master");
        master.Open();
        using var cmd = master.CreateCommand();
        cmd.CommandText = $"IF DB_ID('{DbName}') IS NULL CREATE DATABASE [{DbName}]";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Session-scoped exclusive lock: two concurrent resolves would each read a stale
    /// snapshot and MERGE it over the other's fresher writes. Fail fast instead.</summary>
    private static void AcquireResolveLock(SqlConnection conn)
    {
        using var cmd = new SqlCommand("sp_getapplock", conn) { CommandType = System.Data.CommandType.StoredProcedure };
        cmd.Parameters.AddWithValue("@Resource", "Darlastic.Resolve");
        cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
        cmd.Parameters.AddWithValue("@LockOwner", "Session");
        cmd.Parameters.AddWithValue("@LockTimeout", 0);
        var ret = cmd.Parameters.Add("@rv", System.Data.SqlDbType.Int);
        ret.Direction = System.Data.ParameterDirection.ReturnValue;
        cmd.ExecuteNonQuery();
        if ((int)ret.Value! < 0)
            throw new InvalidOperationException("Another Darlastic resolve is already running (sp_getapplock 'Darlastic.Resolve' denied).");
    }

    /// <summary>
    /// Release <see cref="AcquireResolveLock"/>'s lock (best effort, never throws). Closing an unpooled connection
    /// ends the session and the lock with it, but a POOLED connection goes back to the pool with its session alive,
    /// and a Session-owned lock would outlive the resolve there. A connection that cannot run the release (broken,
    /// a reader still open, a transaction pending) is disposed right after by the caller.
    /// </summary>
    private static void ReleaseResolveLock(SqlConnection conn)
    {
        if (conn.State != System.Data.ConnectionState.Open) return;
        try
        {
            using var cmd = new SqlCommand("sp_releaseapplock", conn) { CommandType = System.Data.CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@Resource", "Darlastic.Resolve");
            cmd.Parameters.AddWithValue("@LockOwner", "Session");
            cmd.ExecuteNonQuery();
        }
        catch (SqlException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>The resolve lock for the life of one resolve: declared right after its connection, so it is
    /// released before the connection is disposed (and after every transaction declared later is rolled back or
    /// committed).</summary>
    private sealed class HeldResolveLock(SqlConnection conn) : IDisposable
    {
        public void Dispose() => ReleaseResolveLock(conn);
    }

    private static void EnsureSchema(SqlConnection conn)
    {
        if (HostManagedSchema) { VerifySchema(conn); return; }
        Exec(conn, "IF SCHEMA_ID('Darlastic') IS NULL EXEC('CREATE SCHEMA Darlastic')");
        Exec(conn, """
            IF OBJECT_ID('Darlastic.Identity') IS NULL
            CREATE TABLE Darlastic.[Identity] (
                IdentityID      BIGINT       NOT NULL PRIMARY KEY,
                Status          TINYINT      NOT NULL,   -- 1 active, 2 redirected, 3 inactive (no members)
                CreatedRunID    INT          NOT NULL,
                LastChangedRunID INT         NOT NULL)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.IdentityRedirect') IS NULL
            CREATE TABLE Darlastic.IdentityRedirect (
                OldIdentityID   BIGINT NOT NULL PRIMARY KEY,
                NewIdentityID   BIGINT NOT NULL,
                RunID           INT    NOT NULL)
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.SourceProfile') IS NULL
            BEGIN
            CREATE TABLE Darlastic.SourceProfile (
                SourceSystem    NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordId  NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                IdentityID      BIGINT        NOT NULL,
                ContentHash     VARCHAR(64)   NOT NULL,
                Removed         BIT           NOT NULL,
                RemovedRunID    INT           NULL,
                FirstRunID      INT           NOT NULL,
                LastChangedRunID INT          NOT NULL,
                CONSTRAINT PK_SourceProfile PRIMARY KEY (SourceSystem, SourceRecordId));
            CREATE INDEX IX_SourceProfile_Identity ON Darlastic.SourceProfile(IdentityID);
            END
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.ProjectionState') IS NULL
            CREATE TABLE Darlastic.ProjectionState (
                ArtifactType    VARCHAR(32)   NOT NULL,
                ArtifactKey     NVARCHAR(140) COLLATE {KeyCollation} NOT NULL,   -- fits "src|recId" stamp keys (64+1+64)
                ContentHash     VARCHAR(64)   NOT NULL,   -- 'TOMBSTONE' when the artifact must be deleted downstream
                Pending         BIT           NOT NULL,
                UpdatedRunID    INT           NOT NULL,
                ProjectedRunID  INT           NULL,
                Payload         NVARCHAR(MAX) NULL,       -- the canonical artifact body; the drain is a dumb pump
                CONSTRAINT PK_ProjectionState PRIMARY KEY (ArtifactType, ArtifactKey))
            """);
        Exec(conn, "IF COL_LENGTH('Darlastic.ProjectionState', 'Payload') IS NULL ALTER TABLE Darlastic.ProjectionState ADD Payload NVARCHAR(MAX) NULL");
        // Widen ArtifactKey on databases created before the stamp family existed (COL_LENGTH is bytes: NVARCHAR(64) = 128).
        Exec(conn, $"""
            IF COL_LENGTH('Darlastic.ProjectionState', 'ArtifactKey') = 128
            BEGIN
                ALTER TABLE Darlastic.ProjectionState DROP CONSTRAINT PK_ProjectionState;
                ALTER TABLE Darlastic.ProjectionState ALTER COLUMN ArtifactKey NVARCHAR(140) COLLATE {KeyCollation} NOT NULL;
                ALTER TABLE Darlastic.ProjectionState ADD CONSTRAINT PK_ProjectionState PRIMARY KEY (ArtifactType, ArtifactKey);
            END
            """);
        Exec(conn, StewardDdl);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.StewardQueue') IS NULL
            CREATE TABLE Darlastic.StewardQueue (
                PairKey         NVARCHAR(300) COLLATE {KeyCollation} NOT NULL PRIMARY KEY,  -- "src:id~src:id", canonical order — matches the case browser's audit keys
                RunID           INT  NOT NULL,
                Score           REAL NOT NULL,
                SourceSystemA   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdA NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceSystemB   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdB NVARCHAR(64) COLLATE {KeyCollation} NOT NULL)
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.StewardRecord') IS NULL
            CREATE TABLE Darlastic.StewardRecord (
                SourceSystem    NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordId  NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                RunID           INT NOT NULL,
                Payload         NVARCHAR(MAX) NOT NULL,   -- the normalized RealRecord, JSON
                CONSTRAINT PK_StewardRecord PRIMARY KEY (SourceSystem, SourceRecordId))
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.ResolveRun') IS NULL
            CREATE TABLE Darlastic.ResolveRun (
                RunID           INT IDENTITY(1,1) PRIMARY KEY,
                StartedUtc      DATETIME2 NOT NULL,
                FinishedUtc     DATETIME2 NULL,
                Records         INT NULL, Identities INT NULL,
                Minted          INT NULL, Inherited  INT NULL, Redirected INT NULL, Deactivated INT NULL, Reactivated INT NULL,
                ProfilesNew     INT NULL, ProfilesReassigned INT NULL, ProfilesRehashed INT NULL, ProfilesRemoved INT NULL,
                ArtifactsPending INT NULL,
                AutoMergeEdges  INT NULL,
                Notes           NVARCHAR(400) NULL)
            """);
        // Pre-existing registries get the column added rather than recreated — the run history is
        // real data and this table is the one place it lives.
        Exec(conn, """
            IF COL_LENGTH('Darlastic.ResolveRun', 'AutoMergeEdges') IS NULL
            ALTER TABLE Darlastic.ResolveRun ADD AutoMergeEdges INT NULL
            """);

        // ---- case evidence (2026-07-29) -------------------------------------------------
        // Collected by the resolve's own pair walk — the only pass that sees the whole corpus.
        // All three are derived state, kept equal to each run like StewardQueue (Registry.DerivedTables.cs).
        //
        // Index guards below test sys.indexes, NOT OBJECT_ID(name, 'I') — an index is not a
        // schema-scoped object, so OBJECT_ID never finds one and the guard reads "absent" forever.
        // That mistake creates the index on the first run and throws 1913 on the second, which is
        // the worst possible shape: a bootstrap that looks correct until the second resolve.
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.IdentityEdge') IS NULL
            CREATE TABLE Darlastic.IdentityEdge (
                EdgeID          BIGINT IDENTITY(1,1) PRIMARY KEY,
                RunID           INT NOT NULL,
                IdentityID      BIGINT NOT NULL,
                SourceSystemA   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdA NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceSystemB   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdB NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                Score           REAL NOT NULL,
                Flags           BIGINT NOT NULL)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.IdentityEdge') IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sys.indexes
                            WHERE name = 'IX_IdentityEdge_Identity' AND object_id = OBJECT_ID('Darlastic.IdentityEdge'))
            CREATE INDEX IX_IdentityEdge_Identity ON Darlastic.IdentityEdge (IdentityID)
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.CaseCatalog') IS NULL
            CREATE TABLE Darlastic.CaseCatalog (
                PairKey         NVARCHAR(300) COLLATE {KeyCollation} NOT NULL,
                RunID           INT NOT NULL,
                Score           REAL NOT NULL,
                Categories      BIGINT NOT NULL,
                Flags           BIGINT NOT NULL,
                SourceSystemA   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdA NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceSystemB   NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                SourceRecordIdB NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                CONSTRAINT PK_CaseCatalog PRIMARY KEY (PairKey))
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.CaseCatalog') IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sys.indexes
                            WHERE name = 'IX_CaseCatalog_Score' AND object_id = OBJECT_ID('Darlastic.CaseCatalog'))
            CREATE INDEX IX_CaseCatalog_Score ON Darlastic.CaseCatalog (Score DESC)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.IdentitySummary') IS NULL
            CREATE TABLE Darlastic.IdentitySummary (
                IdentityID      BIGINT NOT NULL PRIMARY KEY,
                RunID           INT NOT NULL,
                MemberCount     INT NOT NULL,
                SourceCount     INT NOT NULL,
                GoldenName      NVARCHAR(400) NULL,
                Categories      BIGINT NOT NULL)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.IdentitySummary') IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sys.indexes
                            WHERE name = 'IX_IdentitySummary_MemberCount' AND object_id = OBJECT_ID('Darlastic.IdentitySummary'))
            CREATE INDEX IX_IdentitySummary_MemberCount ON Darlastic.IdentitySummary (MemberCount DESC)
            """);

        // Human-decision state — the two artifacts that were files on one laptop. Unlike everything
        // else in this section they are NOT derived and NEVER rewritten by a resolve: they are the
        // corpus-growth ledger and the review queue, and losing them loses human work.
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.ReviewFlag') IS NULL
            CREATE TABLE Darlastic.ReviewFlag (
                FlagID          BIGINT IDENTITY(1,1) PRIMARY KEY,
                Target          NVARCHAR(300) COLLATE {KeyCollation} NOT NULL,
                Topic           NVARCHAR(64) NOT NULL,
                Comment         NVARCHAR(MAX) NOT NULL,
                Author          NVARCHAR(128) NOT NULL,
                CreatedUtc      DATETIME2 NOT NULL,
                UpdatedUtc      DATETIME2 NULL,
                Snapshot        NVARCHAR(MAX) NOT NULL,
                Response        NVARCHAR(MAX) NULL,
                ResponseBy      NVARCHAR(128) NULL,
                ResponseUtc     DATETIME2 NULL)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.ReviewFlag') IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sys.indexes
                            WHERE name = 'UX_ReviewFlag_Target' AND object_id = OBJECT_ID('Darlastic.ReviewFlag'))
            CREATE UNIQUE INDEX UX_ReviewFlag_Target ON Darlastic.ReviewFlag (Target)
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.LabelAudit') IS NULL
            CREATE TABLE Darlastic.LabelAudit (
                AuditID         BIGINT IDENTITY(1,1) PRIMARY KEY,
                PairKey         NVARCHAR(300) COLLATE {KeyCollation} NOT NULL,
                OldLabel        NVARCHAR(16) NULL,
                NewLabel        NVARCHAR(16) NULL,   -- empty/NULL = pending an expert call
                AuditedBy       NVARCHAR(128) NOT NULL,
                AuditedUtc      DATETIME2 NOT NULL,
                PanelVotes      NVARCHAR(32) NULL,
                Rationale       NVARCHAR(MAX) NULL,
                Status          NVARCHAR(16) NOT NULL)
            """);
        Exec(conn, """
            IF OBJECT_ID('Darlastic.LabelAudit') IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM sys.indexes
                            WHERE name = 'IX_LabelAudit_PairKey' AND object_id = OBJECT_ID('Darlastic.LabelAudit'))
            CREATE INDEX IX_LabelAudit_PairKey ON Darlastic.LabelAudit (PairKey)
            """);
        Exec(conn, $"""
            IF OBJECT_ID('Darlastic.CaseCategoryCount') IS NULL
            CREATE TABLE Darlastic.CaseCategoryCount (
                Category        NVARCHAR(32) COLLATE {KeyCollation} NOT NULL,
                RunID           INT NOT NULL,
                Total           BIGINT NOT NULL,   -- exact, corpus-wide; never sampled
                Sampled         INT NOT NULL,      -- how many of them CaseCatalog holds
                CONSTRAINT PK_CaseCategoryCount PRIMARY KEY (Category))
            """);
    }

    /// <summary>
    /// Host-managed counterpart to <see cref="EnsureSchema"/>: assert the migration actually ran
    /// rather than create anything. Checked up front, as one message naming every missing table —
    /// the alternative is discovering an unapplied migration as "Invalid object name
    /// 'Darlastic.StewardQueue'" thrown from inside a transaction two minutes into a resolve.
    /// </summary>
    private static void VerifySchema(SqlConnection conn)
    {
        var missing = RequiredTables
            .Where(t => Convert.ToInt32(Scalar(conn, $"SELECT CASE WHEN OBJECT_ID('Darlastic.{t}') IS NULL THEN 0 ELSE 1 END")) == 0)
            .ToArray();

        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"DARLASTIC_SCHEMA_MANAGED=1 says the host owns the [Darlastic] schema, but {missing.Length} " +
                $"table(s) are missing: {string.Join(", ", missing)}. Apply the host's migrations before resolving " +
                "(or unset DARLASTIC_SCHEMA_MANAGED to let the engine bootstrap its own schema for local dev).");

        var missingColumns = RequiredColumns
            .Where(c => Scalar(conn, $"SELECT COL_LENGTH('Darlastic.{c.Table}', '{c.Column}')") is null or DBNull)
            .Select(c => $"{c.Table}.{c.Column}")
            .ToArray();
        if (missingColumns.Length > 0)
            throw new InvalidOperationException(
                $"DARLASTIC_SCHEMA_MANAGED=1 says the host owns the [Darlastic] schema, but {missingColumns.Length} " +
                $"column(s) are missing: {string.Join(", ", missingColumns)}. Apply the host's migrations before resolving.");
    }

    /// <summary>Columns added to existing tables after they first shipped. A host whose migrations predate them would
    /// otherwise fail in the middle of a resolve.</summary>
    private static readonly (string Table, string Column)[] RequiredColumns =
    [
        ("StewardDecision", "BatchID"), ("StewardDecision", "Person"), ("StewardDecision", "Origin"), ("StewardDecision", "GroupHash"),
    ];

    /// <summary>The <c>AuditEntry.Action</c> of the row a resolve writes about the steward decisions it read.</summary>
    public const string ResolveDecisionsAction = "resolve-decisions";

    /// <summary>Steward-surface tables (Phase 5). AuditEntry records EVERY steward action
    /// (verdicts, flags, future splits/overrides) — immutable, append-only. StewardDecision holds
    /// the engine-honored constraints; <see cref="RecordStewardVerdict"/> writes them and every
    /// resolve replays the Active rows via <see cref="LoadStewardConstraints"/>.
    ///
    /// <para>For a pair verdict (Kind 'merge' / 'separate') the authoritative key is <c>Value</c> —
    /// the canonical <see cref="Merge.PairKey(RealRecord, RealRecord)"/> — with side A copied into
    /// SourceSystem/SourceRecordId for record-scoped queries. IdentityID/AttrType stay NULL; those
    /// carry the sticky attribute overrides of a later steward slice, which is why this table is a
    /// discriminated union on Kind rather than a pair table.</para></summary>
    private const string StewardDdl = $"""
        IF OBJECT_ID('Darlastic.AuditEntry') IS NULL
        CREATE TABLE Darlastic.AuditEntry (
            AuditID     BIGINT IDENTITY(1,1) PRIMARY KEY,
            AtUtc       DATETIME2 NOT NULL,
            Actor       NVARCHAR(128) NOT NULL,
            Action      VARCHAR(32)  NOT NULL,
            TargetKey   NVARCHAR(256) NOT NULL,
            Payload     NVARCHAR(MAX) NULL);
        IF OBJECT_ID('Darlastic.StewardDecision') IS NULL
        CREATE TABLE Darlastic.StewardDecision (
            DecisionID  BIGINT IDENTITY(1,1) PRIMARY KEY,
            AtUtc       DATETIME2 NOT NULL,
            Actor       NVARCHAR(128) NOT NULL,
            Kind        VARCHAR(16) NOT NULL,
            IdentityID  BIGINT NULL,
            SourceSystem NVARCHAR(64) COLLATE {KeyCollation} NULL,
            SourceRecordId NVARCHAR(64) COLLATE {KeyCollation} NULL,
            AttrType    NVARCHAR(64) NULL,
            Value       NVARCHAR(1024) NULL,
            Active      BIT NOT NULL,
            Payload     NVARCHAR(MAX) NULL,
            BatchID     BIGINT NULL,
            Person      SMALLINT NULL,
            Origin      VARCHAR(32) NULL,
            GroupHash   VARCHAR(64) NULL);
        IF COL_LENGTH('Darlastic.StewardDecision', 'BatchID') IS NULL
        ALTER TABLE Darlastic.StewardDecision ADD BatchID BIGINT NULL, Person SMALLINT NULL, Origin VARCHAR(32) NULL, GroupHash VARCHAR(64) NULL;
        IF OBJECT_ID('Darlastic.StewardDecisionRecord') IS NULL
        CREATE TABLE Darlastic.StewardDecisionRecord (
            BatchID     BIGINT NOT NULL,
            Person      SMALLINT NOT NULL,
            SourceSystem NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
            SourceRecordId NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
            IdentityIDBefore BIGINT NULL,
            CONSTRAINT PK_StewardDecisionRecord PRIMARY KEY (BatchID, SourceSystem, SourceRecordId));
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StewardDecisionRecord_SourceSystem_SourceRecordId')
        CREATE INDEX IX_StewardDecisionRecord_SourceSystem_SourceRecordId ON Darlastic.StewardDecisionRecord (SourceSystem, SourceRecordId);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StewardDecisionRecord_IdentityIDBefore')
        CREATE INDEX IX_StewardDecisionRecord_IdentityIDBefore ON Darlastic.StewardDecisionRecord (IdentityIDBefore);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StewardDecision_BatchID')
        CREATE INDEX IX_StewardDecision_BatchID ON Darlastic.StewardDecision (BatchID) WHERE BatchID IS NOT NULL;
        """;

    // ------------------------------------------------------------------ read-only surface (case browser / API)

    public sealed class Snapshot
    {
        public required Dictionary<(string Src, string RecId), long> ProfileToIdentity { get; init; }   // redirect-chased: always live IDs
        public required Dictionary<long, byte> IdentityStatus { get; init; }
        public int ActiveIdentities { get; init; }
        public int LastRunId { get; init; }
    }

    /// <summary>Corpus-wide category totals as of the last resolve, plus how many of each the
    /// catalog holds. Keyed by <c>CaseCat</c> member name.</summary>
    public sealed record CategoryTotal(long Total, int Sampled);

    /// <summary>
    /// Read the staged category counts. These are the ONLY trustworthy category numbers: a surface
    /// that counts its own loaded cases is describing its sample, not the corpus. Returns an empty
    /// dictionary on a registry that predates the table, so callers can fall back and say so.
    /// </summary>
    public static Dictionary<string, CategoryTotal> LoadCategoryTotals()
    {
        var result = new Dictionary<string, CategoryTotal>(StringComparer.Ordinal);
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        AssertTenant(conn, stampIfMissing: false);
        if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.CaseCategoryCount') IS NULL THEN 0 ELSE 1 END")) == 0)
            return result;
        using var cmd = new SqlCommand("SELECT Category, Total, Sampled FROM Darlastic.CaseCategoryCount", conn);
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = new CategoryTotal(r.GetInt64(1), r.GetInt32(2));
        return result;
    }

    /// <summary>
    /// Read-only registry snapshot for display surfaces. Deliberately does NOT take the resolve
    /// applock and does NOT create the database/schema — if the registry isn't there, callers
    /// degrade to memory-only mode. Assignments are redirect-chased, so every returned ID is live.
    /// </summary>
    public static Snapshot LoadSnapshot()
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        AssertTenant(conn, stampIfMissing: false);   // mismatch throws -> caller degrades to memory-only with the message shown
        var redirect = new Dictionary<long, long>();
        using (var cmd = new SqlCommand("SELECT OldIdentityID, NewIdentityID FROM Darlastic.IdentityRedirect", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) redirect[r.GetInt64(0)] = r.GetInt64(1);
        long Chase(long id) { int hops = 0; while (redirect.TryGetValue(id, out var nxt)) { id = nxt; if (++hops > 64) break; } return id; }

        var status = new Dictionary<long, byte>();
        using (var cmd = new SqlCommand("SELECT IdentityID, Status FROM Darlastic.[Identity]", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) status[r.GetInt64(0)] = r.GetByte(1);

        var map = new Dictionary<(string, string), long>();
        using (var cmd = new SqlCommand("SELECT SourceSystem, SourceRecordId, IdentityID FROM Darlastic.SourceProfile WHERE Removed = 0", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) map[(r.GetString(0), r.GetString(1))] = Chase(r.GetInt64(2));

        int lastRun = Convert.ToInt32(Scalar(conn, "SELECT ISNULL(MAX(RunID), 0) FROM Darlastic.ResolveRun WHERE FinishedUtc IS NOT NULL"));
        return new Snapshot
        {
            ProfileToIdentity = map,
            IdentityStatus = status,
            ActiveIdentities = status.Count(kv => kv.Value == 1),
            LastRunId = lastRun,
        };
    }

    /// <summary>Append one immutable audit row (steward verdict / flag / unflag / …). Ensures the
    /// steward tables exist so audit capture works even before the first resolve on this database —
    /// except under a host-managed schema, where issuing DDL here would pre-create tables in the
    /// engine's shape and make the host's own migration fail on "object already exists"; there the
    /// tables must come from the migration, and their absence is an error worth surfacing.</summary>
    public static void AppendAudit(string actor, string action, string targetKey, string? payloadJson)
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        if (!HostManagedSchema)
        {
            Exec(conn, "IF SCHEMA_ID('Darlastic') IS NULL EXEC('CREATE SCHEMA Darlastic')");
            Exec(conn, StewardDdl);
        }
        else if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.AuditEntry') IS NULL THEN 0 ELSE 1 END")) == 0)
            throw new InvalidOperationException(
                "DARLASTIC_SCHEMA_MANAGED=1 but Darlastic.AuditEntry does not exist — apply the host's migrations before steward actions.");
        using var cmd = new SqlCommand(
            "INSERT INTO Darlastic.AuditEntry (AtUtc, Actor, Action, TargetKey, Payload) VALUES (SYSUTCDATETIME(), @a, @ac, @t, @p)", conn);
        cmd.Parameters.AddWithValue("@a", actor);
        cmd.Parameters.AddWithValue("@ac", action);
        cmd.Parameters.AddWithValue("@t", targetKey);
        cmd.Parameters.AddWithValue("@p", (object?)payloadJson ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Load the Active steward constraints for a resolve to replay. Returns
    /// <see cref="StewardConstraints.None"/> when the table doesn't exist yet, so a registry that
    /// predates the steward tables still resolves — the constraint set is additive evidence, and a
    /// missing table means "no verdicts", not "broken registry".
    /// </summary>
    public static StewardConstraints LoadStewardConstraints()
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.StewardDecision') IS NULL THEN 0 ELSE 1 END")) == 0)
            return StewardConstraints.None;

        // Everything this run applies is read up to one decision id, so a decision saved while the resolve runs waits
        // for the next one as a whole (its people and its values together).
        long upTo = Convert.ToInt64(Scalar(conn, "SELECT ISNULL(MAX(DecisionID), 0) FROM Darlastic.StewardDecision"));
        var c = new StewardConstraints { LoadedUpTo = upTo };
        using (var cmd = new SqlCommand(
            "SELECT Kind, Value FROM Darlastic.StewardDecision WHERE Active = 1 AND Kind IN ('merge','separate') AND Value IS NOT NULL " +
            "AND DecisionID <= @upTo", conn))
        {
            cmd.Parameters.AddWithValue("@upTo", upTo);
            using var r = cmd.ExecuteReader();
            while (r.Read()) c.Add(r.GetString(0), r.GetString(1));
        }

        // Decisions about people: their records are kept with the batch. A registry whose schema predates the
        // batch column has none.
        if (Scalar(conn, "SELECT COL_LENGTH('Darlastic.StewardDecision', 'BatchID')") is null or DBNull
            || Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.StewardDecisionRecord') IS NULL THEN 0 ELSE 1 END")) == 0)
            return c;

        var rows = new List<(long Id, string Kind, long Batch, short? Person)>();
        using (var cmd = new SqlCommand(
            "SELECT DecisionID, Kind, BatchID, Person FROM Darlastic.StewardDecision " +
            "WHERE Active = 1 AND Kind IN ('same-set','separate-set') AND BatchID IS NOT NULL AND DecisionID <= @upTo ORDER BY DecisionID", conn))
        {
            cmd.Parameters.AddWithValue("@upTo", upTo);
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt16(3)));
        }
        if (rows.Count == 0) return c;

        var records = LoadBatchRecords(conn, "Kind IN ('same-set','separate-set')");
        foreach (var (id, kind, batch, person) in rows)
        {
            if (!records.TryGetValue(batch, out var persons)) { c.AddSet(id, batch, kind, []); continue; }
            if (kind == StewardVerdict.SameSet)
                c.AddSet(id, batch, kind, person is { } p && persons.TryGetValue(p, out var set) ? [set] : []);
            else
                c.AddSet(id, batch, kind, [.. persons.OrderBy(x => x.Key).Select(x => x.Value)]);
        }
        return c;
    }

    /// <summary>The records of the batches that have an Active decision row matching <paramref name="kindFilter"/>,
    /// by batch and person.</summary>
    private static Dictionary<long, Dictionary<short, List<(string System, string Id)>>> LoadBatchRecords(SqlConnection conn, string kindFilter)
    {
        var result = new Dictionary<long, Dictionary<short, List<(string, string)>>>();
        using var cmd = new SqlCommand(
            "SELECT r.BatchID, r.Person, r.SourceSystem, r.SourceRecordId FROM Darlastic.StewardDecisionRecord r " +
            "WHERE r.BatchID IN (SELECT BatchID FROM Darlastic.StewardDecision WHERE Active = 1 AND BatchID IS NOT NULL AND " + kindFilter + ")", conn);
        cmd.CommandTimeout = 300;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long batch = r.GetInt64(0);
            short person = r.GetInt16(1);
            var persons = result.TryGetValue(batch, out var ps) ? ps : result[batch] = [];
            (persons.TryGetValue(person, out var list) ? list : persons[person] = []).Add((r.GetString(2), r.GetString(3)));
        }
        return result;
    }

    /// <summary>
    /// Load the Active sticky attribute overrides (<see cref="StewardVerdict.Override"/>) for a resolve to
    /// apply. <see cref="StewardOverrides.None"/> when the table doesn't exist yet.
    /// </summary>
    public static StewardOverrides LoadStewardOverrides() => LoadStewardOverrides(null, null);

    /// <summary>
    /// <see cref="LoadStewardOverrides()"/> for one resolve: only decisions up to <paramref name="upTo"/> (the decisions
    /// its clustering read), and no values of the steward actions in <paramref name="skipBatches"/> (their decision about
    /// people was not applied, so their values would land on the wrong customer).
    /// </summary>
    public static StewardOverrides LoadStewardOverrides(long? upTo, IReadOnlySet<long>? skipBatches)
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.StewardDecision') IS NULL THEN 0 ELSE 1 END")) == 0)
            return StewardOverrides.None;

        var o = new StewardOverrides();
        using (var cmd = new SqlCommand(
            "SELECT SourceSystem, SourceRecordId, AttrType, Value, AtUtc, DecisionID FROM Darlastic.StewardDecision " +
            "WHERE Active = 1 AND Kind = 'override' AND SourceSystem IS NOT NULL AND SourceRecordId IS NOT NULL " +
            "AND AttrType IS NOT NULL AND Value IS NOT NULL AND DecisionID <= @upTo", conn))
        {
            cmd.Parameters.AddWithValue("@upTo", upTo ?? long.MaxValue);
            using var r = cmd.ExecuteReader();
            while (r.Read()) o.Add(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetDateTime(4), r.GetInt64(5));
        }

        // Values a steward set on a person of a group decision: they go to the customer that holds most of that
        // person's records.
        if (Scalar(conn, "SELECT COL_LENGTH('Darlastic.StewardDecision', 'BatchID')") is null or DBNull
            || Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.StewardDecisionRecord') IS NULL THEN 0 ELSE 1 END")) == 0)
            return o;
        var rows = new List<(long Batch, short Person, string Attr, string Value, DateTime At, long Id)>();
        using (var cmd = new SqlCommand(
            "SELECT BatchID, Person, AttrType, Value, AtUtc, DecisionID FROM Darlastic.StewardDecision " +
            "WHERE Active = 1 AND Kind = 'override' AND SourceSystem IS NULL AND BatchID IS NOT NULL AND Person IS NOT NULL " +
            "AND AttrType IS NOT NULL AND Value IS NOT NULL AND DecisionID <= @upTo", conn))
        {
            cmd.Parameters.AddWithValue("@upTo", upTo ?? long.MaxValue);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (skipBatches is null || !skipBatches.Contains(r.GetInt64(0)))
                    rows.Add((r.GetInt64(0), r.GetInt16(1), r.GetString(2), r.GetString(3), r.GetDateTime(4), r.GetInt64(5)));
        }
        if (rows.Count == 0) return o;

        var records = LoadBatchRecords(conn, "Kind = 'override' AND SourceSystem IS NULL");
        foreach (var (batch, person, attr, value, at, id) in rows)
            if (records.TryGetValue(batch, out var persons) && persons.TryGetValue(person, out var set))
                o.AddForPerson(set, attr, value, at, id);
        return o;
    }

    /// <summary>
    /// Record one steward verdict on a queued pair: the immutable <c>AuditEntry</c> always, plus an
    /// Active <c>StewardDecision</c> when the verdict constrains the engine
    /// (<see cref="StewardVerdict.IsConstraint"/>).
    ///
    /// <para>Both writes share one transaction, because the pair (audit, constraint) is the record
    /// of a human decision: an audit row without its constraint says a steward decided something
    /// the engine will ignore, and a constraint without its audit row is an unattributed change to
    /// identity resolution. Neither half is worth keeping alone.</para>
    ///
    /// <para>A new verdict SUPERSEDES the pair's prior decisions (Active → 0) rather than stacking,
    /// so <see cref="LoadStewardConstraints"/> can read Active rows without tie-breaking on
    /// timestamps. The superseded rows stay for history.</para>
    /// </summary>
    /// <returns>The number of prior decisions this verdict superseded.</returns>
    public static int RecordStewardVerdict(string actor, string verdict, string pairKey, float score, string? note)
    {
        if (!StewardVerdict.IsKnown(verdict))
            throw new ArgumentException($"Unknown steward verdict '{verdict}'.", nameof(verdict));
        if (string.IsNullOrWhiteSpace(pairKey))
            throw new ArgumentException("A steward verdict needs the canonical pair key.", nameof(pairKey));

        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        if (!HostManagedSchema)
        {
            Exec(conn, "IF SCHEMA_ID('Darlastic') IS NULL EXEC('CREATE SCHEMA Darlastic')");
            Exec(conn, StewardDdl);
        }
        else if (Convert.ToInt32(Scalar(conn, "SELECT CASE WHEN OBJECT_ID('Darlastic.StewardDecision') IS NULL THEN 0 ELSE 1 END")) == 0)
            throw new InvalidOperationException(
                "DARLASTIC_SCHEMA_MANAGED=1 but Darlastic.StewardDecision does not exist — apply the host's migrations before steward actions.");

        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            pairKey,
            verdict,
            score,
            note,
        });

        using var tx = conn.BeginTransaction();
        int superseded;
        using (var sup = new SqlCommand(
            "UPDATE Darlastic.StewardDecision SET Active = 0 WHERE Active = 1 AND Value = @k AND Kind IN ('merge','separate')", conn, tx))
        {
            sup.Parameters.AddWithValue("@k", pairKey);
            superseded = sup.ExecuteNonQuery();
        }

        if (StewardVerdict.IsConstraint(verdict))
        {
            // Side A goes into the indexed source columns so "every decision touching this record"
            // is answerable; Value stays the authoritative key the engine replays on.
            var (srcA, idA) = SplitPairSideA(pairKey);
            using var ins = new SqlCommand("""
                INSERT INTO Darlastic.StewardDecision (AtUtc, Actor, Kind, IdentityID, SourceSystem, SourceRecordId, AttrType, Value, Active, Payload)
                VALUES (SYSUTCDATETIME(), @a, @k, NULL, @src, @rid, NULL, @v, 1, @p)
                """, conn, tx);
            ins.Parameters.AddWithValue("@a", actor);
            ins.Parameters.AddWithValue("@k", verdict);
            ins.Parameters.AddWithValue("@src", (object?)srcA ?? DBNull.Value);
            ins.Parameters.AddWithValue("@rid", (object?)idA ?? DBNull.Value);
            ins.Parameters.AddWithValue("@v", pairKey);
            ins.Parameters.AddWithValue("@p", payload);
            ins.ExecuteNonQuery();
        }

        using (var aud = new SqlCommand(
            "INSERT INTO Darlastic.AuditEntry (AtUtc, Actor, Action, TargetKey, Payload) VALUES (SYSUTCDATETIME(), @a, @ac, @t, @p)", conn, tx))
        {
            aud.Parameters.AddWithValue("@a", actor);
            aud.Parameters.AddWithValue("@ac", verdict);
            aud.Parameters.AddWithValue("@t", pairKey);
            aud.Parameters.AddWithValue("@p", payload);
            aud.ExecuteNonQuery();
        }

        tx.Commit();
        return superseded;
    }

    /// <summary>Source system + record id of the pair key's first side; (null, null) if malformed.</summary>
    private static (string? Src, string? Id) SplitPairSideA(string pairKey)
    {
        int tilde = pairKey.IndexOf('~');
        var side = tilde > 0 ? pairKey[..tilde] : pairKey;
        int colon = side.IndexOf(':');
        return colon > 0 && colon < side.Length - 1 ? (side[..colon], side[(colon + 1)..]) : (null, null);
    }

    // ------------------------------------------------------------------ the resolve run

    public sealed class RunMetrics
    {
        public int RunId;
        public int Records, Identities;
        public int Minted, Inherited, Redirected, Deactivated, Reactivated;
        public int ProfilesNew, ProfilesReassigned, ProfilesRehashed, ProfilesRemoved;
        public int ArtifactsPending;
        public int StewardQueued;   // derived queue size — not a delta (excluded from IsZeroDelta)
        /// <summary>Active sticky attribute overrides this run loaded (not a delta: an override that changes a
        /// golden shows as a pending artifact).</summary>
        public int StewardOverrides;
        public Dictionary<string, int> PendingByType = new(StringComparer.Ordinal);
        public List<string> AbsentSources = [];

        /// <summary>Golden-event attachment, when the run was given event feeds; null otherwise.</summary>
        public EventAttachResult? Events;
        /// <summary>Profile-linked events whose profile was not in this run's input and attached through
        /// the registry's last assignment (frozen absent source, or a record the identity feed skipped).</summary>
        public int EventsViaPriorAssignment;
        /// <summary>Largest number of events staged on one golden (payload-size watch).</summary>
        public int MaxEventsPerGolden;

        /// <summary>The match configuration this run scored with, as recorded (see
        /// <see cref="MatchSettings"/>); null when the registry does not record one (a tenant that has
        /// only ever resolved on the engine defaults).</summary>
        public MatchSettings? MatchSettings;
        /// <summary>Content hash of the recorded configuration; null when none is recorded.</summary>
        public string? MatchSettingsHash;

        /// <summary>What this run wrote to each derived table (<see cref="DerivedTable"/>): rows written, removed and
        /// left as they were. Not a delta (excluded from <see cref="IsZeroDelta"/>): these tables follow the run.</summary>
        public Dictionary<string, DerivedTableWrites> DerivedTables = new(StringComparer.Ordinal);

        /// <summary>The run wrote or removed no row of <paramref name="table"/> (false when the table is not reported).</summary>
        public bool DerivedTableUnchanged(string table) => DerivedTables.TryGetValue(table, out var w) && !w.Changed;

        /// <summary>The D3 acceptance: unchanged sources must produce zero deltas of EVERY kind —
        /// not just zero pending artifacts (a silent mass-rehash must fail the banner too).</summary>
        public bool IsZeroDelta =>
            Minted == 0 && Redirected == 0 && Deactivated == 0 && Reactivated == 0
            && ProfilesNew == 0 && ProfilesReassigned == 0 && ProfilesRehashed == 0 && ProfilesRemoved == 0
            && ArtifactsPending == 0;

        public override string ToString() =>
            $"run {RunId}: {Records:N0} profiles -> {Identities:N0} identities " +
            $"(minted {Minted:N0} / inherited {Inherited:N0} / redirected {Redirected:N0} / deactivated {Deactivated:N0} / reactivated {Reactivated:N0}); " +
            $"profiles new {ProfilesNew:N0} / reassigned {ProfilesReassigned:N0} / rehashed {ProfilesRehashed:N0} / removed {ProfilesRemoved:N0}; " +
            $"artifacts pending {ArtifactsPending:N0}" +
            (PendingByType.Count > 0 ? " (" + string.Join(" / ", PendingByType.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value:N0}")) + ")" : "") +
            $"; steward queue {StewardQueued:N0}" +
            (StewardOverrides > 0 ? $"; attribute overrides {StewardOverrides:N0}" : "") +
            (MatchSettingsHash is not null ? $"; match configuration {MatchSettingsHash[..12]}" : "") +
            (AbsentSources.Count > 0 ? $"; ABSENT sources frozen: {string.Join(", ", AbsentSources)}" : "") +
            (Events is not null
                ? $"\n  {Events.Describe()}" +
                  (EventsViaPriorAssignment > 0 ? $"\n    profile-linked via the registry's last assignment (profile not in this run's input): {EventsViaPriorAssignment:N0}" : "") +
                  $"\n    largest timeline: {MaxEventsPerGolden:N0} events on one golden"
                : "") +
            (DerivedTables.Count > 0
                ? "\n  derived tables, rows written / removed / unchanged: " + string.Join("; ", DerivedTables.Select(kv =>
                    $"{kv.Key} {kv.Value.Written:N0} / {kv.Value.Removed:N0} / {kv.Value.Unchanged:N0}{(kv.Value.Rewritten ? " (rewritten)" : "")}"))
                : "");
    }

    /// <summary>Resolve without golden events — exactly the behaviour before event feeds existed.</summary>
    public static RunMetrics RunResolve(IReadOnlyList<RealRecord> records, Merge.Result merge) =>
        RunResolve(records, merge, events: null);

    /// <summary>
    /// The batch resolve. When <paramref name="events"/> is non-null the run also attaches them to
    /// goldens (<see cref="GoldenEventAttach"/>) and stages one <c>events</c> artifact per golden that
    /// has any, hash-guarded like every other family; prior <c>events</c> artifacts that no longer
    /// receive an event are tombstoned. Null skips the family entirely — no read, no stage, no
    /// tombstone — so a tenant without event sources is unchanged by construction.
    /// <paramref name="names"/> says how each golden's name is shown (<see cref="GoldenNameOptions"/>; null =
    /// the defaults, the title-cased match form). It moves what the name-bearing artifacts carry
    /// (<c>golden</c>, <c>vinlinks</c>, <c>vinowner</c>, the identity summaries), never a cluster.
    /// </summary>
    public static RunMetrics RunResolve(IReadOnlyList<RealRecord> records, Merge.Result merge,
        IReadOnlyList<SourceEvent>? events, EventAttachOptions? eventOptions = null, GoldenNameOptions? names = null)
    {
        using var conn = Open();
        using var resolveLock = new HeldResolveLock(conn);
        var m = new RunMetrics { Records = records.Count };

        // ---- prior state (reads are safe: resolve runs are serialized by the applock)
        var priorProfile = new Dictionary<string, (long IdentityId, string Hash, bool Removed)>(StringComparer.Ordinal);
        using (var cmd = new SqlCommand("SELECT SourceSystem, SourceRecordId, IdentityID, ContentHash, Removed FROM Darlastic.SourceProfile", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                priorProfile[r.GetString(0) + "|" + r.GetString(1)] = (r.GetInt64(2), r.GetString(3), r.GetBoolean(4));
        var identityStatus = new Dictionary<long, byte>();
        using (var cmd = new SqlCommand("SELECT IdentityID, Status FROM Darlastic.[Identity]", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) identityStatus[r.GetInt64(0)] = r.GetByte(1);
        var redirect = new Dictionary<long, long>();
        using (var cmd = new SqlCommand("SELECT OldIdentityID, NewIdentityID FROM Darlastic.IdentityRedirect", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) redirect[r.GetInt64(0)] = r.GetInt64(1);
        long nextId = 1 + Convert.ToInt64(Scalar(conn, "SELECT ISNULL(MAX(IdentityID), 0) FROM Darlastic.[Identity]"));

        // A soft-removed profile keeps its last assignment; if that identity was later merged away,
        // the stored ID is stale — chase redirects so a revival votes for the LIVE identity.
        // Chains are compressed on write, but chase defensively anyway.
        long Chase(long id) { int hops = 0; while (redirect.TryGetValue(id, out var nxt)) { id = nxt; if (++hops > 64) throw new InvalidOperationException($"Redirect chain too long at {id}"); } return id; }

        // ---- guard: empty input against a non-empty registry is a source outage, not a data state
        if (records.Count == 0 && priorProfile.Count > 0 && !Forced)
            throw new InvalidOperationException(
                $"Refusing to resolve: 0 input records against {priorProfile.Count:N0} registered profiles. " +
                "This is almost certainly a missing/empty source directory. Set DARLASTIC_FORCE=1 to override.");

        // ---- current state: clusters (root -> members), deterministic order by smallest member key
        // merge.Parent is path-compressed (ClusterFromBlocks runs Find on every index), but chase
        // to the root anyway — correctness must not depend on a compression side effect.
        var clusters = new Dictionary<int, List<int>>();
        int Root(int i) { while (merge.Parent[i] != i) i = merge.Parent[i]; return i; }
        for (int i = 0; i < records.Count; i++)
        {
            int root = Root(i);
            (clusters.TryGetValue(root, out var l) ? l : clusters[root] = new List<int>()).Add(i);
        }
        string Key(int idx) => records[idx].SourceSystem + "|" + records[idx].SourceRecordId;
        var clusterMinKey = clusters.ToDictionary(kv => kv.Key, kv => kv.Value.Select(i => Key(i)).Min(StringComparer.Ordinal)!);
        var orderedRoots = clusters.Keys.OrderBy(r => clusterMinKey[r], StringComparer.Ordinal).ToList();
        m.Identities = orderedRoots.Count;

        // ---- absent sources: prior rows exist, zero current records -> freeze, don't destroy
        var presentSources = new HashSet<string>(records.Select(r => r.SourceSystem), StringComparer.Ordinal);
        var priorSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in priorProfile.Keys) priorSources.Add(k[..k.IndexOf('|')]);
        m.AbsentSources = priorSources.Where(s => !presentSources.Contains(s)).OrderBy(s => s, StringComparer.Ordinal).ToList();
        // identities frozen because they still have live profiles in an absent source
        var frozenIdentities = new HashSet<long>();
        if (m.AbsentSources.Count > 0)
        {
            var absent = new HashSet<string>(m.AbsentSources, StringComparer.Ordinal);
            foreach (var (k, p) in priorProfile)
                if (!p.Removed && absent.Contains(k[..k.IndexOf('|')]))
                    frozenIdentities.Add(Chase(p.IdentityId));
        }

        // ---- max-overlap reconciliation (votes chase redirects to live identities)
        var clusterVotes = new Dictionary<int, Dictionary<long, int>>();          // root -> (identity -> members here)
        var identityTotal = new Dictionary<long, int>();                          // identity -> surviving member count
        foreach (var (root, members) in clusters)
        {
            Dictionary<long, int>? votes = null;
            foreach (var idx in members)
                if (priorProfile.TryGetValue(Key(idx), out var p))
                {
                    long live = Chase(p.IdentityId);
                    votes ??= clusterVotes[root] = new Dictionary<long, int>();
                    votes[live] = votes.GetValueOrDefault(live) + 1;
                    identityTotal[live] = identityTotal.GetValueOrDefault(live) + 1;
                }
        }
        var bestCluster = new Dictionary<long, int>();                            // identity -> elected root
        foreach (var (root, votes) in clusterVotes)
            foreach (var (id, count) in votes)
                if (!bestCluster.TryGetValue(id, out var cur)
                    || count > clusterVotes[cur][id]
                    || (count == clusterVotes[cur][id] && string.CompareOrdinal(clusterMinKey[root], clusterMinKey[cur]) < 0))
                    bestCluster[id] = root;

        var finalId = new Dictionary<int, long>();                                // root -> final identity
        var newIdentities = new List<long>();
        var reactivated = new List<long>();
        foreach (var root in orderedRoots)
        {
            long winner = 0; int winnerCount = -1;
            if (clusterVotes.TryGetValue(root, out var votes))
                foreach (var (id, count) in votes)
                {
                    if (bestCluster[id] != root) continue;                        // identity elected a different cluster
                    if (count > winnerCount || (count == winnerCount && id < winner)) { winner = id; winnerCount = count; }
                }
            if (winnerCount > 0)
            {
                finalId[root] = winner; m.Inherited++;
                if (identityStatus.TryGetValue(winner, out var st) && st != 1) reactivated.Add(winner);   // revival
            }
            else { finalId[root] = nextId++; newIdentities.Add(finalId[root]); m.Minted++; }
        }
        m.Reactivated = reactivated.Count;

        // redirects: a surviving prior identity whose elected cluster ended up under a different ID
        var redirects = new List<(long Old, long New)>();
        foreach (var (id, root) in bestCluster)
            if (finalId[root] != id) redirects.Add((id, finalId[root]));
        m.Redirected = redirects.Count;
        // deactivations: prior ACTIVE identities with zero surviving members — unless frozen (absent source)
        var deactivated = identityStatus.Where(kv => kv.Value == 1)
            .Select(kv => kv.Key)
            .Where(id => !identityTotal.ContainsKey(id) && !frozenIdentities.Contains(id))
            .OrderBy(id => id).ToList();
        m.Deactivated = deactivated.Count;

        // ---- profile deltas (a revived soft-removed row counts as changed: Removed flips back)
        var profileRows = new List<(string Src, string RecId, long IdentityId, string Hash)>();
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in orderedRoots)
            foreach (var idx in clusters[root])
            {
                string key = Key(idx);
                currentKeys.Add(key);
                string hash = ProfileHash(records[idx]);
                long id = finalId[root];
                if (!priorProfile.TryGetValue(key, out var p)) { profileRows.Add((records[idx].SourceSystem, records[idx].SourceRecordId, id, hash)); m.ProfilesNew++; }
                else if (Chase(p.IdentityId) != id) { profileRows.Add((records[idx].SourceSystem, records[idx].SourceRecordId, id, hash)); m.ProfilesReassigned++; }
                else if (p.Hash != hash || p.Removed) { profileRows.Add((records[idx].SourceSystem, records[idx].SourceRecordId, id, hash)); m.ProfilesRehashed++; }
                else if (p.IdentityId != id) { profileRows.Add((records[idx].SourceSystem, records[idx].SourceRecordId, id, hash)); m.ProfilesReassigned++; }   // stale stored ID (pre-compression) — flatten it
            }
        // removals: scoped to PRESENT sources, and only rows not already soft-removed
        var removedKeys = new List<string>();
        foreach (var (k, p) in priorProfile)
            if (!p.Removed && !currentKeys.Contains(k) && presentSources.Contains(k[..k.IndexOf('|')]))
                removedKeys.Add(k);
        m.ProfilesRemoved = removedKeys.Count;

        // ---- guard: a mass removal/deactivation wave is an outage signature, not a data state
        if (priorProfile.Count > 0 && !Forced)
        {
            double frac = (double)(m.ProfilesRemoved + m.Deactivated) / priorProfile.Count;
            if (frac > MassChangeThreshold)
                throw new InvalidOperationException(
                    $"Refusing to resolve: {m.ProfilesRemoved:N0} removals + {m.Deactivated:N0} deactivations = {frac:P1} of the registry " +
                    $"(threshold {MassChangeThreshold:P0}). If this is a genuine data change, set DARLASTIC_FORCE=1.");
        }

        // ---- projection staging: four artifact families, one hash-guarded delta discipline
        var priorArtifacts = new Dictionary<string, Dictionary<string, (string Hash, bool HasPayload)>>(StringComparer.Ordinal)
        {
            [ArtGolden] = new(StringComparer.Ordinal), [ArtVinLinks] = new(StringComparer.Ordinal),
            [ArtVinOwner] = new(StringComparer.Ordinal), [ArtStamp] = new(StringComparer.Ordinal),
        };
        if (events is not null) priorArtifacts[ArtEvents] = new(StringComparer.Ordinal);   // read only when this run stages events
        priorArtifacts[ArtMatchConfig] = new(StringComparer.Ordinal);                        // one row at most
        using (var cmd = new SqlCommand("SELECT ArtifactType, ArtifactKey, ContentHash, CASE WHEN Payload IS NULL THEN 0 ELSE 1 END FROM Darlastic.ProjectionState", conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (priorArtifacts.TryGetValue(r.GetString(0), out var d))
                    d[r.GetString(1)] = (r.GetString(2).TrimEnd(), r.GetInt32(3) == 1);

        var artifactRows = new List<(string Type, string Key, string Hash, string? Payload)>();   // changed only
        // Re-emit on hash change OR missing payload (one-off backfill for rows staged before the
        // Payload column existed) — the drain must never find a pending row it can't pump.
        void Stage(string type, string key, string canonical)
        {
            string hash = Sha(canonical);
            if (!priorArtifacts[type].TryGetValue(key, out var prev) || prev.Hash != hash || !prev.HasPayload)
                artifactRows.Add((type, key, hash, canonical));
        }

        // Pass 1 over clusters: golden canonicals + survived display names + per-(identity, VIN)
        // evidence aggregates + GoldenCustomerID stamps.
        var goldenName = new Dictionary<long, string>();
        var vinAgg = new Dictionary<(long IdentityId, string Vin), VinEvidence>();

        // Cluster-level categories are computed HERE because this is the only place the facts
        // exist: survivorship's WonBy reasons are alive for the length of this loop and are then
        // discarded, and the VIN edges come from the pair walk. No later query can recover either.
        var edgesByRoot = new Dictionary<int, List<Merge.MergeEdge>>();
        foreach (var e in merge.AutoMergeEdgeList)
        {
            int r = Root(e.A);
            (edgesByRoot.TryGetValue(r, out var l) ? l : edgesByRoot[r] = []).Add(e);
        }
        var summaryRows = new List<(long Id, int Members, int Sources, string Name, long Cats)>();
        // Per-golden evidence (the walk collected reasons per record): summarise EVERY identity, so a
        // surface can list one row per golden customer. Without it, only the multi-record ones.
        long[]? recordReasons = merge.RecordReasons;

        // Sticky attribute overrides (a person set this customer's name, phone ...): put over survivorship's
        // choice for the customer that holds the override's anchor record. None for nearly every customer.
        var overrides = LoadStewardOverrides(merge.StewardDecisionsLoadedUpTo, merge.StewardBatchesNotApplied);
        m.StewardOverrides = overrides.Count;
        if (overrides.HasPersonValues)
        {
            var indexOf = new Dictionary<(string, string), int>(records.Count);
            for (int i = 0; i < records.Count; i++) indexOf[(records[i].SourceSystem, records[i].SourceRecordId)] = i;
            overrides.Place((system, id) => indexOf.TryGetValue((system, id), out var i) ? Root(i) : null);
        }

        foreach (var root in orderedRoots)
        {
            long id = finalId[root];
            var members = clusters[root].Select(i => records[i]).ToList();
            var survived = Merge.SurviveGolden(members, nameOptions: names);
            if (!overrides.IsEmpty) survived = Merge.ApplyOverrides(survived, overrides.For(members, root));
            goldenName[id] = survived.FirstOrDefault(g => g.AttrType == "full_name")?.Value ?? "";
            Stage(ArtGolden, id.ToString(CultureInfo.InvariantCulture), GoldenCanonical(id, survived, Key, clusters[root]));

            // Multi-record identities only, unless per-golden evidence was asked for: a single-record
            // identity has no assembly story, but it still has a row in a customer list.
            if (members.Count > 1 || recordReasons is not null)
            {
                var cc = ClusterCat.None;
                if (survived.Any(g => g.AttrType == "full_name" && g.WonBy == "longest-chain")) cc |= ClusterCat.LongestChain;
                if (survived.Any(g => g.AttrType == "phone" && g.WonBy == "weak-fallback")) cc |= ClusterCat.WeakPhoneFallback;
                int srcCount = members.Select(r => r.SourceSystem).Distinct(StringComparer.Ordinal).Count();
                if (srcCount >= 2) cc |= ClusterCat.CrossDealer;
                if (members.Count >= 5) cc |= ClusterCat.Large;

                var vinEdges = edgesByRoot.GetValueOrDefault(root, [])
                    .Where(e => (e.Flags & MatchFlags.VinSoldMerge) != 0).ToList();
                if (vinEdges.Count > 0)
                {
                    cc |= ClusterCat.VinBridged;
                    // VIN-decisive: an edge that would NOT have cleared the auto-merge line without
                    // the VIN. Bounded by the sold-VIN edge count, so the extra scoring is cheap.
                    if (vinEdges.Any(e => RealMatcher.Score(records[e.A], records[e.B], useAddress: true, useVin: false) < 0.90))
                        cc |= ClusterCat.VinDecisive;
                }

                long staged = (long)cc;
                if (recordReasons is not null)
                {
                    var reasons = GoldenReasons.FromClusterCats(cc);
                    foreach (var idx in clusters[root]) reasons |= (GoldenReason)recordReasons[idx];
                    if (members.Count == 1) reasons |= GoldenReason.SingleRecord;
                    staged = GoldenReasons.Pack(cc, reasons);
                }
                summaryRows.Add((id, members.Count, srcCount, goldenName[id], staged));
            }

            string gid = id.ToString(CultureInfo.InvariantCulture);
            foreach (var idx in clusters[root])
            {
                // stamp: pending only when this profile's golden assignment is new or changed
                string pkey = Key(idx);
                if (!priorArtifacts[ArtStamp].TryGetValue(pkey, out var prevStamp) || prevStamp.Hash != gid)
                    artifactRows.Add((ArtStamp, pkey, gid, "{\"goldenId\":" + gid + "}"));

                // Dealer-self / placeholder org rows carry stock and internal service traffic, not
                // customer ownership — their VIN ties are noise here (and a dealer-self cluster
                // with thousands of VINs would overflow the 2MB doc cap anyway).
                if (records[idx].IsOrgPlaceholder || records[idx].VinLinks is not { Length: > 0 } links) continue;
                foreach (var v in links)
                {
                    if (string.IsNullOrEmpty(v.Vin)) continue;   // an empty key is unaddressable downstream
                    if (!vinAgg.TryGetValue((id, v.Vin), out var e)) vinAgg[(id, v.Vin)] = e = new VinEvidence();
                    if (v.Source == VinSource.Sale) { e.Sales++; e.FirstSale = MinDate(e.FirstSale, v.First); e.LastSale = MaxDate(e.LastSale, v.Last ?? v.First); }
                    else { e.Services++; e.FirstService = MinDate(e.FirstService, v.First); e.LastService = MaxDate(e.LastService, v.Last ?? v.First); }
                    e.Sources.Add(Key(idx));
                }
            }
        }

        // Stamps for profiles NOT in the current input (soft-removed rows; frozen absent-source
        // rows): the stored assignment may have been redirected away — this run or earlier — and
        // the landing doc must follow to the LIVE identity, or its forward link dangles on a golden
        // doc the drain deletes. One extra hop covers this run's redirects (targets are always live).
        var newRedirect = redirects.ToDictionary(r => r.Old, r => r.New);
        foreach (var (k, p) in priorProfile)
        {
            if (currentKeys.Contains(k)) continue;
            long live = Chase(p.IdentityId);
            if (newRedirect.TryGetValue(live, out var moved)) live = moved;
            string gid = live.ToString(CultureInfo.InvariantCulture);
            if (!priorArtifacts[ArtStamp].TryGetValue(k, out var prevStamp) || prevStamp.Hash != gid)
                artifactRows.Add((ArtStamp, k, gid, "{\"goldenId\":" + gid + "}"));
        }

        // Pass 2: the per-VIN ownership timeline (P7). Only sale-grade evidence opens an ownership
        // period; a later sale to a DIFFERENT golden closes the previous owner's period (transfer).
        // Service-only evidence is a "service-contact" observation window, never an ownership claim.
        // The owner periods come from OwnershipTimeline; a tenant that leaves ambiguous owners'
        // events unattached also has tied owners SHARE a period there (see
        // EventAttachOptions.AmbiguousOwnersUnattached), so the vehicle card and the timeline agree.
        var byVin = new Dictionary<string, List<(long Id, VinEvidence E)>>(StringComparer.Ordinal);
        foreach (var kv in vinAgg)
            (byVin.TryGetValue(kv.Key.Vin, out var l) ? l : byVin[kv.Key.Vin] = []).Add((kv.Key.IdentityId, kv.Value));
        bool tiedOwnersShare = eventOptions?.AmbiguousOwnersUnattached == true;
        var linkPeriod = new Dictionary<(long, string), (DateOnly? From, DateOnly? To, string Role)>();
        foreach (var (vin, entries) in byVin)
        {
            var owners = entries.Where(x => x.E.Sales > 0).Select(x => (x.Id, x.E.FirstSale));
            foreach (var (ownerId, from, to) in OwnershipTimeline.OwnerPeriods(owners, tiedOwnersShare))
                linkPeriod[(ownerId, vin)] = (from, to, "owner");
            foreach (var x in entries.Where(x => x.E.Sales == 0))
                linkPeriod[(x.Id, vin)] = (x.E.FirstService, x.E.LastService, "service-contact");
        }

        // Pass 3: emit the two ownership projections from the shared timeline, so both docs always
        // agree on periods. Note the cross-identity coupling is real and intended: golden B buying a
        // VIN closes golden A's period, so A's by-customer doc re-stages — the delta discipline
        // absorbs exactly this kind of ripple.
        var byIdentity = new Dictionary<long, List<(string Vin, VinEvidence E)>>();
        foreach (var kv in vinAgg)
            (byIdentity.TryGetValue(kv.Key.IdentityId, out var l) ? l : byIdentity[kv.Key.IdentityId] = []).Add((kv.Key.Vin, kv.Value));
        var sb = new StringBuilder(1024);
        foreach (var (id, links) in byIdentity)
        {
            sb.Clear();
            sb.Append("{\"goldenId\":").Append(id).Append(",\"links\":[");
            bool first = true;
            foreach (var (vin, e) in links.OrderBy(x => x.Vin, StringComparer.Ordinal))
            {
                if (!first) sb.Append(','); first = false;
                AppendLink(sb, vin, id, goldenName[id], linkPeriod[(id, vin)], e);
            }
            sb.Append("]}");
            Stage(ArtVinLinks, id.ToString(CultureInfo.InvariantCulture), sb.ToString());
        }
        foreach (var (vin, entries) in byVin)
        {
            sb.Clear();
            sb.Append("{\"vin\":\"").Append(J(vin)).Append("\",\"owners\":[");
            bool first = true;
            // owners in timeline order, then service-contacts by golden id — deterministic
            var ordered = entries.Where(x => x.E.Sales > 0).OrderBy(x => x.E.FirstSale ?? DateOnly.MinValue).ThenBy(x => x.Id)
                .Concat(entries.Where(x => x.E.Sales == 0).OrderBy(x => x.Id));
            foreach (var (id, e) in ordered)
            {
                if (!first) sb.Append(','); first = false;
                AppendLink(sb, vin, id, goldenName[id], linkPeriod[(id, vin)], e);
            }
            sb.Append("]}");
            Stage(ArtVinOwner, vin, sb.ToString());
        }

        // Pass 4 (only when the host supplied event feeds): golden timeline events. Profile-linked
        // events follow their profile — this run's cluster when the profile is in the input, else the
        // registry's last assignment chased through prior AND this run's redirects (the same hop the
        // stamp family takes), so a frozen absent source keeps its customers' events attached.
        // VIN-only events read the ownership timeline computed in pass 2 — the very periods the
        // vinlinks/vinowner artifacts carry, so the timeline and the vehicle card always agree.
        var liveEventKeys = new HashSet<string>(StringComparer.Ordinal);
        if (events is not null)
        {
            var currentAssignment = new Dictionary<string, long>(records.Count, StringComparer.Ordinal);
            foreach (var root in orderedRoots)
                foreach (var idx in clusters[root])
                    currentAssignment[Key(idx)] = finalId[root];
            int viaPrior = 0;
            long? ProfileGolden(string src, string recId)
            {
                string k = src + "|" + recId;
                if (currentAssignment.TryGetValue(k, out var cur)) return cur;
                if (!priorProfile.TryGetValue(k, out var p)) return null;
                long live = Chase(p.IdentityId);
                if (newRedirect.TryGetValue(live, out var moved)) live = moved;
                viaPrior++;
                return live;
            }

            var periodsByVin = new Dictionary<string, List<VinPeriod>>(StringComparer.Ordinal);
            foreach (var ((gid, vin), (from, to, role)) in linkPeriod)
                (periodsByVin.TryGetValue(vin, out var l) ? l : periodsByVin[vin] = []).Add(new VinPeriod(gid, role, from, to));
            var vinPeriods = periodsByVin.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<VinPeriod>)kv.Value, StringComparer.Ordinal);

            var attached = GoldenEventAttach.Attach(events, ProfileGolden, vinPeriods, eventOptions);
            foreach (var (gid, list) in attached.ByGolden)
            {
                string key = gid.ToString(CultureInfo.InvariantCulture);
                liveEventKeys.Add(key);
                Stage(ArtEvents, key, GoldenEventsPayload.Write(gid, list));
                if (list.Count > m.MaxEventsPerGolden) m.MaxEventsPerGolden = list.Count;
            }
            // Full-state, like the ownership families: a golden that no longer receives any event
            // (merged away, or its events moved) gets its artifact deleted downstream.
            foreach (var (key, prev) in priorArtifacts[ArtEvents])
                if (prev.Hash != Tombstone && !liveEventKeys.Contains(key)) artifactRows.Add((ArtEvents, key, Tombstone, null));
            m.Events = attached;
            m.EventsViaPriorAssignment = viaPrior;
        }

        // Pass 5: the match configuration the pair walk scored with — what a surface that re-scores one of
        // this run's pairs must apply to reach the same decision. Recorded once it is not the engine's
        // defaults; after that it follows the tenant, back to the defaults included. A host on the
        // defaults stages nothing here, so its runs are exactly what they were.
        var settings = merge.Settings ?? MatchSettings.Current;
        bool recorded = priorArtifacts[ArtMatchConfig].TryGetValue(MatchSettings.ArtifactKey, out var priorConfig)
                        && priorConfig.Hash != Tombstone;
        if (settings.WorthRecording(recorded))
        {
            string canonical = settings.ToJson();
            Stage(ArtMatchConfig, MatchSettings.ArtifactKey, canonical);
            m.MatchSettings = settings;
            m.MatchSettingsHash = Sha(canonical);
        }

        // golden tombstones: ONLY identities redirected away this run — the surviving identity's
        // doc replaces them, and their stamps re-point to the survivor above. DEACTIVATED identities
        // keep their last golden doc: there is no successor to re-point forward links at, so
        // deleting the doc would leave every landing doc stamped with a 404-ing GoldenCustomerID
        // (adversarial review 2026-07-18) — and the retention posture (P2) keeps identities forever
        // anyway. A revival simply resumes updating the standing doc. (A blanket "not live anymore"
        // sweep would also tombstone frozen absent-source identities.)
        foreach (var id in redirects.Select(r => r.Old))
        {
            string key = id.ToString(CultureInfo.InvariantCulture);
            if (!priorArtifacts[ArtGolden].TryGetValue(key, out var prev) || prev.Hash != Tombstone) artifactRows.Add((ArtGolden, key, Tombstone, null));
        }
        // vinlinks/vinowner tombstones are full-state (prior key no longer emitted -> delete), which
        // self-heals: a tombstone missed this run is regenerated next run. Frozen identities (absent
        // sources) aren't in the clusters, so their keys would LOOK gone — protect exactly those keys,
        // and their VINs (recovered from the frozen identities' own staged payloads), rather than
        // suppressing all ownership deletes: a permanently decommissioned source must never block
        // unrelated tombstones forever. Upserts still flow during an outage: a VIN shared between a
        // frozen and a live identity temporarily re-stages without the frozen side's entries and
        // heals on revival — same churn contract as golden docs.
        var frozenKeys = new HashSet<string>(frozenIdentities.Select(id => id.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
        var frozenVins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in frozenKeys.Chunk(500))
        {
            using var cmd = new SqlCommand(
                "SELECT Payload FROM Darlastic.ProjectionState WHERE ArtifactType = 'vinlinks' AND Payload IS NOT NULL AND ArtifactKey IN ("
                + string.Join(",", chunk.Select((_, i) => $"@k{i}")) + ")", conn);
            for (int i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue($"@k{i}", chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                using var doc = System.Text.Json.JsonDocument.Parse(r.GetString(0));
                foreach (var l in doc.RootElement.GetProperty("links").EnumerateArray())
                    frozenVins.Add(l.GetProperty("vin").GetString() ?? "");
            }
        }
        var liveVinLinks = new HashSet<string>(byIdentity.Keys.Select(id => id.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
        foreach (var (key, prev) in priorArtifacts[ArtVinLinks])
            if (prev.Hash != Tombstone && !liveVinLinks.Contains(key) && !frozenKeys.Contains(key)) artifactRows.Add((ArtVinLinks, key, Tombstone, null));
        foreach (var (key, prev) in priorArtifacts[ArtVinOwner])
            if (prev.Hash != Tombstone && !byVin.ContainsKey(key) && !frozenVins.Contains(key)) artifactRows.Add((ArtVinOwner, key, Tombstone, null));
        // stamps are never tombstoned: a soft-removed profile keeps its (redirect-chased) assignment,
        // and clearing a landing doc's GoldenCustomerID would erase a still-valid forward link.

        m.ArtifactsPending = artifactRows.Count;
        foreach (var g in artifactRows.GroupBy(r => r.Type)) m.PendingByType[g.Key] = g.Count();

        // ---- guard: a wholesale ownership-tombstone wave is an outage signature the profile guard
        // can't see — e.g. the VIN-evidence join input missing while customer files load fine: every
        // record arrives with zero VinLinks, sources all look present, removals/deactivations are 0,
        // and the full-state sweep would delete the entire ownership corpus from Cosmos.
        int priorOwnership = priorArtifacts[ArtVinLinks].Count(kv => kv.Value.Hash != Tombstone)
                           + priorArtifacts[ArtVinOwner].Count(kv => kv.Value.Hash != Tombstone);
        int ownershipTombstones = artifactRows.Count(r => (r.Type is ArtVinLinks or ArtVinOwner) && r.Hash == Tombstone);
        if (priorOwnership > 0 && !Forced && (double)ownershipTombstones / priorOwnership > MassChangeThreshold)
            throw new InvalidOperationException(
                $"Refusing to resolve: {ownershipTombstones:N0} ownership-artifact tombstones = {(double)ownershipTombstones / priorOwnership:P1} " +
                $"of the projected ownership corpus (threshold {MassChangeThreshold:P0}). This is the signature of a missing/empty " +
                "VIN-evidence input (the customer files alone look healthy). If the change is genuine, set DARLASTIC_FORCE=1.");

        // ---- guard: same signature for timelines — an event feed that silently read nothing (or a
        // publish missing a table) would otherwise wipe every customer's timeline in one run.
        if (events is not null && !Forced)
        {
            int priorEvents = priorArtifacts[ArtEvents].Count(kv => kv.Value.Hash != Tombstone);
            int eventTombstones = artifactRows.Count(r => r.Type == ArtEvents && r.Hash == Tombstone);
            if (priorEvents > 0 && (double)eventTombstones / priorEvents > MassChangeThreshold)
                throw new InvalidOperationException(
                    $"Refusing to resolve: {eventTombstones:N0} timeline tombstones = {(double)eventTombstones / priorEvents:P1} " +
                    $"of the staged event artifacts (threshold {MassChangeThreshold:P0}). This is the signature of an empty or " +
                    "partial event source. If the change is genuine, set DARLASTIC_FORCE=1.");
        }

        // ---- derived tables: compared with what they hold before the transaction, which then carries only the
        // rows that differ (per-golden evidence stages every record, so the staged records are all of them).
        var derived = PlanDerivedTables(conn, records, merge, root => finalId[root], Root, summaryRows, allRecords: recordReasons is not null);

        // ---- write everything (set-based, deltas only)
        m.RunId = Convert.ToInt32(Scalar(conn,
            "INSERT INTO Darlastic.ResolveRun (StartedUtc) OUTPUT INSERTED.RunID VALUES (SYSUTCDATETIME())"));
        using var tx = conn.BeginTransaction();
        WriteIdentities(conn, tx, newIdentities, redirects, deactivated, reactivated, m.RunId);
        WriteProfiles(conn, tx, profileRows, removedKeys, m.RunId);
        WriteArtifacts(conn, tx, artifactRows, m.RunId);
        // The queue, the case evidence and the summaries ride in the same transaction: all are derived state from
        // the same walk, and a run that committed one without the others would leave a surface showing categories
        // from one resolve against records from another.
        WriteDerivedTables(conn, tx, derived, m.RunId);
        m.StewardQueued = merge.StewardPairs.Count;
        m.DerivedTables = derived.Writes();
        using (var cmd = new SqlCommand("""
            UPDATE Darlastic.ResolveRun SET FinishedUtc = SYSUTCDATETIME(),
                Records=@r, Identities=@i, Minted=@mi, Inherited=@in, Redirected=@rd, Deactivated=@da, Reactivated=@ra,
                ProfilesNew=@pn, ProfilesReassigned=@pa, ProfilesRehashed=@ph, ProfilesRemoved=@pr, ArtifactsPending=@ap,
                AutoMergeEdges=@ame, Notes=@no
            WHERE RunID=@run
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("@r", m.Records); cmd.Parameters.AddWithValue("@i", m.Identities);
            cmd.Parameters.AddWithValue("@mi", m.Minted); cmd.Parameters.AddWithValue("@in", m.Inherited);
            cmd.Parameters.AddWithValue("@rd", m.Redirected); cmd.Parameters.AddWithValue("@da", m.Deactivated);
            cmd.Parameters.AddWithValue("@ra", m.Reactivated);
            cmd.Parameters.AddWithValue("@pn", m.ProfilesNew); cmd.Parameters.AddWithValue("@pa", m.ProfilesReassigned);
            cmd.Parameters.AddWithValue("@ph", m.ProfilesRehashed); cmd.Parameters.AddWithValue("@pr", m.ProfilesRemoved);
            cmd.Parameters.AddWithValue("@ap", m.ArtifactsPending); cmd.Parameters.AddWithValue("@run", m.RunId);
            cmd.Parameters.AddWithValue("@ame", merge.AutoMergeEdges);
            cmd.Parameters.AddWithValue("@no", m.AbsentSources.Count > 0 ? $"absent sources frozen: {string.Join(",", m.AbsentSources)}" : (object)DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        // Which steward decisions this run read, and which it could not apply, so the steward pages can say whether a
        // decision is applied, waiting for the next resolve, or held back. Written only when decisions exist.
        if (merge.StewardDecisionsLoadedUpTo is > 0 and var upTo)
            using (var cmd = new SqlCommand(
                "INSERT INTO Darlastic.AuditEntry (AtUtc, Actor, Action, TargetKey, Payload) VALUES (SYSUTCDATETIME(), @a, @ac, @t, @p)", conn, tx))
            {
                cmd.Parameters.AddWithValue("@a", "darlastic-resolve");
                cmd.Parameters.AddWithValue("@ac", ResolveDecisionsAction);
                cmd.Parameters.AddWithValue("@t", $"run:{m.RunId}");
                cmd.Parameters.AddWithValue("@p", System.Text.Json.JsonSerializer.Serialize(new
                {
                    upTo,
                    applied = merge.StewardSetsApplied,
                    conflicts = merge.StewardBatchesInConflict.Order(),
                    notApplied = merge.StewardBatchesNotApplied.Order(),
                }));
                cmd.ExecuteNonQuery();
            }
        tx.Commit();
        return m;
    }

    // ------------------------------------------------------------------ canonical forms & hashing

    /// <summary>Identity-relevant content of a source profile, canonically ordered. Any change here
    /// is a real upstream change worth recording; nothing volatile (no timestamps, no scores).
    /// Fields are length-prefixed so free-text content can never alias a field boundary; dates are
    /// invariant-culture (a host with a non-Gregorian default calendar must not rehash the corpus).</summary>
    private static string ProfileHash(RealRecord r)
    {
        var sb = new StringBuilder(256);
        void F(string? s) { s ??= ""; sb.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s); }
        F(r.RawName);
        F(string.Join(',', r.Phones));
        F(string.Join(',', r.WeakPhones));
        F(r.NationalId);
        F(r.Dob is null ? "" : string.Create(CultureInfo.InvariantCulture, $"{r.Dob.P1}/{r.Dob.P2}/{r.Dob.Year}"));
        F(r.RawAddress);
        F(r.Gender);
        F(r.IsOrgPlaceholder ? "org" : "");
        if (r.VinLinks is { Length: > 0 })
            foreach (var v in r.VinLinks.OrderBy(v => v.Vin, StringComparer.Ordinal).ThenBy(v => v.Source))
                F(v.Vin + "|" + v.Source + "|"
                  + (v.First?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "")
                  + "|" + (v.Last?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? ""));
        // Emails / same-as refs are appended ONLY when present, so profiles from sources without
        // them hash byte-identically to the pre-field era (no registry-wide rehash wave).
        if (r.Emails is { Length: > 0 })
            foreach (var e in r.Emails.OrderBy(e => e, StringComparer.Ordinal)) F("em:" + e);
        if (r.SameAsRefs is { Length: > 0 })
            foreach (var s in r.SameAsRefs.OrderBy(s => s, StringComparer.Ordinal)) F("ref:" + s);
        return Sha(sb.ToString());
    }

    /// <summary>The golden artifact as it would project to Cosmos: identity + survived attributes +
    /// member backlinks. Canonical (sorted, culture-free) so identical state hashes identically.</summary>
    private static string GoldenCanonical(long identityId, List<Merge.GoldenAttr> golden, Func<int, string> key, List<int> memberIdxs)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\"goldenId\":").Append(identityId).Append(",\"attrs\":[");
        bool first = true;
        foreach (var g in golden.OrderBy(g => g.AttrType, StringComparer.Ordinal).ThenBy(g => g.Value, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"t\":\"").Append(J(g.AttrType)).Append("\",\"v\":\"").Append(J(g.Value)).Append("\"}");
        }
        sb.Append("],\"members\":[");
        first = true;
        foreach (var k in memberIdxs.Select(key).OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(J(k)).Append('"');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>Per-(identity, VIN) evidence aggregate collected in pass 1 of projection staging.
    /// Sources is sorted so canonical output is member-order independent.</summary>
    private sealed class VinEvidence
    {
        public int Sales, Services;
        public DateOnly? FirstSale, LastSale, FirstService, LastService;
        public readonly SortedSet<string> Sources = new(StringComparer.Ordinal);
    }

    /// <summary>One canonical ownership-link element, shared by the by-customer (vinlinks) and
    /// by-VIN (vinowner) artifacts so both projections always agree field-for-field.</summary>
    private static void AppendLink(StringBuilder sb, string vin, long identityId, string name,
        (DateOnly? From, DateOnly? To, string Role) period, VinEvidence e)
    {
        sb.Append("{\"vin\":\"").Append(J(vin))
          .Append("\",\"goldenId\":").Append(identityId)
          .Append(",\"name\":\"").Append(J(name))
          .Append("\",\"role\":\"").Append(period.Role)
          .Append("\",\"from\":\"").Append(D(period.From))
          .Append("\",\"to\":\"").Append(D(period.To))
          .Append("\",\"sales\":").Append(e.Sales)
          .Append(",\"services\":").Append(e.Services)
          .Append(",\"firstSale\":\"").Append(D(e.FirstSale))
          .Append("\",\"lastSale\":\"").Append(D(e.LastSale))
          .Append("\",\"firstService\":\"").Append(D(e.FirstService))
          .Append("\",\"lastService\":\"").Append(D(e.LastService))
          .Append("\",\"sources\":[");
        bool first = true;
        foreach (var s in e.Sources)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(J(s)).Append('"');
        }
        sb.Append("]}");
    }

    private static string J(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string D(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
    private static DateOnly? MinDate(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a < b ? a : b;
    private static DateOnly? MaxDate(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    // ------------------------------------------------------------------ set-based writers (deltas only)

    private static void WriteIdentities(SqlConnection conn, SqlTransaction tx,
        List<long> minted, List<(long Old, long New)> redirects, List<long> deactivated, List<long> reactivated, int runId)
    {
        if (minted.Count > 0)
        {
            var t = NewTable(("IdentityID", typeof(long)));
            foreach (var id in minted) t.Rows.Add(id);
            Bulk(conn, tx, t, "#NewIdentity", "CREATE TABLE #NewIdentity (IdentityID BIGINT NOT NULL PRIMARY KEY)");
            Exec(conn, tx, $"INSERT INTO Darlastic.[Identity] (IdentityID, Status, CreatedRunID, LastChangedRunID) SELECT IdentityID, 1, {runId}, {runId} FROM #NewIdentity; DROP TABLE #NewIdentity");
        }
        if (redirects.Count > 0)
        {
            var t = NewTable(("OldIdentityID", typeof(long)), ("NewIdentityID", typeof(long)));
            foreach (var (o, n) in redirects) t.Rows.Add(o, n);
            Bulk(conn, tx, t, "#Redirect", "CREATE TABLE #Redirect (OldIdentityID BIGINT NOT NULL PRIMARY KEY, NewIdentityID BIGINT NOT NULL)");
            // Chain compression: any existing redirect pointing AT a newly retired identity is
            // re-pointed to its final target, so single-hop resolution stays valid forever. Sound
            // because a same-run redirect target is always live (a cluster's winner elected it).
            // The insert is unguarded on purpose: an OldIdentityID that already exists means the
            // "profiles never reference retired identities" invariant broke — PK violation = assert.
            Exec(conn, tx, $"""
                UPDATE x SET NewIdentityID = r.NewIdentityID, RunID = {runId}
                    FROM Darlastic.IdentityRedirect x JOIN #Redirect r ON x.NewIdentityID = r.OldIdentityID;
                INSERT INTO Darlastic.IdentityRedirect (OldIdentityID, NewIdentityID, RunID)
                    SELECT OldIdentityID, NewIdentityID, {runId} FROM #Redirect;
                UPDATE i SET Status = 2, LastChangedRunID = {runId} FROM Darlastic.[Identity] i JOIN #Redirect r ON r.OldIdentityID = i.IdentityID;
                DROP TABLE #Redirect
                """);
        }
        if (deactivated.Count > 0)
        {
            var t = NewTable(("IdentityID", typeof(long)));
            foreach (var id in deactivated) t.Rows.Add(id);
            Bulk(conn, tx, t, "#Deact", "CREATE TABLE #Deact (IdentityID BIGINT NOT NULL PRIMARY KEY)");
            Exec(conn, tx, $"UPDATE i SET Status = 3, LastChangedRunID = {runId} FROM Darlastic.[Identity] i JOIN #Deact d ON d.IdentityID = i.IdentityID; DROP TABLE #Deact");
        }
        if (reactivated.Count > 0)
        {
            var t = NewTable(("IdentityID", typeof(long)));
            foreach (var id in reactivated) t.Rows.Add(id);
            Bulk(conn, tx, t, "#React", "CREATE TABLE #React (IdentityID BIGINT NOT NULL PRIMARY KEY)");
            Exec(conn, tx, $"UPDATE i SET Status = 1, LastChangedRunID = {runId} FROM Darlastic.[Identity] i JOIN #React d ON d.IdentityID = i.IdentityID; DROP TABLE #React");
        }
    }

    private static void WriteProfiles(SqlConnection conn, SqlTransaction tx,
        List<(string Src, string RecId, long IdentityId, string Hash)> rows, List<string> removedKeys, int runId)
    {
        if (rows.Count > 0)
        {
            var t = NewTable(("SourceSystem", typeof(string)), ("SourceRecordId", typeof(string)),
                             ("IdentityID", typeof(long)), ("ContentHash", typeof(string)));
            foreach (var r in rows) t.Rows.Add(r.Src, r.RecId, r.IdentityId, r.Hash);
            Bulk(conn, tx, t, "#Profile", $"""
                CREATE TABLE #Profile (SourceSystem NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                                       SourceRecordId NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                                       IdentityID BIGINT NOT NULL, ContentHash VARCHAR(64) NOT NULL,
                                       PRIMARY KEY (SourceSystem, SourceRecordId))
                """);
            Exec(conn, tx, $"""
                MERGE Darlastic.SourceProfile WITH (HOLDLOCK) AS tgt
                USING #Profile AS src ON tgt.SourceSystem = src.SourceSystem AND tgt.SourceRecordId = src.SourceRecordId
                WHEN MATCHED THEN UPDATE SET IdentityID = src.IdentityID, ContentHash = src.ContentHash,
                                             Removed = 0, RemovedRunID = NULL, LastChangedRunID = {runId}
                WHEN NOT MATCHED THEN INSERT (SourceSystem, SourceRecordId, IdentityID, ContentHash, Removed, RemovedRunID, FirstRunID, LastChangedRunID)
                    VALUES (src.SourceSystem, src.SourceRecordId, src.IdentityID, src.ContentHash, 0, NULL, {runId}, {runId});
                DROP TABLE #Profile
                """, timeoutSeconds: 300);
        }
        if (removedKeys.Count > 0)
        {
            var t = NewTable(("SourceSystem", typeof(string)), ("SourceRecordId", typeof(string)));
            foreach (var k in removedKeys) { int p = k.IndexOf('|'); t.Rows.Add(k[..p], k[(p + 1)..]); }
            Bulk(conn, tx, t, "#Removed", $"""
                CREATE TABLE #Removed (SourceSystem NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                                       SourceRecordId NVARCHAR(64) COLLATE {KeyCollation} NOT NULL,
                                       PRIMARY KEY (SourceSystem, SourceRecordId))
                """);
            // Soft-remove: the row keeps its last IdentityID so a revived record votes its identity
            // back to life instead of minting a stranger. Hard DELETE made every transient source
            // glitch permanently burn golden IDs.
            Exec(conn, tx, $"UPDATE tgt SET Removed = 1, RemovedRunID = {runId}, LastChangedRunID = {runId} FROM Darlastic.SourceProfile tgt JOIN #Removed r ON tgt.SourceSystem = r.SourceSystem AND tgt.SourceRecordId = r.SourceRecordId; DROP TABLE #Removed");
        }
    }

    private static void WriteArtifacts(SqlConnection conn, SqlTransaction tx, List<(string Type, string Key, string Hash, string? Payload)> rows, int runId)
    {
        if (rows.Count == 0) return;
        var t = NewTable(("ArtifactType", typeof(string)), ("ArtifactKey", typeof(string)), ("ContentHash", typeof(string)), ("Payload", typeof(string)));
        foreach (var r in rows) t.Rows.Add(r.Type, r.Key, r.Hash, (object?)r.Payload ?? DBNull.Value);
        // ArtifactType COLLATE DATABASE_DEFAULT: a temp table takes tempdb's collation, but the MERGE
        // below joins it column-to-column against ProjectionState.ArtifactType, which takes the HOST
        // database's collation. The engine used to create its own database (always the instance
        // default, matching tempdb); mounted in a host's database it controls neither side, and a
        // host DB collated differently from the instance dies here with error 468. DATABASE_DEFAULT
        // pins the temp column to the current database, which is what the target column is.
        Bulk(conn, tx, t, "#Artifact", $"CREATE TABLE #Artifact (ArtifactType VARCHAR(32) COLLATE DATABASE_DEFAULT NOT NULL, ArtifactKey NVARCHAR(140) COLLATE {KeyCollation} NOT NULL, ContentHash VARCHAR(64) NOT NULL, Payload NVARCHAR(MAX) NULL, PRIMARY KEY (ArtifactType, ArtifactKey))");
        Exec(conn, tx, $"""
            MERGE Darlastic.ProjectionState WITH (HOLDLOCK) AS tgt
            USING #Artifact AS src ON tgt.ArtifactType = src.ArtifactType AND tgt.ArtifactKey = src.ArtifactKey
            WHEN MATCHED THEN UPDATE SET ContentHash = src.ContentHash, Payload = src.Payload, Pending = 1, UpdatedRunID = {runId}
            WHEN NOT MATCHED THEN INSERT (ArtifactType, ArtifactKey, ContentHash, Pending, UpdatedRunID, ProjectedRunID, Payload)
                VALUES (src.ArtifactType, src.ArtifactKey, src.ContentHash, 1, {runId}, NULL, src.Payload);
            DROP TABLE #Artifact
            """, timeoutSeconds: 600);
    }

    /// <summary>
    /// Re-stage every projected artifact as Pending, for use after the downstream store has been
    /// purged out from under the registry.
    ///
    /// ProjectionState is an assertion about what Cosmos HOLDS ("artifact K is live there at hash H"),
    /// and the whole delta-out discipline rests on it: a resolve that finds nothing changed stages
    /// nothing, and the drain writes only what is staged. Clear Cosmos without clearing that claim and
    /// the registry is confidently wrong — every subsequent run reports zero-delta while the store
    /// stays empty, and no amount of re-ingesting fixes it. So a purge and this call belong together.
    ///
    /// TOMBSTONE rows are DELETED rather than re-staged: they exist to remove a document downstream,
    /// and the purge already removed it — draining them would just issue deletes for ids that are gone.
    /// Returns (restaged, tombstonesDropped).
    /// </summary>
    public static (long Restaged, long TombstonesDropped) RestageProjections()
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        AssertTenant(conn, stampIfMissing: false);   // never re-stage a registry that isn't ours

        int runId = Convert.ToInt32(Scalar(conn, "SELECT ISNULL(MAX(RunID), 0) FROM Darlastic.ResolveRun"));
        long dropped, restaged;
        using (var cmd = new SqlCommand($"DELETE FROM Darlastic.ProjectionState WHERE ContentHash = '{Tombstone}'", conn))
            dropped = cmd.ExecuteNonQuery();
        using (var cmd = new SqlCommand(
            $"UPDATE Darlastic.ProjectionState SET Pending = 1, ProjectedRunID = NULL, UpdatedRunID = {runId} WHERE Pending = 0", conn)
            { CommandTimeout = 300 })
            restaged = cmd.ExecuteNonQuery();
        return (restaged, dropped);
    }

    /// <summary>The steward queue as persisted by the last resolve, records rehydrated —
    /// a display surface can build its case index from THIS subset alone (seconds, ~10⁴ records)
    /// instead of the full corpus.</summary>
    public sealed class StewardQueueData
    {
        public required List<RealRecord> Records;
        public int PairCount;
        public int RunId;
    }

    /// <summary>Read-only, no applock, no schema create — degrade like <see cref="LoadSnapshot"/>.
    /// The scan runs lock-free against a writer that changes both tables inside the resolve tx, so a
    /// commit landing mid-scan could yield a mixed-run record set — detected by re-reading the latest
    /// finished run after the scan and retrying (review 2026-07-19). The rows' own RunID cannot tell:
    /// it is the run that last wrote each row.</summary>
    public static StewardQueueData LoadStewardQueue()
    {
        using var conn = new SqlConnection(ConnectionString);
        conn.Open();
        AssertTenant(conn, stampIfMissing: false);
        const string LatestRun = "SELECT ISNULL(MAX(RunID), 0) FROM Darlastic.ResolveRun WHERE FinishedUtc IS NOT NULL";
        for (int attempt = 0; ; attempt++)
        {
            int runBefore = Convert.ToInt32(Scalar(conn, LatestRun));
            var records = new List<RealRecord>();
            using (var cmd = new SqlCommand("SELECT Payload FROM Darlastic.StewardRecord ORDER BY SourceSystem, SourceRecordId", conn))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    var rec = System.Text.Json.JsonSerializer.Deserialize<RealRecord>(r.GetString(0))
                        ?? throw new InvalidOperationException("Corrupt StewardRecord payload.");
                    records.Add(rec with { Idx = records.Count });
                }
            int pairs = Convert.ToInt32(Scalar(conn, "SELECT COUNT(*) FROM Darlastic.StewardQueue"));
            int runAfter = Convert.ToInt32(Scalar(conn, LatestRun));
            if (runBefore == runAfter || attempt >= 3)
                return new StewardQueueData { Records = records, PairCount = pairs, RunId = pairs > 0 ? runAfter : 0 };
            // a resolve committed mid-scan — re-read the now-stable state
        }
    }

    // ------------------------------------------------------------------ plumbing

    private static System.Data.DataTable NewTable(params (string Name, Type T)[] cols)
    {
        var t = new System.Data.DataTable();
        foreach (var (name, type) in cols) t.Columns.Add(name, type);
        return t;
    }

    private static void Bulk(SqlConnection conn, SqlTransaction tx, System.Data.DataTable t, string dest, string createSql)
    {
        Exec(conn, tx, createSql);
        BulkInto(conn, tx, t, dest);
    }

    private static void BulkInto(SqlConnection conn, SqlTransaction tx, System.Data.DataTable t, string dest)
    {
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx)
        { DestinationTableName = dest, BulkCopyTimeout = 300, BatchSize = 50_000 };
        foreach (System.Data.DataColumn c in t.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
        bulk.WriteToServer(t);
    }

    private static void Exec(SqlConnection conn, string sql) { using var c = new SqlCommand(sql, conn); c.ExecuteNonQuery(); }
    private static void Exec(SqlConnection conn, SqlTransaction tx, string sql, int timeoutSeconds = 120)
    { using var c = new SqlCommand(sql, conn, tx) { CommandTimeout = timeoutSeconds }; c.ExecuteNonQuery(); }
    private static object Scalar(SqlConnection conn, string sql) { using var c = new SqlCommand(sql, conn); return c.ExecuteScalar()!; }
}
