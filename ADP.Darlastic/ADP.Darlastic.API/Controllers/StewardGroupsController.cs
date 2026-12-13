using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Darlastic.API.Extensions;
using ShiftSoftware.ADP.Darlastic.Data.Entities;
using ShiftSoftware.ADP.Darlastic.Shared;
using ShiftSoftware.ADP.Darlastic.Shared.DTOs.Steward;
using ShiftSoftware.ShiftEntity.Core.Pii;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using ShiftSoftware.TypeAuth.Core;
using System.Globalization;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShiftSoftware.ADP.Darlastic.API.Controllers;

/// <summary>
/// The steward queue by review group (<see cref="StewardGroupIndex"/>): one row per group of customers instead of one
/// per record pair, and a group page with every customer of the group side by side. Read on the steward queue action.
///
/// <para>Values follow the golden PII contract (<see cref="RecordPiiView"/>): names, phones, ID numbers, e-mails and
/// addresses are masked unless the caller holds the host's reveal action.</para>
/// </summary>
[Route("[controller]")]
[ApiController]
public class StewardGroupsController : ControllerBase
{
    /// <summary>Records listed per customer on the group page; the count is always given.</summary>
    private const int RecordsShown = 100;

    private const string GoldenArtifactType = "golden";

    /// <summary>The engine's <c>Registry.ResolveDecisionsAction</c> (the API does not reference the engine).</summary>
    private const string ResolveDecisionsAction = "resolve-decisions";
    private const string TombstoneHash = "TOMBSTONE";

    private static readonly JsonSerializerOptions PayloadJson = new() { PropertyNameCaseInsensitive = true };

    private readonly ShiftDbContext db;
    private readonly DarlasticApiOptions options;
    private readonly IPiiMasker masker;
    private readonly PiiOptions piiOptions;
    private readonly RegistryRunCache runCache;

    public StewardGroupsController(ShiftDbContext db, IOptions<DarlasticApiOptions> options,
        IPiiMasker masker, IOptions<PiiOptions> piiOptions, RegistryRunCache runCache)
    {
        this.db = db;
        this.options = options.Value;
        this.masker = masker;
        this.piiOptions = piiOptions.Value;
        this.runCache = runCache;
    }

    private bool Denied(bool write)
    {
        if (!options.EnableDarlasticActionTreeAuthorization) return false;
        var typeAuth = HttpContext.RequestServices.GetRequiredService<ITypeAuthService>();
        return !typeAuth.Can(options.Actions.ResolvedStewardQueue, write ? Access.Write : Access.Read);
    }

