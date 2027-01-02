using Microsoft.Extensions.Configuration;

namespace ShiftSoftware.ADP.Hawta.Hosting;

/// <summary>
/// The names that one host uses. An app that runs several loops adds one host for each, and none of these values may be
/// the same in two of them.
/// </summary>
public sealed class HawtaHostOptions
{
    /// <summary>The configuration section with the loop's settings, for example <c>SnapshotAgent</c>. See <see cref="HawtaHostSettings"/>.</summary>
    public required string Section { get; init; }

    /// <summary>
    /// The section that says how often the loop deletes old published files (<c>CadenceMinutes</c>) and how old they must be
    /// (<c>MinimumAgeMinutes</c>). It is used only while the loop keeps the write gate.
    /// </summary>
    public required string CleanupSection { get; init; }

    /// <summary>The name of the published set, and of the write gate, when <c>SnapshotName</c> is not set.</summary>
    public required string DefaultSnapshotName { get; init; }

    /// <summary>The file name of the write database when <c>WriteDatabasePath</c> is not set. It is put on the machine's own disk.</summary>
    public required string DefaultWriteDatabaseFile { get; init; }

    /// <summary>
    /// Makes the text of an exception for the log, in place of the whole exception. For sources with personal data: the
    /// message of a database error can hold a row of the source. The run log is not changed by this: it still has the message.
    /// It is not used for an error in the settings, in the estate's constructor or in <see cref="IHawtaEstate.Build"/>: no source
    /// is read by then, and the person who corrects it needs the whole text.
    /// It covers only what the host and the loop log: what the estate logs itself is the estate's own.
    /// </summary>
    public Func<Exception, string>? DescribeException { get; init; }

    /// <summary>The folder to publish to when the section names no place. Null, or a null answer: the section must name one.</summary>
    public Func<IConfiguration, string?>? DefaultPublishDirectory { get; init; }
}
