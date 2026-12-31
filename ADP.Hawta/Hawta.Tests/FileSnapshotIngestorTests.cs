using System.Text;
using Xunit;

namespace ShiftSoftware.ADP.Hawta.Tests;

public sealed class FileSnapshotIngestorTests : IDisposable
{
    private readonly TestSnapshot fixture = new();
    private readonly string directory;

    public FileSnapshotIngestorTests()
    {
        directory = Path.Combine(Path.GetTempPath(), "hawta-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        fixture.Dispose();
        try { Directory.Delete(directory, recursive: true); } catch { }
    }

    private string WriteFile(string name, string content, bool bom = false) =>
        WriteBytes(name, new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom).GetBytes(content));

    private string WriteBytes(string name, byte[] content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private FileSnapshotIngestorOptions Options(string path, Action<FileSnapshotIngestorOptionsBuilder>? configure = null)
    {
        var builder = new FileSnapshotIngestorOptionsBuilder();
        configure?.Invoke(builder);

        return new FileSnapshotIngestorOptions
        {
            Table = fixture.Table,
            FilePath = path,
            Csv = builder.Csv ?? new CsvReadOptions(),
            SelectSql = builder.SelectSql,
            LogicalKey = FileLogicalKey.Single("Code"),
            MergeOptions = new SnapshotMergeOptions { Source = "test-file", DeletesEnabled = true },
        };
    }

    private sealed class FileSnapshotIngestorOptionsBuilder
    {
        public CsvReadOptions? Csv;
        public string? SelectSql;
    }

    [Fact]
    public void CsvWithHeader_InsertsTypedRows()
    {
        var path = WriteFile("widgets.csv", "Code,Quantity\nA,1\nB,2\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(2, result.RowsInserted);
        // The all-varchar CSV value became a typed INTEGER at the staging insert.
        Assert.Equal(1, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'A'"));
    }

    [Fact]
    public void Utf8Bom_DoesNotPolluteFirstHeaderName()
    {
        // SSC/JPM/NonJPM all carry a UTF-8 BOM; the first header column must still bind by name.
        var path = WriteFile("bom.csv", "Code,Quantity\nA,1\n", bom: true);

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal("A", fixture.Scalar<string>("SELECT \"Code\" FROM data.\"Widget\""));
    }

    [Fact]
    public void SemicolonDelimiter_HeadersWithSpaces_ProjectionRenames()
    {
        var path = WriteFile("parts.csv", "Part No;Qty On Hand\nX1;5\nX2;7\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
        {
            b.Csv = new CsvReadOptions { Delimiter = ";" };
            b.SelectSql = """SELECT "Part No" AS "Code", "Qty On Hand" AS "Quantity" FROM {source}""";
        }));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(7, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'X2'"));
    }

    /// <summary>DuckDB looks at 20,480 rows when it guesses the quote character.</summary>
    private static string RowsBeyondTheSample() =>
        "Code,Quantity\n" + string.Concat(Enumerable.Range(0, 25_000).Select(i => $"R{i},{i}\n"));

    [Fact]
    public void FirstQuoteFarDownTheFile_IsStillReadAsAQuote()
    {
        var path = WriteFile("late-quote.csv",
            RowsBeyondTheSample() + "\"late, with a comma\",1\n\"late \"\"quoted\"\" word\",2\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(25_002, result.RowsInserted);
        Assert.Equal(1, fixture.Scalar<int>(
            "SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"Code\" = 'late, with a comma'"));
        Assert.Equal(2, fixture.Scalar<int>(
            "SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"Code\" = 'late \"quoted\" word'"));
    }

    [Fact]
    public void FirstQuoteFarDownTheFile_NeverStaysInsideTheValue()
    {
        // Without a delimiter inside the quotes a wrong guess does not fail: it changes the value.
        var path = WriteFile("late-plain-quote.csv", RowsBeyondTheSample() + "\"late\",1\n");

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(1, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\" WHERE \"Code\" = 'late'"));
        Assert.Equal(0, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\" WHERE contains(\"Code\", '\"')"));
    }

    [Fact]
    public void FeedThatNeverQuotes_KeepsAValueThatBeginsWithAQuoteCharacter()
    {
        var path = WriteFile("no-quoting.csv", "Code,Quantity\n\"open,1\nB,2\n");

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b => b.Csv = new CsvReadOptions { Quote = "" }));

        Assert.Equal(1, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"Code\" = '\"open'"));
    }

    [Fact]
    public void HeaderlessCsv_UsesConfiguredColumnNames()
    {
        var path = WriteFile("stock.csv", "P100,3\nP200,4\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
            b.Csv = new CsvReadOptions { HasHeader = false, ColumnNames = ["Code", "Quantity"] }));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(3, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'P100'"));
    }

    /// <summary>
    /// The last lines have more columns than the others. Left alone, DuckDB takes them for the whole table: the
    /// lines before them are gone, without an error.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 30)]
    [InlineData(true, 1)]
    [InlineData(true, 30)]
    [InlineData(false, 1, false)]
    public void CsvReadByPosition_WithLongLastLines_FailsInsteadOfLosingTheOtherLines(bool hasHeader, int longLines, bool names = true)
    {
        var good = string.Concat(Enumerable.Range(0, 1000).Select(i => $"P{i},{i}\n"));
        var path = WriteFile("long-tail.csv",
            (hasHeader ? "Part,Number\n" : "") + good + string.Concat(Enumerable.Range(0, longLines).Select(i => $"L{i},1,x,y\n")));

        var failure = Assert.ThrowsAny<Exception>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
        {
            b.Csv = new CsvReadOptions { HasHeader = hasHeader, ColumnNames = names ? ["Code", "Quantity"] : null };
            if (!names)
                b.SelectSql = "SELECT column0 AS \"Code\", column1 AS \"Quantity\" FROM {source}";
        })));

        Assert.Contains("CSV", failure.Message);
        Assert.Equal(0, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\""));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "\n")]
    [InlineData(false, "\r\n\r\n")]
    [InlineData(true, "")]
    [InlineData(true, "\n")]
    [InlineData(true, "\r\n\r\n")]
    public void CsvReadByPosition_WithBlankLinesOnTop_ReadsEveryLine_AndNotTheHeader(bool hasHeader, string top)
    {
        var lineEnd = top.Contains('\r') ? "\r\n" : "\n";
        foreach (var bom in new[] { false, true })
        {
            var path = WriteFile($"blank-top-{bom}.csv",
                top + (hasHeader ? "Part,Number" + lineEnd : "") + $"P100,3{lineEnd}P200,4{lineEnd}", bom);

            FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
                b.Csv = new CsvReadOptions { HasHeader = hasHeader, ColumnNames = ["Code", "Quantity"] }));

            Assert.Equal("P100=3,P200=4", fixture.Scalar<string>(
                "SELECT string_agg(\"Code\" || '=' || \"Quantity\", ',' ORDER BY \"Code\") FROM data.\"Widget\" WHERE NOT \"_Deleted\""));
        }
    }

    /// <summary>Left alone, DuckDB takes '#' for the start of a comment as soon as one such line looks odd.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ARowThatBeginsWithAHash_IsARow(bool hasHeader, bool names)
    {
        var good = string.Concat(Enumerable.Range(0, 1000).Select(i => $"P{i},{i}\n"));
        var options = new CsvReadOptions { HasHeader = hasHeader, ColumnNames = names ? ["Code", "Quantity"] : null };
        var path = WriteFile("hash.csv", (hasHeader ? "Code,Quantity\n" : "") + good + "#12-A,5\n");
        FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b => b.Csv = options));
        Assert.Equal(5, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"Code\" = '#12-A'"));

        // The value is no number: the run fails, and nobody deletes the row that is there.
        WriteFile("hash.csv", (hasHeader ? "Code,Quantity\n" : "") + good + "#12-A,n/a\n");
        Assert.ThrowsAny<Exception>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b => b.Csv = options)));
        Assert.Equal(1001, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\" WHERE NOT \"_Deleted\""));
    }

    [Theory]
    [InlineData(false, "P0,0\n")]
    [InlineData(false, "\nP0,0\n")]
    [InlineData(true, "Part,Number\nP0,0,note\n")]
    public void CsvReadByPosition_WithNullPadding_StillTakesLongerLinesUnderAShortFirstOne(bool hasHeader, string top)
    {
        var path = WriteFile("padded.csv", top + string.Concat(Enumerable.Range(1, 100).Select(i => $"P{i},{i},note\n")));

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b => b.Csv = new CsvReadOptions
        {
            HasHeader = hasHeader,
            NullPadding = true,
            ColumnNames = hasHeader ? ["Code", "Quantity"] : ["Code", "Quantity", "Note"],
        }));

        Assert.Equal(101, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\""));
    }

    [Fact]
    public void AHeaderUnderAnEmptyLine_WithNullPadding_IsNotARow()
    {
        var path = WriteFile("padded.csv", "\nCode,Quantity\n" + string.Concat(Enumerable.Range(1, 100).Select(i => $"P{i},{i}\n")));

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b => b.Csv = new CsvReadOptions { NullPadding = true }));

        Assert.Equal(100, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\""));
    }

    [Fact]
    public void AReaderMadeBeforeTheFileExists_FailsInsteadOfLosingLines()
    {
        var path = Path.Combine(directory, "later.csv");
        var reader = FileSnapshotIngestor.CsvReaderSql(path, new CsvReadOptions { HasHeader = false, ColumnNames = ["Code", "Quantity"] });
        WriteFile("later.csv", string.Concat(Enumerable.Range(0, 1000).Select(i => $"P{i},{i}\n")) + "L1,1,x,y\n");

        Assert.ThrowsAny<Exception>(() => fixture.Scalar<int>($"SELECT count(*) FROM {reader}"));
    }

    [Fact]
    public void ALockedFile_ThatIsReadByPosition_IsRecordedAsAFailedRun()
    {
        var path = WriteFile("locked.csv", "P100,3\n");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<Exception>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
                b.Csv = new CsvReadOptions { HasHeader = false, ColumnNames = ["Code", "Quantity"] })));
        }

        Assert.StartsWith("Failed", fixture.Scalar<string>("SELECT \"Status\" FROM meta.\"SyncRuns\""));
    }

    [Fact]
    public void CsvReadByPosition_MayHaveMoreColumnsThanNames()
    {
        var path = WriteFile("wide.csv", "Part,Number,Note\nP100,3,a\nP200,4,b\n");

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path, b =>
            b.Csv = new CsvReadOptions { ColumnNames = ["Code", "Quantity"] }));

        Assert.Equal(7, fixture.Scalar<int>("SELECT sum(\"Quantity\")::INTEGER FROM data.\"Widget\""));
    }

    [Fact]
    public void Parquet_AutoDetectedByExtension_Ingests()
    {
        var path = Path.Combine(directory, "widgets.parquet");
        fixture.Store.Execute(
            $"""
            COPY (SELECT * FROM (VALUES ('A', 1), ('B', 2)) AS t("Code", "Quantity"))
            TO '{path.Replace("'", "''")}' (FORMAT parquet)
            """);

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(2, result.RowsInserted);
    }

    [Fact]
    public void CsvThenTypedParquet_SameValues_MergeSeesNoChanges()
    {
        // The cutover contract: a source flipping CSV → parquet with value-identical content
        // must not produce a spurious diff. The hash is computed on the TYPED staging columns,
        // so '1' (csv text) and 1 (parquet INTEGER) canonicalize identically.
        var csv = WriteFile("widgets.csv", "Code,Quantity\nA,1\nB,2\n");
        FileSnapshotIngestor.Ingest(fixture.Store, Options(csv));

        var parquet = Path.Combine(directory, "widgets.parquet");
        fixture.Store.Execute(
            $"""
            COPY (SELECT * FROM (VALUES ('A', 1), ('B', 2)) AS t("Code", "Quantity"))
            TO '{parquet.Replace("'", "''")}' (FORMAT parquet)
            """);

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(parquet));

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(0, result.RowsInserted);
        Assert.Equal(0, result.RowsUpdated);
        Assert.Equal(0, result.RowsTombstoned);
    }

    [Fact]
    public void MissingFile_SkipsWithRunRecord_TouchesNothing()
    {
        fixture.Merge([("A", "A", 1), ("B", "B", 2)]);

        var result = FileSnapshotIngestor.Ingest(fixture.Store,
            Options(Path.Combine(directory, "renamed-away.csv")));

        Assert.Equal(SnapshotMergeStatus.SkippedSourceAbsent, result.Status);
        Assert.False(result.Succeeded);
        // Absence ≠ empty universe: nothing tombstoned, nothing changed.
        Assert.Equal(2, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\" WHERE \"_Deleted\" = false"));
        Assert.Equal(1, fixture.Scalar<int>(
            "SELECT count(*) FROM meta.SyncRuns WHERE \"Status\" = 'Skipped:SourceAbsent' AND \"Source\" = 'test-file'"));
    }

    [Fact]
    public void BlankKeys_FailInvalidStagingRows()
    {
        var path = WriteFile("blank-key.csv", "Code,Quantity\nA,1\n,2\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(SnapshotMergeStatus.FailedInvalidStagingRows, result.Status);
        Assert.Equal(0, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\""));
    }

    [Fact]
    public void DuplicateKeys_FailDuplicateStagingKeys()
    {
        var path = WriteFile("dupes.csv", "Code,Quantity\nA,1\nA,2\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(SnapshotMergeStatus.FailedDuplicateStagingKeys, result.Status);
    }

    [Fact]
    public void OccurrenceIdentityInfersItsOperationalKind_WithoutPublicRowSourceMetadata()
    {
        var table = new SnapshotTableDefinition("RepeatedPart",
        [
            new SnapshotColumn("PartNumber", "VARCHAR"),
            new SnapshotColumn("SourceRowOrdinal", "BIGINT"),
            new SnapshotColumn("Description", "VARCHAR"),
        ]);
        fixture.Store.EnsureTable(table);
        var path = WriteFile("repeated-parts.csv",
            "PartNumber,Description\nP1,first\nP1,second\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, new FileSnapshotIngestorOptions
        {
            Table = table,
            FilePath = path,
            OccurrenceRowIdentity = new FileOccurrenceRowIdentity(
                "SourceRowOrdinal", new FileLogicalKeyPart("PartNumber")),
            // This is the pre-source-version call shape: no RecordIdentityKind initializer.
            MergeOptions = new SnapshotMergeOptions { Source = "repeated-parts", DeletesEnabled = true },
        });

        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(2, fixture.Scalar<int>(
            "SELECT count(*) FROM data.\"RepeatedPart\" " +
            "WHERE \"_ChangeSequence\" > 0 AND \"_ChangeRecordedAt\" IS NOT NULL"));
        Assert.Equal(0, fixture.Scalar<int>(
            "SELECT count(*) FROM information_schema.columns " +
            "WHERE table_schema = 'data' AND table_name = 'RepeatedPart' " +
            "AND column_name IN ('_SourceKey', '_SourceRecordId', '_SourceRecordIdentityKind')"));
    }

    [Fact]
    public void FileRowNumber_MakesFirstInFileWinsDedupDeterministic()
    {
        // The JPM shape: duplicate keys collapse at ingest, first occurrence supplies the values.
        var path = WriteFile("dupes.csv", "Code,Quantity\nA,1\nB,7\nA,2\nA,3\n");

        var options = new FileSnapshotIngestorOptions
        {
            Table = fixture.Table,
            FilePath = path,
            IncludeFileRowNumber = true,
            SelectSql = """
                SELECT "Code", "Quantity" FROM {source}
                QUALIFY row_number() OVER (PARTITION BY "Code" ORDER BY "hawta$file_row_number") = 1
                """,
            PrimaryKeyColumn = "Code",
            MergeOptions = new SnapshotMergeOptions { Source = "test-file", DeletesEnabled = true },
        };

        var result = FileSnapshotIngestor.Ingest(fixture.Store, options);

        Assert.Equal(2, result.RowsInserted);
        Assert.Equal(1, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'A'"));

        // Re-ingesting the same file is not a change — the winner is stable.
        var again = FileSnapshotIngestor.Ingest(fixture.Store, options);
        Assert.Equal(0, again.RowsUpdated);
    }

    [Fact]
    public void KeysAreTrimmed()
    {
        var path = WriteFile("padded.csv", "Code,Quantity\n\"  A  \",1\n");

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal("A", fixture.Scalar<string>("SELECT \"_PrimaryKey\" FROM data.\"Widget\""));
    }

    [Fact]
    public void KeysAreTrimmed_OfAllWhitespace_LikeTheCSharpIngestors()
    {
        // DuckDB's bare trim() strips spaces only; the key contract strips the same
        // whitespace class as SqlViewSnapshotIngestor's C# Trim() — and a whitespace-ONLY
        // key must canonicalize to NULL (loud), not survive as "\t".
        var path = WriteFile("tabbed.csv", "Code,Quantity\n\"\tA\t\",1\n");

        FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal("A", fixture.Scalar<string>("SELECT \"_PrimaryKey\" FROM data.\"Widget\""));

        var blankPath = WriteFile("tab-only-key.csv", "Code,Quantity\n\"\t\",1\n");
        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(blankPath));
        Assert.Equal(SnapshotMergeStatus.FailedInvalidStagingRows, result.Status);
    }

    [Fact]
    public void EmptyReadableFile_SkipsSourceEmpty_TouchesNothing()
    {
        // The review-confirmed blocker: a present-but-empty file (the mid-upload SMB window)
        // must never read as "delete everything" — especially on families below the
        // guardrail's absolute floor.
        fixture.Merge([("A", "A", 1), ("B", "B", 2)]);

        foreach (var content in new[] { "", "Code,Quantity\n" })    // 0-byte AND header-only
        {
            var path = WriteFile("mid-upload.csv", content);
            var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

            Assert.Equal(SnapshotMergeStatus.SkippedSourceEmpty, result.Status);
            Assert.Equal(2, fixture.Scalar<int>("SELECT count(*) FROM data.\"Widget\" WHERE \"_Deleted\" = false"));
        }

        Assert.Equal(2, fixture.Scalar<int>(
            "SELECT count(*) FROM meta.SyncRuns WHERE \"Status\" = 'Skipped:SourceEmpty'"));
    }

    [Fact]
    public void EmptyFile_WithForceDeletes_IsTheIntentionalPurgePath()
    {
        fixture.Merge([("A", "A", 1), ("B", "B", 2)]);

        var path = WriteFile("purge.csv", "Code,Quantity\n");
        var result = FileSnapshotIngestor.Ingest(fixture.Store, new FileSnapshotIngestorOptions
        {
            Table = fixture.Table,
            FilePath = path,
            PrimaryKeyColumn = "Code",
            MergeOptions = new SnapshotMergeOptions
            {
                Source = "test-file", DeletesEnabled = true, ForceDeletes = true,
            },
        });

        Assert.Equal(SnapshotMergeStatus.Succeeded, result.Status);
        Assert.Equal(2, result.RowsTombstoned);
    }

    [Fact]
    public void BracketedFilename_ReadsTheLiteralFile_NotAGlobMatch()
    {
        // DuckDB paths are glob patterns; File.Exists tests the literal. Unescaped,
        // "data[1].csv" would silently read the SIBLING data1.csv.
        WriteFile("data1.csv", "Code,Quantity\nWRONG,9\nWRONG2,9\nWRONG3,9\n");
        var path = WriteFile("data[1].csv", "Code,Quantity\nRIGHT,1\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, Options(path));

        Assert.Equal(1, result.RowsInserted);
        Assert.Equal("RIGHT", fixture.Scalar<string>("SELECT \"Code\" FROM data.\"Widget\""));
    }

    [Fact]
    public void SourceFileCarryingTheSynthesizedColumnName_IsRejectedLoudly()
    {
        var path = WriteFile("shadow.csv", "hawta$file_row_number,Code,Quantity\n77,A,1\n");

        Assert.Throws<ArgumentException>(() => FileSnapshotIngestor.Ingest(fixture.Store,
            new FileSnapshotIngestorOptions
            {
                Table = fixture.Table,
                FilePath = path,
                IncludeFileRowNumber = true,
                PrimaryKeyColumn = "Code",
                MergeOptions = new SnapshotMergeOptions { Source = "test-file", DeletesEnabled = true },
            }));
    }

    [Fact]
    public void FirstAggregate_KeepsNullFromTheFirstRow_ThePinnedDedupSemantics()
    {
        // The JPM/NonJPM contract "first row supplies all scalars" relies on DuckDB's
        // first() NOT skipping NULLs. Pin it through the real aggregate shape so an engine
        // upgrade that changes first()'s NULL handling fails here, not in production diffs.
        var path = WriteFile("null-first.csv", "Code,Quantity\nA,\nA,5\nB,7\n");

        var result = FileSnapshotIngestor.Ingest(fixture.Store, new FileSnapshotIngestorOptions
        {
            Table = fixture.Table,
            FilePath = path,
            IncludeFileRowNumber = true,
            SelectSql = """
                SELECT trim("Code") AS "Code",
                       first("Quantity" ORDER BY "hawta$file_row_number") AS "Quantity"
                FROM {source}
                GROUP BY trim("Code")
                """,
            PrimaryKeyColumn = "Code",
            MergeOptions = new SnapshotMergeOptions { Source = "test-file", DeletesEnabled = true },
        });

        Assert.Equal(2, result.RowsInserted);
        Assert.Null(fixture.ScalarOrNull("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'A'"));
        Assert.Equal(7, fixture.Scalar<int>("SELECT \"Quantity\" FROM data.\"Widget\" WHERE \"_PrimaryKey\" = 'B'"));
    }

    [Fact]
    public void UnreadableFile_RecordsFailedRunAndThrows()
    {
        // File.Exists passes but the read fails — the torn-upload / share-glitch class.
        var path = WriteBytes("torn.parquet", Encoding.ASCII.GetBytes("this is not a parquet file"));

        Assert.ThrowsAny<Exception>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path)));

        Assert.Equal(1, fixture.Scalar<int>(
            "SELECT count(*) FROM meta.SyncRuns WHERE \"Status\" = 'Failed:Exception' AND \"Source\" = 'test-file'"));
    }

    [Fact]
    public void MissingSourceColumn_RecordsFailedRunAndThrows()
    {
        var path = WriteFile("narrow.csv", "Code\nA\n");

        Assert.ThrowsAny<Exception>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path)));

        Assert.Equal(1, fixture.Scalar<int>(
            "SELECT count(*) FROM meta.SyncRuns WHERE \"Status\" = 'Failed:Exception'"));
    }

    [Fact]
    public void SelectSqlWithoutPlaceholder_Throws()
    {
        var path = WriteFile("widgets.csv", "Code,Quantity\nA,1\n");

        Assert.Throws<ArgumentException>(() => FileSnapshotIngestor.Ingest(fixture.Store,
            Options(path, b => b.SelectSql = "SELECT * FROM somewhere_else")));
    }

    [Fact]
    public void UnknownExtension_WithoutExplicitFormat_Throws()
    {
        var path = WriteFile("widgets.dat", "Code,Quantity\nA,1\n");

        Assert.Throws<ArgumentException>(() => FileSnapshotIngestor.Ingest(fixture.Store, Options(path)));
    }
}