    /// <summary>
    /// One page of review groups. <paramref name="source"/>: only groups with a queued record from that source.
    /// <paramref name="minCustomers"/>: only groups of at least that many customers. <paramref name="sort"/>:
    /// <c>score</c> (strongest link first, the default), <c>size</c> (most customers, then most records) or <c>age</c>
    /// (waiting longest first).
    /// </summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<StewardGroupPageDTO>> Get(int skip = 0, int top = 25, string? source = null,
        int minCustomers = 0, string? sort = null, CancellationToken ct = default)
    {
        if (Denied(write: false)) return Forbid();
        top = Math.Clamp(top, 1, 100);
        skip = Math.Max(skip, 0);

        var index = await runCache.GetAsync(db, StewardGroupIndex.CacheName, StewardGroupIndex.BuildAsync, ct);

        IEnumerable<StewardGroupIndex.Group> groups = index.Groups;
        if (!string.IsNullOrWhiteSpace(source))
            groups = groups.Where(g => g.Sources.Contains(source, StringComparer.OrdinalIgnoreCase));
        if (minCustomers > 2)
            groups = groups.Where(g => g.Customers.Length >= minCustomers);
        groups = sort switch
        {
            "size" => groups.OrderByDescending(g => g.Customers.Length).ThenByDescending(g => g.Records).ThenBy(g => g.Id),
            "age" => groups.OrderBy(g => g.OldestRunID).ThenByDescending(g => g.MaxScore).ThenBy(g => g.Id),
            _ => groups,
        };
        var matching = groups.ToList();
        var page = matching.Skip(skip).Take(top).ToList();

        var waiting = await WaitingDecisionsAsync(page.SelectMany(g => g.Pairs.Select(p => p.PairKey)), ct);
        var pii = RecordPiiView.ForCaller(HttpContext, masker, piiOptions);
        var goldens = await StagedGoldensAsync(page.SelectMany(g => g.Customers), ct);
        var (run, _, finished) = await LatestRunAsync(ct);
        var read = await RunReadDecisionsAsync(run, ct);
        var waitingBatches = await WaitingBatchesByCustomerAsync(page.SelectMany(g => g.Customers), read.UpTo, ct);

        return Ok(new StewardGroupPageDTO
        {
            Total = matching.Count,
            Skip = skip,
            AllGroups = index.Groups.Count,
            AllPairs = index.Pairs,
            RunID = run,
            RunFinishedUtc = finished,
            Sources = [.. index.Sources.Select(SourceOf)],
            Groups = [.. page.Select(g => new StewardGroupSummaryDTO
            {
                GroupID = Id(g.Id),
                Customers = g.Customers.Length,
                Records = g.Records,
                Pairs = g.Pairs.Count,
                MaxScore = g.MaxScore,
                MinScore = g.MinScore,
                Sources = [.. g.Sources.Select(SourceOf)],
                Names = [.. g.Customers.Select(c => pii.Show(PiiKind.Name, goldens.GetValueOrDefault(c)?.Attribute("full_name")))],
                WaitingSinceUtc = index.RunFinished.GetValueOrDefault(g.OldestRunID),
                DecisionsWaiting = g.Pairs.Count(p => waiting.ContainsKey(p.PairKey))
                    + g.Customers.SelectMany(c => waitingBatches.GetValueOrDefault(c) ?? []).Distinct().Count(),
            })],
        });
    }

    /// <summary>One review group: its customers side by side with their values and records, the strongest link between
    /// each two of them, and the decisions waiting for the next resolve. <paramref name="groupId"/> may be any customer
    /// of the group. 404 when that customer is in no group of the last resolve.</summary>
    [HttpGet("{groupId:long}")]
    [Authorize]
    public async Task<ActionResult<StewardGroupDTO>> Group(long groupId, CancellationToken ct = default)
    {
        if (Denied(write: false)) return Forbid();

        var index = await runCache.GetAsync(db, StewardGroupIndex.CacheName, StewardGroupIndex.BuildAsync, ct);
        if (!index.ByCustomer.TryGetValue(groupId, out var group))
            return NotFound("This customer is not in a review group of the last update.");

        var customers = group.Customers;
        var queued = group.Pairs
            .SelectMany(p => new[] { (p.SourceSystemA, p.SourceRecordIdA), (p.SourceSystemB, p.SourceRecordIdB) })
            .ToHashSet();

        // Every live record of the group's customers (a key seek per customer), queued records first.
        var profiles = await db.Set<SourceProfile>().AsNoTracking()
            .Where(p => customers.Contains(p.IdentityID) && !p.Removed)
            .Select(p => new { p.IdentityID, p.SourceSystem, p.SourceRecordId })
            .ToListAsync(ct);
        var shown = profiles
            .GroupBy(p => p.IdentityID)
            .SelectMany(g => g
                .OrderByDescending(p => queued.Contains((p.SourceSystem, p.SourceRecordId)))
                .ThenBy(p => p.SourceSystem, StringComparer.Ordinal).ThenBy(p => p.SourceRecordId, StringComparer.Ordinal)
                .Take(RecordsShown))
            .ToList();
        var payloads = await StagedRecordsAsync(shown.Select(p => (p.SourceSystem, p.SourceRecordId))
            .Concat(queued).Distinct().ToList(), ct);

        var pii = RecordPiiView.ForCaller(HttpContext, masker, piiOptions);
        var goldens = await StagedGoldensAsync(customers, ct);
        var valueKeySalt = RandomNumberGenerator.GetBytes(32);
        var waiting = await WaitingDecisionsAsync(group.Pairs.Select(p => p.PairKey), ct);
        var (run, _, finished) = await LatestRunAsync(ct);
        var batches = await StandingBatchesAsync(customers, await RunReadDecisionsAsync(run, ct), ct);

        var dto = new StewardGroupDTO
        {
            GroupID = Id(group.Id),
            RunID = run,
            RunFinishedUtc = finished,
            Customers = [.. customers.Select(c =>
            {
                var golden = goldens.GetValueOrDefault(c);
                return new StewardGroupCustomerDTO
                {
                    ID = Id(c),
                    ValueKeys = GoldenAttribute.All
                        .Where(t => !string.IsNullOrWhiteSpace(golden?.Attribute(t)))
                        .ToDictionary(t => t, t => ValueKey(valueKeySalt, golden!.Attribute(t)!)),
                    FullName = pii.Show(PiiKind.Name, golden?.Attribute("full_name")),
                    Phone = pii.Show(PiiKind.Phone, golden?.Attribute("phone")),
                    IDNumber = pii.Show(PiiKind.Identifier, golden?.Attribute("national_id")),
                    Email = pii.Show(PiiKind.Email, golden?.Attribute("email")),
                    City = pii.ShowCity(golden?.Attribute("city")),
                    AwaitingResolve = golden is null,
                    RecordCount = profiles.Count(p => p.IdentityID == c),
                    Records = [.. shown.Where(p => p.IdentityID == c)
                        .Select(p => RecordOf(p.SourceSystem, p.SourceRecordId, c, payloads, pii))],
                };
            })],
            Links = [.. group.Pairs
                .GroupBy(p => p.CustomerA < p.CustomerB ? (p.CustomerA, p.CustomerB) : (p.CustomerB, p.CustomerA))
                .Select(link =>
                {
                    var best = link.First();   // group.Pairs is strongest first
                    var a = payloads.GetValueOrDefault((best.SourceSystemA, best.SourceRecordIdA));
                    var b = payloads.GetValueOrDefault((best.SourceSystemB, best.SourceRecordIdB));
                    var (shared, differ) = Compare(a, b);
                    // Each side named by the customer it belongs to, in the order the page lists the customers.
                    bool flip = Array.IndexOf(customers, best.CustomerA) > Array.IndexOf(customers, best.CustomerB);
                    return new StewardGroupLinkDTO
                    {
                        CustomerA = Id(flip ? best.CustomerB : best.CustomerA),
                        CustomerB = Id(flip ? best.CustomerA : best.CustomerB),
                        Score = best.Score,
                        Pairs = link.Count(),
                        PairKey = best.PairKey,
                        RecordA = flip ? $"{best.SourceSystemB}:{best.SourceRecordIdB}" : $"{best.SourceSystemA}:{best.SourceRecordIdA}",
                        RecordB = flip ? $"{best.SourceSystemA}:{best.SourceRecordIdA}" : $"{best.SourceSystemB}:{best.SourceRecordIdB}",
                        Shared = shared,
                        Differ = differ,
                    };
                })
                .OrderBy(l => Array.IndexOf(customers, long.Parse(l.CustomerA, CultureInfo.InvariantCulture)))
                .ThenBy(l => Array.IndexOf(customers, long.Parse(l.CustomerB, CultureInfo.InvariantCulture)))],
            Decisions = [.. waiting.Values.OrderBy(d => d.AtUtc).Select(d => new StewardGroupDecisionDTO
            {
                PairKey = d.Value!,
                Kind = d.Kind,
                Actor = d.Actor,
                AtUtc = d.AtUtc,
            })],
            Batches = batches,
        };
        dto.GroupHash = Hash(group, index.RecordCount, waiting.Values, batches.Select(b => b.BatchID));
        return Ok(dto);
    }

    /// <summary>
    /// Decide a review group: which customers are one person, and which value each person keeps where its customers
    /// differ. The people of one decision are all different people; a customer in no person is "not sure" and stays as
    /// it is. The next resolve applies the decision. 409 when the group changed since the steward opened it, or when
    /// the decision contradicts a standing one (the steward undoes that one first).
    /// </summary>
    [HttpPost("{groupId:long}/decision")]
    [Authorize]
    public async Task<ActionResult<StewardGroupDecisionResultDTO>> Decide(long groupId,
        [FromBody] StewardGroupDecisionRequestDTO input, CancellationToken ct = default)
    {
        if (Denied(write: true)) return Forbid();
        if (input?.Persons is null || input.Persons.Count == 0)
            return BadRequest("Put at least one customer into a person.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // One decision at a time: two stewards on one group must not both pass the checks below. The group is read
        // after the lock, so a resolve that finished in between shows as a changed group.
        await db.Database.ExecuteSqlRawAsync(
            "DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'Darlastic.StewardDecision', @LockMode = 'Exclusive', " +
            "@LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 51000, 'Another steward decision is being saved. Try again.', 1;", ct);

        var index = await runCache.GetAsync(db, StewardGroupIndex.CacheName, StewardGroupIndex.BuildAsync, ct);
        if (!index.ByCustomer.TryGetValue(groupId, out var group))
            return NotFound("This customer is not in a review group of the last update.");

        var inGroup = group.Customers.ToHashSet();
        var persons = new List<long[]>();
        var used = new HashSet<long>();
        foreach (var person in input.Persons)
        {
            var ids = new List<long>();
            foreach (var text in person.Customers ?? [])
            {
                if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !inGroup.Contains(id))
                    return BadRequest($"Customer {text} is not in this group.");
                if (!used.Add(id)) return BadRequest($"Customer {text} is in two people.");
                ids.Add(id);
            }
            if (ids.Count == 0) return BadRequest("Each person needs at least one customer.");
            persons.Add([.. ids]);
        }
        if (persons.Count < 2 && persons[0].Length < 2)
            return BadRequest("This decision changes nothing. Put two customers into one person, or customers into two people.");

        var picks = new List<(int Person, string Attr, long From)>();
        for (int p = 0; p < persons.Count; p++)
            foreach (var (field, fromText) in input.Persons[p].ValueFrom ?? [])
            {
                if (!GoldenAttribute.IsKnown(field)) return BadRequest($"Unknown field '{field}'.");
                if (persons[p].Length < 2) return BadRequest("Values can be chosen only for a person made of two or more customers.");
                if (!long.TryParse(fromText, NumberStyles.None, CultureInfo.InvariantCulture, out var from) || !persons[p].Contains(from))
                    return BadRequest("A value must come from one of the person's own customers.");
                picks.Add((p, field, from));
            }

        var actor = User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? User?.Identity?.Name ?? "unknown";

        var (run, _, _) = await LatestRunAsync(ct);
        var waiting = await WaitingDecisionsAsync(group.Pairs.Select(p => p.PairKey), ct);
        var standing = await StandingBatchesAsync(group.Customers, await RunReadDecisionsAsync(run, ct), ct);
        if (!string.Equals(Hash(group, index.RecordCount, waiting.Values, standing.Select(b => b.BatchID)), input.GroupHash, StringComparison.Ordinal))
            return Conflict("This group changed since you opened it. Open it again and decide again.");
        if (standing.FirstOrDefault(b => b.Waiting) is { } pending)
            return Conflict($"A decision on this group is waiting for the next update (decision {pending.BatchID}). Undo it first, or wait for the update.");
        if (await ContradictionAsync(group.Customers, persons, ct) is { } contradiction)
            return Conflict(contradiction);

        var goldens = await StagedGoldensAsync(picks.Select(v => v.From), ct);
        var values = new List<(int Person, string Attr, long From, string Value)>();
        foreach (var (p, attr, from) in picks)
        {
            var value = goldens.GetValueOrDefault(from)?.Attribute(attr);
            if (string.IsNullOrWhiteSpace(value)) return BadRequest($"Customer {from} has no value for '{attr}'.");
            values.Add((p, attr, from, value));
        }

        var all = persons.SelectMany(x => x).ToList();
        var profiles = await db.Set<SourceProfile>().AsNoTracking()
            .Where(x => all.Contains(x.IdentityID) && !x.Removed)
            .Select(x => new { x.IdentityID, x.SourceSystem, x.SourceRecordId })
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var hash = input.GroupHash;
        var audit = new AuditEntry
        {
            AtUtc = now,
            Actor = actor,
            Action = "group-decision",
            TargetKey = $"group:{Id(group.Id)}",
            Payload = JsonSerializer.Serialize(new
            {
                groupId = Id(group.Id),
                groupHash = hash,
                persons = persons.Select(x => x.Select(Id)),
                notSure = group.Customers.Where(c => !used.Contains(c)).Select(Id),
                values = values.Select(v => new { person = v.Person + 1, field = v.Attr, fromCustomer = Id(v.From) }),
                records = profiles.Count,
                note = input.Note,
            }),
        };
        db.Set<AuditEntry>().Add(audit);
        await db.SaveChangesAsync(ct);
        long batch = audit.AuditID;

        StewardDecision Row(string kind, short? person) => new()
        {
            AtUtc = now,
            Actor = actor,
            Kind = kind,
            Active = true,
            BatchID = batch,
            Person = person,
            Origin = StewardDecisionOrigin.Queue,
            GroupHash = hash,
        };
        for (int p = 0; p < persons.Count; p++)
            if (persons[p].Length > 1) db.Set<StewardDecision>().Add(Row(StewardVerdict.SameSet, (short)(p + 1)));
        if (persons.Count > 1) db.Set<StewardDecision>().Add(Row(StewardVerdict.SeparateSet, null));
        foreach (var (p, attr, from, value) in values)
        {
            var row = Row(StewardVerdict.Override, (short)(p + 1));
            row.AttrType = attr;
            row.Value = value;
            row.Payload = JsonSerializer.Serialize(new { fromCustomer = Id(from) });
            db.Set<StewardDecision>().Add(row);
        }

        var personOf = new Dictionary<long, short>();
        for (int p = 0; p < persons.Count; p++) foreach (var c in persons[p]) personOf[c] = (short)(p + 1);
        db.Set<StewardDecisionRecord>().AddRange(profiles.Select(x => new StewardDecisionRecord
        {
            BatchID = batch,
            Person = personOf[x.IdentityID],
            SourceSystem = x.SourceSystem,
            SourceRecordId = x.SourceRecordId,
            IdentityIDBefore = x.IdentityID,
        }));

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return Ok(new StewardGroupDecisionResultDTO
        {
            BatchID = Id(batch),
            Persons = persons.Count,
            Records = profiles.Count,
            Values = values.Count,
        });
    }

    /// <summary>Undo one steward decision about people as a whole: its rows stop applying from the next resolve. 409
    /// when a newer standing decision uses the same records; the steward undoes that one first.</summary>
    [HttpPost("decisions/{batchId:long}/undo")]
    [Authorize]
    public async Task<IActionResult> Undo(long batchId, CancellationToken ct = default)
    {
        if (Denied(write: true)) return Forbid();
        var actor = User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? User?.Identity?.Name ?? "unknown";

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlRawAsync(
            "DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'Darlastic.StewardDecision', @LockMode = 'Exclusive', " +
            "@LockOwner = 'Transaction', @LockTimeout = 15000; IF @r < 0 THROW 51000, 'Another steward decision is being saved. Try again.', 1;", ct);

        var rows = await db.Set<StewardDecision>().Where(d => d.BatchID == batchId && d.Active).ToListAsync(ct);
        if (rows.Count == 0) return NotFound("This decision does not exist or is already undone.");

        var records = db.Set<StewardDecisionRecord>().Where(r => r.BatchID == batchId);
        var newer = await db.Set<StewardDecisionRecord>()
            .Where(r => r.BatchID > batchId
                        && records.Any(o => o.SourceSystem == r.SourceSystem && o.SourceRecordId == r.SourceRecordId)
                        && db.Set<StewardDecision>().Any(d => d.BatchID == r.BatchID && d.Active))
            .Select(r => r.BatchID)
            .Distinct()
            .OrderBy(b => b)
            .ToListAsync(ct);
        if (newer.Count > 0)
            return Conflict($"A newer decision uses the same customers (decision {Id(newer[^1])}). Undo that one first.");

        foreach (var row in rows) row.Active = false;
        db.Set<AuditEntry>().Add(new AuditEntry
        {
            AtUtc = DateTime.UtcNow,
            Actor = actor,
            Action = "undo-decision",
            TargetKey = $"batch:{Id(batchId)}",
            Payload = JsonSerializer.Serialize(new { batchId = Id(batchId), rows = rows.Count }),
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    // ------------------------------------------------------------------ reads

    /// <summary>Active pair decisions on the given queued pairs: recorded since the last resolve, because a resolve
    /// takes a decided pair off the queue.</summary>
    private async Task<Dictionary<string, StewardDecision>> WaitingDecisionsAsync(IEnumerable<string> pairKeys, CancellationToken ct)
    {
        var keys = pairKeys.Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0) return new(StringComparer.Ordinal);
        var rows = await db.Set<StewardDecision>().AsNoTracking()
            .Where(d => d.Active && d.Value != null && keys.Contains(d.Value)
                        && (d.Kind == StewardVerdict.Merge || d.Kind == StewardVerdict.Separate))
            .ToListAsync(ct);
        var byKey = new Dictionary<string, StewardDecision>(StringComparer.Ordinal);
        foreach (var row in rows.OrderBy(r => r.DecisionID)) byKey[row.Value!] = row;
        return byKey;
    }

    /// <summary>The standing (Active) decisions about people that touch these customers: made on them, or holding
    /// records that they hold now. Oldest first. A decision the last resolve did not read is waiting; one it read but
    /// could not apply is held back.</summary>
    private async Task<List<StewardGroupBatchDTO>> StandingBatchesAsync(IReadOnlyCollection<long> customers, RunRead read, CancellationToken ct)
    {
        var ids = customers.ToList();
        var madeOn = db.Set<StewardDecisionRecord>()
            .Where(r => r.IdentityIDBefore != null && ids.Contains(r.IdentityIDBefore.Value))
            .Select(r => r.BatchID);
        var heldNow =
            from r in db.Set<StewardDecisionRecord>()
            join p in db.Set<SourceProfile>() on new { r.SourceSystem, r.SourceRecordId } equals new { p.SourceSystem, p.SourceRecordId }
            where ids.Contains(p.IdentityID) && !p.Removed
            select r.BatchID;
        var batchIds = await madeOn.Union(heldNow).ToListAsync(ct);
        if (batchIds.Count == 0) return [];

        var rows = await db.Set<StewardDecision>().AsNoTracking()
            .Where(d => d.Active && d.BatchID != null && batchIds.Contains(d.BatchID.Value))
            .ToListAsync(ct);
        if (rows.Count == 0) return [];
        var active = rows.Select(r => r.BatchID!.Value).Distinct().ToList();

        var persons = await db.Set<StewardDecisionRecord>().AsNoTracking()
            .Where(r => active.Contains(r.BatchID))
            .Select(r => new { r.BatchID, r.Person, r.IdentityIDBefore })
            .Distinct()
            .ToListAsync(ct);
        var audits = await db.Set<AuditEntry>().AsNoTracking()
            .Where(a => active.Contains(a.AuditID))
            .Select(a => new { a.AuditID, a.Payload })
            .ToDictionaryAsync(a => a.AuditID, a => a.Payload, ct);

        return [.. rows.GroupBy(r => r.BatchID!.Value).OrderBy(g => g.Key).Select(g =>
        {
            var first = g.First();
            var (note, notSure) = AuditNote(audits.GetValueOrDefault(g.Key));
            return new StewardGroupBatchDTO
            {
                BatchID = Id(g.Key),
                Actor = first.Actor,
                AtUtc = first.AtUtc,
                Waiting = g.Max(r => r.DecisionID) > read.UpTo,
                HeldBack = g.Max(r => r.DecisionID) <= read.UpTo && read.NotApplied.Contains(g.Key),
                Conflict = read.Conflicts.Contains(g.Key),
                Persons = [.. persons.Where(x => x.BatchID == g.Key).GroupBy(x => x.Person).OrderBy(x => x.Key)
                    .Select(x => x.Where(y => y.IdentityIDBefore != null).Select(y => Id(y.IdentityIDBefore!.Value)).Distinct().ToList())],
                NotSure = notSure,
                Values = g.Count(r => r.Kind == StewardVerdict.Override),
                Note = note,
            };
        })];
    }

    private static (string? Note, List<string> NotSure) AuditNote(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return (null, []);
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string? note = root.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var notSure = root.TryGetProperty("notSure", out var ns) && ns.ValueKind == JsonValueKind.Array
                ? ns.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList()
                : [];
            return (note, notSure);
        }
        catch (JsonException)
        {
            return (null, []);
        }
    }

    /// <summary>For each of these customers: the decisions about people made on it that the last resolve did not read.</summary>
    private async Task<Dictionary<long, List<long>>> WaitingBatchesByCustomerAsync(IEnumerable<long> customers, long readUpTo, CancellationToken ct)
    {
        var ids = customers.Distinct().ToList();
        if (ids.Count == 0) return [];
        var rows = await (
            from r in db.Set<StewardDecisionRecord>()
            join d in db.Set<StewardDecision>() on r.BatchID equals d.BatchID
            where d.Active && r.IdentityIDBefore != null && ids.Contains(r.IdentityIDBefore.Value)
                  && d.DecisionID > readUpTo
            select new { Customer = r.IdentityIDBefore!.Value, r.BatchID })
            .Distinct()
            .ToListAsync(ct);
        return rows.GroupBy(r => r.Customer).ToDictionary(g => g.Key, g => g.Select(r => r.BatchID).ToList());
    }

    /// <summary>What a resolve read of the steward decisions (the row the engine writes, <c>resolve-decisions</c>): the
    /// highest decision id it read, and the steward actions it could not apply. A run without that row read none.</summary>
    private sealed record RunRead(long UpTo, HashSet<long> NotApplied, HashSet<long> Conflicts);

    private async Task<RunRead> RunReadDecisionsAsync(int run, CancellationToken ct)
    {
        var none = new RunRead(0, [], []);
        if (run == 0) return none;
        var key = $"run:{Id(run)}";
        var payload = await db.Set<AuditEntry>().AsNoTracking()
            .Where(a => a.Action == ResolveDecisionsAction && a.TargetKey == key)
            .OrderByDescending(a => a.AuditID)
            .Select(a => a.Payload)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(payload)) return none;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            static HashSet<long> Ids(JsonElement root, string name) =>
                root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                    ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt64())]
                    : [];
            long upTo = root.TryGetProperty("upTo", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64() : 0;
            return new RunRead(upTo, Ids(root, "notApplied"), Ids(root, "conflicts"));
        }
        catch (JsonException)
        {
            return none;
        }
    }

    /// <summary>A sentence naming the standing decision that the new one contradicts, or null. Contradictions are
    /// read on the customers the records belong to now: two customers an older decision keeps apart must not become
    /// one person, and two customers an older decision joined must not become different people.</summary>
    private async Task<string?> ContradictionAsync(IReadOnlyCollection<long> groupCustomers, List<long[]> persons, CancellationToken ct)
    {
        var ids = groupCustomers.ToList();
        var newPersonOf = new Dictionary<long, int>();
        for (int p = 0; p < persons.Count; p++) foreach (var c in persons[p]) newPersonOf[c] = p;

        // Pair verdicts from the record-pair queue, on two records of this group.
        var pairRows = await (
            from d in db.Set<StewardDecision>()
            join p in db.Set<SourceProfile>() on new { S = d.SourceSystem!, R = d.SourceRecordId! } equals new { S = p.SourceSystem, R = p.SourceRecordId }
            where d.Active && (d.Kind == StewardVerdict.Merge || d.Kind == StewardVerdict.Separate) && d.Value != null
                  && ids.Contains(p.IdentityID) && !p.Removed
            select new { d.DecisionID, d.Kind, d.Value, CustomerA = p.IdentityID })
            .ToListAsync(ct);
        if (pairRows.Count > 0)
        {
            var sideB = pairRows.Select(r => OtherSide(r.Value!)).OfType<(string System, string Id)>().ToList();
            var systems = sideB.Select(k => k.System).Distinct().ToList();
            var recordIds = sideB.Select(k => k.Id).Distinct().ToList();
            var customerOf = (await db.Set<SourceProfile>().AsNoTracking()
                    .Where(p => systems.Contains(p.SourceSystem) && recordIds.Contains(p.SourceRecordId) && !p.Removed)
                    .Select(p => new { p.SourceSystem, p.SourceRecordId, p.IdentityID })
                    .ToListAsync(ct))
                .ToDictionary(p => (p.SourceSystem, p.SourceRecordId), p => p.IdentityID);
            foreach (var row in pairRows)
            {
                if (OtherSide(row.Value!) is not { } b || !customerOf.TryGetValue(b, out var customerB)) continue;
                if (!newPersonOf.TryGetValue(row.CustomerA, out var pa) || !newPersonOf.TryGetValue(customerB, out var pb)) continue;
                if (row.Kind == StewardVerdict.Separate && pa == pb && row.CustomerA != customerB)
                    return $"Two records of customers {Id(row.CustomerA)} and {Id(customerB)} were decided to be different people in the record-pair queue. Release that verdict first.";
                if (row.Kind == StewardVerdict.Merge && pa != pb)
                    return $"Two records of customers {Id(row.CustomerA)} and {Id(customerB)} were decided to be one person in the record-pair queue. Release that verdict first.";
            }
        }

        var held = await (
            from r in db.Set<StewardDecisionRecord>()
            join p in db.Set<SourceProfile>() on new { r.SourceSystem, r.SourceRecordId } equals new { p.SourceSystem, p.SourceRecordId }
            where ids.Contains(p.IdentityID) && !p.Removed
                  && db.Set<StewardDecision>().Any(d => d.BatchID == r.BatchID && d.Active)
            select new { r.BatchID, r.Person, Customer = p.IdentityID })
            .Distinct()
            .ToListAsync(ct);
        if (held.Count == 0) return null;

        var batches = held.Select(h => h.BatchID).Distinct().ToList();
        var kinds = await db.Set<StewardDecision>().AsNoTracking()
            .Where(d => d.Active && d.BatchID != null && batches.Contains(d.BatchID.Value))
            .Select(d => new { BatchID = d.BatchID!.Value, d.Kind, d.Person })
            .ToListAsync(ct);

        var newPerson = newPersonOf;

        foreach (var batch in held.GroupBy(h => h.BatchID))
        {
            bool separates = kinds.Any(k => k.BatchID == batch.Key && k.Kind == StewardVerdict.SeparateSet);
            var joined = kinds.Where(k => k.BatchID == batch.Key && k.Kind == StewardVerdict.SameSet).Select(k => k.Person).ToHashSet();
            var byCustomer = batch.Where(h => newPerson.ContainsKey(h.Customer)).ToList();
            foreach (var a in byCustomer)
                foreach (var b in byCustomer)
                {
                    if (a.Customer == b.Customer) continue;
                    bool sameNow = newPerson[a.Customer] == newPerson[b.Customer];
                    if (separates && a.Person != b.Person && sameNow)
                        return $"Customers {Id(a.Customer)} and {Id(b.Customer)} were decided to be different people (decision {Id(batch.Key)}). Undo that decision first.";
                    if (a.Person == b.Person && joined.Contains(a.Person) && !sameNow)
                        return $"Customers {Id(a.Customer)} and {Id(b.Customer)} were decided to be one person (decision {Id(batch.Key)}). Undo that decision first.";
                }
        }
        return null;
    }

    /// <summary>The second record of a pair key ("src:id~src:id"; the source never holds ':'), or null.</summary>
    private static (string System, string Id)? OtherSide(string pairKey)
    {
        int tilde = pairKey.IndexOf('~');
        if (tilde <= 0 || pairKey.IndexOf('~', tilde + 1) >= 0) return null;
        var side = pairKey[(tilde + 1)..];
        int colon = side.IndexOf(':');
        return colon <= 0 || colon == side.Length - 1 ? null : (side[..colon], side[(colon + 1)..]);
    }

    /// <summary>A key that is equal for two equal values and says nothing about the value without the salt, which
    /// never leaves this request. The page compares values with it when it shows them masked.</summary>
    private static string ValueKey(byte[] salt, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant())), 0, 8);

    private async Task<Dictionary<long, StagedGolden>> StagedGoldensAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var keys = ids.Distinct().Select(Id).ToList();
        if (keys.Count == 0) return [];
        var rows = await db.Set<ProjectionState>().AsNoTracking()
            .Where(x => x.ArtifactType == GoldenArtifactType && keys.Contains(x.ArtifactKey))
            .Select(x => new { x.ArtifactKey, x.ContentHash, x.Payload })
            .ToListAsync(ct);
        var result = new Dictionary<long, StagedGolden>();
        foreach (var row in rows)
            if (row.Payload is not null && row.ContentHash.TrimEnd() != TombstoneHash
                && long.TryParse(row.ArtifactKey, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                result[id] = StagedGolden.Parse(row.Payload);
        return result;
    }

    private async Task<Dictionary<(string, string), StagedRecord>> StagedRecordsAsync(
        IReadOnlyList<(string System, string RecordId)> keys, CancellationToken ct)
    {
        var result = new Dictionary<(string, string), StagedRecord>();
        foreach (var bySystem in keys.GroupBy(k => k.System))
        {
            var ids = bySystem.Select(k => k.RecordId).Distinct().ToList();
            foreach (var chunk in ids.Chunk(1000))
            {
                var rows = await db.Set<StewardRecord>().AsNoTracking()
                    .Where(r => r.SourceSystem == bySystem.Key && chunk.Contains(r.SourceRecordId))
                    .Select(r => new { r.SourceSystem, r.SourceRecordId, r.Payload })
                    .ToListAsync(ct);
                foreach (var row in rows)
                {
                    if (string.IsNullOrWhiteSpace(row.Payload)) continue;
                    try
                    {
                        if (JsonSerializer.Deserialize<StagedRecord>(row.Payload, PayloadJson) is { } parsed)
                            result[(row.SourceSystem, row.SourceRecordId)] = parsed;
                    }
                    catch (JsonException)
                    {
                        // A payload that does not parse shows as the record's key only.
                    }
                }
            }
        }
        return result;
    }

    private async Task<(int Run, DateTime? Started, DateTime? Finished)> LatestRunAsync(CancellationToken ct)
    {
        var last = await db.Set<ResolveRun>().AsNoTracking()
            .Where(r => r.FinishedUtc != null)
            .OrderByDescending(r => r.RunID)
            .Select(r => new { r.RunID, r.StartedUtc, r.FinishedUtc })
            .FirstOrDefaultAsync(ct);
        return last is null ? (0, null, null) : (last.RunID, last.StartedUtc, last.FinishedUtc);
    }

    // ------------------------------------------------------------------ shaping

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private StewardSourceDTO SourceOf(string system) => new()
    {
        SourceSystem = system,
        SourceLabel = options.SourceLabels.GetValueOrDefault(system),
    };

    private StewardCaseRecordDTO RecordOf(string system, string recordId, long customer,
        Dictionary<(string, string), StagedRecord> payloads, RecordPiiView pii)
    {
        var dto = new StewardCaseRecordDTO
        {
            SourceSystem = system,
            SourceLabel = options.SourceLabels.GetValueOrDefault(system),
            SourceRecordId = recordId,
            IdentityID = Id(customer),
        };
        if (!payloads.TryGetValue((system, recordId), out var r)) return dto;
        dto.RawName = pii.Show(PiiKind.Name, r.RawName);
        dto.NormName = pii.Show(PiiKind.Name, r.NormName);
        dto.Phones = pii.Show(PiiKind.Phone, [.. (r.Phones ?? []), .. (r.WeakPhones ?? [])]);
        dto.City = string.IsNullOrWhiteSpace(r.NormCity) ? null : pii.ShowCity(r.NormCity);
        dto.Address = pii.Show(PiiKind.Address, string.IsNullOrWhiteSpace(r.RawAddress) ? r.NormAddress : r.RawAddress);
        dto.NationalId = pii.Show(PiiKind.Identifier, r.NationalId);
        return dto;
    }

    /// <summary>What two records share, and where both have a value but differ. Compared on the matcher's forms, so
    /// nothing personal leaves this method: only the names of the fields.</summary>
    internal static (List<string> Shared, List<string> Differ) Compare(StagedRecord? a, StagedRecord? b)
    {
        var shared = new List<string>();
        var differ = new List<string>();
        if (a is null || b is null) return (shared, differ);

        void Check(string field, bool bothHave, bool same)
        {
            if (!bothHave) return;
            (same ? shared : differ).Add(field);
        }

        var phonesA = (a.Phones ?? []).Concat(a.WeakPhones ?? []).ToHashSet(StringComparer.Ordinal);
        var phonesB = (b.Phones ?? []).Concat(b.WeakPhones ?? []).ToHashSet(StringComparer.Ordinal);
        Check("phone", phonesA.Count > 0 && phonesB.Count > 0, phonesA.Overlaps(phonesB));
        Check("national-id", !string.IsNullOrWhiteSpace(a.NationalId) && !string.IsNullOrWhiteSpace(b.NationalId),
            string.Equals(a.NationalId, b.NationalId, StringComparison.Ordinal));
        Check("name", !string.IsNullOrWhiteSpace(a.NormName) && !string.IsNullOrWhiteSpace(b.NormName),
            string.Equals(a.NormName, b.NormName, StringComparison.Ordinal));
        var emailsA = (a.Emails ?? []).Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal);
        var emailsB = (b.Emails ?? []).Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal);
        Check("email", emailsA.Count > 0 && emailsB.Count > 0, emailsA.Overlaps(emailsB));
        Check("city", !string.IsNullOrWhiteSpace(a.NormCity) && !string.IsNullOrWhiteSpace(b.NormCity),
            string.Equals(a.NormCity, b.NormCity, StringComparison.Ordinal));
        return (shared, differ);
    }

    /// <summary>The group as the steward sees it: its customers with their record counts, its queued pairs, and the
    /// decisions waiting on them.</summary>
    private static string Hash(StewardGroupIndex.Group group, IReadOnlyDictionary<long, int> recordCount,
        IEnumerable<StewardDecision> waiting, IEnumerable<string> batches)
    {
        var text = new StringBuilder();
        foreach (var c in group.Customers.Order()) text.Append(CultureInfo.InvariantCulture, $"c{c}:{recordCount.GetValueOrDefault(c)};");
        foreach (var p in group.Pairs.Select(p => p.PairKey).Order(StringComparer.Ordinal)) text.Append('p').Append(p).Append(';');
        foreach (var d in waiting.Select(d => d.DecisionID).Order()) text.Append(CultureInfo.InvariantCulture, $"d{d};");
        foreach (var b in batches.Order(StringComparer.Ordinal)) text.Append('b').Append(b).Append(';');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }

    // ------------------------------------------------------------------ staged payloads

    /// <summary>The slice of the engine's staged record the group page needs (CLR property names, as the engine
    /// serializes it).</summary>
    internal sealed class StagedRecord
    {
        [JsonPropertyName("RawName")] public string? RawName { get; set; }
        [JsonPropertyName("NormName")] public string? NormName { get; set; }
        [JsonPropertyName("Phones")] public string[]? Phones { get; set; }
        [JsonPropertyName("WeakPhones")] public string[]? WeakPhones { get; set; }
        [JsonPropertyName("NationalId")] public string? NationalId { get; set; }
        [JsonPropertyName("RawAddress")] public string? RawAddress { get; set; }
        [JsonPropertyName("NormAddress")] public string? NormAddress { get; set; }
        [JsonPropertyName("NormCity")] public string? NormCity { get; set; }
        [JsonPropertyName("Emails")] public string[]? Emails { get; set; }
    }

    /// <summary>A staged golden's surviving values, last wins per type (as the golden endpoints read them).</summary>
    private sealed class StagedGolden
    {
        private readonly Dictionary<string, string?> attributes = new(StringComparer.Ordinal);

        public string? Attribute(string type) => attributes.GetValueOrDefault(type);

        public static StagedGolden Parse(string payload)
        {
            var golden = new StagedGolden();
            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Array)
                    foreach (var attr in attrs.EnumerateArray())
                        if (attr.TryGetProperty("t", out var t) && attr.TryGetProperty("v", out var v) && t.GetString() is { } type)
                            golden.attributes[type] = v.GetString();
            }
            catch (JsonException)
            {
                // A payload that does not parse shows no values.
            }
            return golden;
        }
    }
}
