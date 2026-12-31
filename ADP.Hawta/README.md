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
names it by that id can fail. With `/` it always does. So the pump does not write such a document: the row fails with
an error and sends none of its documents, and the other rows go on. For an id with text from a source, such as a part
number, use `CosmosDocumentId.From(text)` in the mapping. It puts a `|` for each of these characters. Code that reads the
document by its id must use the same function.

- **Fix the mapping before the upgrade, or with it.** A document that already has such an id stays as it is until its row
  changes. Then the row is refused, and the document keeps its old values.
- **A row that failed 5 times has stopped.** After the mapping is fixed, call `SnapshotStore.ResetReplicationFailures`.
- **A document that already has a `/` in its id** needs two steps. Delete it in another way, for example with a stored
  procedure that deletes by the document's `_self` link. Then clear the row's `_ReplicationStamp`: it still names the old
  id, and the pump sends the new document only after that delete succeeds. When the client does not send in bulk, the
  delete gets a 404, which counts as done, so the old document stays with no error.

- [Engineering Explorer](Explorer/README.md): an interactive overview, eight
  mechanisms and thirty illustrative scenarios with public source evidence and
  editable change briefs. Run locally without building the .NET library.
- `Hawta/`: the library implementation.
- `Hawta.Hosting/`: the package `ShiftSoftware.ADP.Hawta.Hosting`, which runs a
  loop inside an app: `AddHawtaHost<TEstate>`. It reads the settings (they are
  listed on `HawtaHostSettings`), waits for the publish place, starts and stops
  the loop, and writes the log lines. The app writes only its `IHawtaEstate`: its
  sources and its Cosmos account. One app may run several hosts. For a health
  page, the app's services have one `HawtaHostStatus` for each host.
- `Hawta.Tests/` and `Hawta.Hosting.Tests/`: the tests. From the repository root,
  run `dotnet test ADP.Hawta/Hawta.Tests` and
  `dotnet test ADP.Hawta/Hawta.Hosting.Tests`.
