namespace ShiftSoftware.ADP.Hawta;

/// <summary>
/// The id of a Cosmos document. Cosmos stores a document whose id has a '/', '\', '?' or '#', but a request that names it
/// by that id can fail: a delete, a read or a patch. With '/' it always does; with the others it depends on the client's
/// mode. So a mapping makes the id with <see cref="From"/>, and the pump refuses to write an id that still has one.
/// </summary>
public static class CosmosDocumentId
{
    private static readonly char[] Restricted = ['/', '\\', '?', '#'];

    /// <summary>
    /// The text with a '|' for each of the four characters. For an id with text from a source, such as a part number:
    /// "265/65 R17" becomes "265|65 R17". Keep the text itself in a field of the document. Two texts that differ only in
    /// these characters get the same id.
    /// </summary>
    public static string From(string text) => string.Join('|', text.Split(Restricted));

    internal static void EnsureAllowed(string? id)
    {
        if (id is not null && id.IndexOfAny(Restricted) is >= 0 and var at)
            throw new InvalidOperationException(
                $"The document id '{id}' has a '{id[at]}'. Cosmos would store the document, but a delete or a read by its id can fail. " +
                $"Make the id with {nameof(CosmosDocumentId)}.{nameof(From)} in the mapping.");
    }
}
