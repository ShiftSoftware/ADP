# ADP.Hawta

**Hawta** is said **HOW-tuh**, `/ˈhaʊtʌ/`: "how", then a short "ta", with no pause
between them. [Listen to it](Explorer/hawta-pronunciation.mp3).

Hawta ingests source data into a DuckDB snapshot, reconciles typed rows, builds
serving projections, replicates changes to Cosmos DB, and publishes versioned
Parquet snapshots. Hosts configure source mappings, schedules and ownership.
The agent loop can also copy its own run history (source runs, publish attempts,
loop cycles, per-table pump drains and source read times) to Parquet on a cadence, into a location
of its own, so the history can be read outside the process, and it prunes the
copied rows of earlier days out of its write database once a day; see
`SnapshotRunLog`.

**Document ids.** Cosmos stores a document whose id has a `/`, `\`, `?` or `#`, but a delete, a read or a patch that
names it by that id can fail. With `/` it always does. So the pump does not write such a document: the row stops with
an error, and the other rows go on. For an id with text from a source, such as a part number, use
`CosmosDocumentId.From(text)` in the mapping. It puts a `|` for each of these characters. Code that reads the document
by its id must use the same function. A document that already has a `/` in its id stays until it is deleted in another
way, for example by a stored procedure that deletes by the document's `_self` link.

- [Engineering Explorer](Explorer/README.md): an interactive overview, eight
  mechanisms and thirty illustrative scenarios with public source evidence and
  editable change briefs. Run locally without building the .NET library.
- `Hawta/`: the library implementation.
- `Hawta.Tests/`: library tests. From the repository root, run
  `dotnet test ADP.Hawta/Hawta.Tests`.
