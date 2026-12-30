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
