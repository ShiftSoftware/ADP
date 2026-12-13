using System;
using System.Collections.Generic;

namespace ShiftSoftware.ADP.Darlastic.Shared.DTOs.Steward;

/// <summary>
/// One review group: the customers that the last resolve links with uncertain record pairs. Every customer in it is
/// joined to another one in it by at least one queued pair. The steward decides the group once, instead of each pair.
/// </summary>
public class StewardGroupSummaryDTO
{
    /// <summary>The lowest customer number in the group, as of the last resolve. It names the group page.</summary>
    public string GroupID { get; set; } = default!;

    public int Customers { get; set; }

    /// <summary>All live records of the group's customers.</summary>
    public int Records { get; set; }

    /// <summary>Queued record pairs between the group's customers: what the old pair queue showed one by one.</summary>
    public int Pairs { get; set; }

    public float MaxScore { get; set; }
    public float MinScore { get; set; }

    /// <summary>The sources of the queued records, with the host's plain names where it gives them.</summary>
    public List<StewardSourceDTO> Sources { get; set; } = new();

    /// <summary>The customers' names, as the caller may see them, largest customer first.</summary>
    public List<string?> Names { get; set; } = new();

    /// <summary>When the oldest queued pair of the group was last written: how long the group has waited at least.</summary>
    public DateTime? WaitingSinceUtc { get; set; }

    /// <summary>Decisions recorded on the group's pairs since the last resolve; they apply at the next one.</summary>
    public int DecisionsWaiting { get; set; }
}

public class StewardSourceDTO
{
    public string SourceSystem { get; set; } = default!;
    public string? SourceLabel { get; set; }
}

/// <summary>One page of review groups, with the counts the filters need.</summary>
public class StewardGroupPageDTO
{
    public int Total { get; set; }
    public int Skip { get; set; }

    /// <summary>Groups and queued pairs in the whole queue, before filters.</summary>
    public int AllGroups { get; set; }
    public int AllPairs { get; set; }

    public int RunID { get; set; }
    public DateTime? RunFinishedUtc { get; set; }

    /// <summary>Every source that appears in the queue, for the source filter.</summary>
    public List<StewardSourceDTO> Sources { get; set; } = new();

    public List<StewardGroupSummaryDTO> Groups { get; set; } = new();
}

/// <summary>A review group with everything the group page shows.</summary>
public class StewardGroupDTO
{
    public string GroupID { get; set; } = default!;

    /// <summary>A hash of the group as the steward sees it: its customers, their records and the decisions on them.
    /// A decision sends it back, so the server can refuse a decision made on a group that has changed.</summary>
    public string GroupHash { get; set; } = default!;

    public int RunID { get; set; }
    public DateTime? RunFinishedUtc { get; set; }

    /// <summary>Largest customer first.</summary>
    public List<StewardGroupCustomerDTO> Customers { get; set; } = new();

    /// <summary>For each two customers with queued pairs between them: the strongest link.</summary>
    public List<StewardGroupLinkDTO> Links { get; set; } = new();

    /// <summary>Decisions recorded on the group's pairs since the last resolve.</summary>
    public List<StewardGroupDecisionDTO> Decisions { get; set; } = new();

    /// <summary>Standing decisions about people that touch the group's customers, oldest first.</summary>
    public List<StewardGroupBatchDTO> Batches { get; set; } = new();
}

/// <summary>One standing decision about people (one steward action), as it touches a group.</summary>
public class StewardGroupBatchDTO
{
    public string BatchID { get; set; } = default!;
    public string Actor { get; set; } = default!;
    public DateTime AtUtc { get; set; }

    /// <summary>True when the last update did not read the decision (it was made later), so it applies at the next one.</summary>
    public bool Waiting { get; set; }

    /// <summary>True when the last update read the decision but did not apply it: an older decision contradicts it
    /// (<see cref="Conflict"/>), or its customers' records are gone.</summary>
    public bool HeldBack { get; set; }

    public bool Conflict { get; set; }

    /// <summary>The customers of each person, as the steward put them (customer numbers of that moment).</summary>
    public List<List<string>> Persons { get; set; } = new();

    /// <summary>Customers the steward was not sure about.</summary>
    public List<string> NotSure { get; set; } = new();

    /// <summary>How many values the steward chose.</summary>
    public int Values { get; set; }

    public string? Note { get; set; }
}

/// <summary>
/// A steward's decision on a review group: which customers are one person, and which value each person keeps where its
/// customers differ. A customer in no person is "not sure" and stays as it is. The people of one decision are all
/// different people.
/// </summary>
public class StewardGroupDecisionRequestDTO
{
    /// <summary>The <see cref="StewardGroupDTO.GroupHash"/> the steward saw. The server refuses the decision when the
    /// group has changed since.</summary>
    public string GroupHash { get; set; } = default!;

    public List<StewardPersonDTO> Persons { get; set; } = new();

    public string? Note { get; set; }
}

public class StewardPersonDTO
{
    /// <summary>The customers that are this person.</summary>
    public List<string> Customers { get; set; } = new();

    /// <summary>For a field where the person's customers differ: the customer whose value the person keeps. The field
    /// names are the golden attribute types (full_name, phone, national_id, email, city). A field not named here is
    /// left to the engine.</summary>
    public Dictionary<string, string> ValueFrom { get; set; } = new();
}

public class StewardGroupDecisionResultDTO
{
    public string BatchID { get; set; } = default!;
    public int Persons { get; set; }
    public int Records { get; set; }
    public int Values { get; set; }
}

public class StewardGroupCustomerDTO
{
    public string ID { get; set; } = default!;

    /// <summary>For each field with a value (full_name, phone, national_id, email, city): a key that is equal when two
    /// customers of this response have the same value. It tells which values differ when they are shown masked, and
    /// says nothing about the value itself.</summary>
    public Dictionary<string, string> ValueKeys { get; set; } = new();

    public string? FullName { get; set; }
    public string? Phone { get; set; }
    public string? IDNumber { get; set; }
    public string? Email { get; set; }
    public string? City { get; set; }

    /// <summary>Live records of this customer.</summary>
    public int RecordCount { get; set; }

    /// <summary>The records, up to a limit; queued records first.</summary>
    public List<StewardCaseRecordDTO> Records { get; set; } = new();

    /// <summary>The customer has no staged values yet (made by hand since the last resolve).</summary>
    public bool AwaitingResolve { get; set; }
}

/// <summary>The strongest queued pair between two customers of a group, and what its two records share.</summary>
public class StewardGroupLinkDTO
{
    public string CustomerA { get; set; } = default!;
    public string CustomerB { get; set; } = default!;
    public float Score { get; set; }

    /// <summary>Queued record pairs between the two customers.</summary>
    public int Pairs { get; set; }

    /// <summary>The strongest pair's key and its two records.</summary>
    public string PairKey { get; set; } = default!;
    public string RecordA { get; set; } = default!;
    public string RecordB { get; set; } = default!;

    /// <summary>What the strongest pair's two records share: "phone", "national-id", "name", "email", "city".</summary>
    public List<string> Shared { get; set; } = new();

    /// <summary>Where the two records differ although both have a value: the same keys as <see cref="Shared"/>.</summary>
    public List<string> Differ { get; set; } = new();
}

public class StewardGroupDecisionDTO
{
    public string PairKey { get; set; } = default!;
    public string Kind { get; set; } = default!;
    public string Actor { get; set; } = default!;
    public DateTime AtUtc { get; set; }
}
