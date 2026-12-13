using ShiftSoftware.ADP.Darlastic.Shared;

namespace ShiftSoftware.ADP.Darlastic.Engine;

/// <summary>
/// The sticky attribute overrides the engine honours on a resolve: loaded from
/// <c>Darlastic.StewardDecision</c> (Active rows of kind <see cref="StewardVerdict.Override"/>) and applied
/// when a customer's survived values are computed (<see cref="Merge.ApplyOverrides"/>).
///
/// <para>An override is anchored on a source record, not on a customer number: numbers change hands in a
/// merge, records do not. The customer whose records include the anchor gets the value. Where a customer's
/// records carry several overrides for one attribute (two customers with overrides were merged, or an
/// older row was left Active), the newest wins, and among equally new ones the highest decision ID: the
/// last thing a person said. An anchor this run did not load simply does not apply.</para>
///
/// <para>Overrides change what a customer SHOWS. They never change which records are one customer: matching
/// reads each record's own values, never the survived ones.</para>
/// </summary>
public sealed class StewardOverrides
{
    /// <summary>The empty set: a resolve with no overrides stages exactly what it did before they existed.</summary>
    public static readonly StewardOverrides None = new();

    private readonly Dictionary<(string System, string Id), List<(string Attr, string Value, DateTime AtUtc, long DecisionId)>> _byRecord = new();

    private readonly List<PersonValue> _byPerson = [];
    private Dictionary<int, List<PersonValue>>? _placed;

    private sealed record PersonValue(IReadOnlyList<(string System, string Id)> Records, string Attr, string Value, DateTime AtUtc, long DecisionId);

    public bool IsEmpty => _byRecord.Count == 0 && _byPerson.Count == 0;

    /// <summary>True when some values belong to a person of a group decision; call <see cref="Place"/> before
    /// <see cref="For(IEnumerable{RealRecord}, int)"/>.</summary>
    public bool HasPersonValues => _byPerson.Count > 0;

    /// <summary>How many override rows were loaded.</summary>
    public int Count { get; private set; }

    /// <summary>Add one Active override row. An unknown attribute or an empty value is ignored.</summary>
    public void Add(string sourceSystem, string sourceRecordId, string attrType, string value, DateTime atUtc, long decisionId)
    {
        if (!GoldenAttribute.IsKnown(attrType) || string.IsNullOrWhiteSpace(value)) return;
        var key = (sourceSystem, sourceRecordId);
        (_byRecord.TryGetValue(key, out var list) ? list : _byRecord[key] = []).Add((attrType, value, atUtc, decisionId));
        Count++;
    }

    /// <summary>Add one Active value set on a person of a group decision, made of <paramref name="records"/>. It goes to
    /// the customer that holds most of those records (see <see cref="Place"/>).</summary>
    public void AddForPerson(IReadOnlyList<(string System, string Id)> records, string attrType, string value, DateTime atUtc, long decisionId)
    {
        if (!GoldenAttribute.IsKnown(attrType) || string.IsNullOrWhiteSpace(value) || records.Count == 0) return;
        _byPerson.Add(new PersonValue(records, attrType, value, atUtc, decisionId));
        Count++;
    }

    /// <summary>
    /// Decide which customer each person's values go to: the one that holds most of the person's records loaded in this
    /// run; on a tie, the one that holds the lowest record key. <paramref name="rootOf"/> gives a record's customer
    /// (any number that is the same for every record of one customer), or null when the record was not loaded. A
    /// person with no loaded record gets nothing.
    /// </summary>
    public void Place(Func<string, string, int?> rootOf)
    {
        _placed = [];
        foreach (var v in _byPerson)
        {
            var held = new Dictionary<int, (int Count, (string System, string Id) Lowest)>();
            foreach (var rec in v.Records)
            {
                if (rootOf(rec.System, rec.Id) is not int root) continue;
                held[root] = held.TryGetValue(root, out var h)
                    ? (h.Count + 1, KeyOrder(rec, h.Lowest) < 0 ? rec : h.Lowest)
                    : (1, rec);
            }
            if (held.Count == 0) continue;
            int target = held
                .OrderByDescending(x => x.Value.Count)
                .ThenBy(x => x.Value.Lowest, Comparer<(string, string)>.Create(KeyOrder))
                .First().Key;
            (_placed.TryGetValue(target, out var list) ? list : _placed[target] = []).Add(v);
        }

        static int KeyOrder((string System, string Id) a, (string System, string Id) b)
        {
            int c = string.CompareOrdinal(a.System, b.System);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        }
    }

    /// <summary>The overrides that apply to a customer made of <paramref name="members"/>: one value per attribute
    /// (the newest), in attribute order. Empty for nearly every customer. Values set on a person are not included;
    /// use <see cref="For(IEnumerable{RealRecord}, int)"/> when there are some.</summary>
    public IReadOnlyList<(string Attr, string Value)> For(IEnumerable<RealRecord> members) => Collect(members, null);

    /// <summary>The overrides that apply to the customer <paramref name="root"/> (the number <see cref="Place"/> was given
    /// for its records), made of <paramref name="members"/>: record-anchored values and the values of the persons placed
    /// on it, the newest per attribute.</summary>
    public IReadOnlyList<(string Attr, string Value)> For(IEnumerable<RealRecord> members, int root) =>
        Collect(members, _placed?.GetValueOrDefault(root));

    private IReadOnlyList<(string Attr, string Value)> Collect(IEnumerable<RealRecord> members, List<PersonValue>? personValues)
    {
        if (_byRecord.Count == 0 && personValues is null) return [];
        Dictionary<string, (string Value, DateTime AtUtc, long DecisionId)>? best = null;

        void Offer(string attr, string value, DateTime at, long id)
        {
            best ??= new(StringComparer.Ordinal);
            if (!best.TryGetValue(attr, out var have) || at > have.AtUtc || (at == have.AtUtc && id > have.DecisionId))
                best[attr] = (value, at, id);
        }

        if (_byRecord.Count > 0)
            foreach (var m in members)
                if (_byRecord.TryGetValue((m.SourceSystem, m.SourceRecordId), out var list))
                    foreach (var o in list) Offer(o.Attr, o.Value, o.AtUtc, o.DecisionId);
        if (personValues is not null)
            foreach (var v in personValues) Offer(v.Attr, v.Value, v.AtUtc, v.DecisionId);

        return best is null ? [] : [.. best.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => (b.Key, b.Value.Value))];
    }
}
