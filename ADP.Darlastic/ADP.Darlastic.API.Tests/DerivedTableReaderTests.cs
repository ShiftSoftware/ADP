using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Darlastic.API.Controllers;
using ShiftSoftware.ADP.Darlastic.API.Extensions;
using ShiftSoftware.ADP.Darlastic.Data.Entities;
using ShiftSoftware.ADP.Darlastic.Data.Extensions;
using ShiftSoftware.ADP.Darlastic.Engine;
using ShiftSoftware.ShiftEntity.Core.Pii;
using ShiftSoftware.ShiftEntity.EFCore;
using Xunit;

namespace ShiftSoftware.ADP.Darlastic.API.Tests;

/// <summary>
/// A resolve writes only the derived rows that differ, so a row's <c>RunID</c> is the run that last wrote it. The
/// readers that show "the run" read the latest finished run instead, and the per-run values a run did not change
/// can be kept for it. Values are synthetic.
/// </summary>
public class DerivedTableReaderTests
{
    private static RealRecord Rec(string sys, string id, int idx) =>
        new(idx, sys, id, "Synth Person", Norm.Name("Synth Person"), ["7000000101"], [], null, null);

    [Fact]
    public async Task TheStewardQueue_SaysTheLatestRun_ThoughItsRowsWereWrittenEarlier()
    {
        using var registry = new Registry();
        await registry.SeedAsync(rowRun: 3, finishedRuns: [3, 4, 5]);
        registry.Db.Add(new ResolveRun { RunID = 6, StartedUtc = new DateTime(2026, 1, 6) });   // started, not finished
        await registry.Db.SaveChangesAsync();

        var controller = registry.With(new StewardQueueController(registry.Db, Options.Create(new DarlasticApiOptions()),
            registry.Masker, Options.Create(new PiiOptions())));
        var page = Assert.IsType<OkObjectResult>((await controller.Get()).Result);
        var cases = ((ShiftSoftware.ADP.Darlastic.Shared.DTOs.Steward.StewardQueuePageDTO)page.Value!).Cases;

        Assert.NotEmpty(cases);
        Assert.All(cases, c => Assert.Equal(5, c.RunID));
    }

    [Fact]
    public async Task TheCaseBrowserSummary_SaysTheLatestRun_AndNoRunWithoutCounts()
    {
        using var registry = new Registry();
        await registry.SeedAsync(rowRun: 2, finishedRuns: [2, 7]);
        var controller = registry.With(new CaseBrowserController(registry.Db, Options.Create(new DarlasticApiOptions()),
            registry.Masker, Options.Create(new PiiOptions())));
        Assert.Equal(7, (await controller.Summary(CancellationToken.None)).Value!.RunID);

        registry.Db.RemoveRange(await registry.Db.Set<CaseCategoryCount>().ToListAsync());
        await registry.Db.SaveChangesAsync();
        Assert.Equal(0, (await controller.Summary(CancellationToken.None)).Value!.RunID);
    }

    [Fact]
    public async Task AfterARunThatChangedNothing_ThePreviousRunsValuesAreKept_AndOnlyThose()
    {
        using var registry = new Registry();
        await registry.SeedAsync(rowRun: 1, finishedRuns: [1]);
        var cache = new RegistryRunCache();
        var options = Options.Create(new DarlasticApiOptions { SummaryPerRun = true });

        var first = await cache.GetAsync(registry.Db, SummaryCounts.CacheName, SummaryCounts.CountAsync, CancellationToken.None);

        // Run 2 finishes and changed nothing: the warm-up keeps run 1's counts for it, without counting.
        await registry.FinishAsync(2);
        var notes = await new RegistryRunWarmup(registry.Db, options, cache).WarmAsync(latestRunChangedNothing: true);
        Assert.Contains(notes, n => n.StartsWith("kept from the previous run: 1 values", StringComparison.Ordinal));
        Assert.Same(first, await cache.GetAsync<SummaryCounts>(registry.Db, SummaryCounts.CacheName, (_, _) => throw new InvalidOperationException("counted again"), CancellationToken.None));

        // Run 3 finishes, run 4 too: values held for run 2 are not run 3's, so run 4's are read again.
        await registry.FinishAsync(3);
        await registry.FinishAsync(4);
        await new RegistryRunWarmup(registry.Db, options, cache).WarmAsync(latestRunChangedNothing: true);
        var fourth = await cache.GetAsync(registry.Db, SummaryCounts.CacheName, SummaryCounts.CountAsync, CancellationToken.None);
        Assert.NotSame(first, fourth);

        // Without the host's word, a new run reads its values again.
        await registry.FinishAsync(5);
        await new RegistryRunWarmup(registry.Db, options, cache).WarmAsync();
        Assert.NotSame(fourth, await cache.GetAsync(registry.Db, SummaryCounts.CacheName, SummaryCounts.CountAsync, CancellationToken.None));
    }

    private sealed class Registry : IDisposable
    {
        private readonly ServiceProvider services;
        private readonly IServiceScope scope;

        public Registry()
        {
            var collection = new ServiceCollection();
            var databaseName = Guid.NewGuid().ToString();
            collection.AddDbContext<ShiftDbContext, RegistryTestDbContext>(o => o.UseInMemoryDatabase(databaseName));
            collection.AddSingleton<IModelBuildingContributor>(new DarlasticModelBuildingContributor(schema: null));
            services = collection.BuildServiceProvider();
            scope = services.CreateScope();
        }

        public ShiftDbContext Db => scope.ServiceProvider.GetRequiredService<ShiftDbContext>();

        public IPiiMasker Masker { get; } = new DefaultPiiMasker(Options.Create(new PiiOptions()));

        public T With<T>(T controller) where T : ControllerBase
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = scope.ServiceProvider,
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "steward")], "test")),
                },
            };
            return controller;
        }

        /// <summary>Two queued pairs and their staged records, one category count, all written by run
        /// <paramref name="rowRun"/>; the runs in <paramref name="finishedRuns"/> finished.</summary>
        public async Task SeedAsync(int rowRun, int[] finishedRuns)
        {
            for (int i = 1; i <= 2; i++)
            {
                string id = i.ToString();
                foreach (var (sys, idx) in new[] { ("src-a", i), ("src-b", 100 + i) })
                {
                    Db.Add(new SourceProfile { SourceSystem = sys, SourceRecordId = id, IdentityID = i, ContentHash = "h", FirstRunID = 1, LastChangedRunID = 1 });
                    Db.Add(new StewardRecord { SourceSystem = sys, SourceRecordId = id, RunID = rowRun, Payload = JsonSerializer.Serialize(Rec(sys, id, idx)) });
                }
                Db.Add(new StewardQueueEntry
                {
                    PairKey = $"src-a:{id}~src-b:{id}", RunID = rowRun, Score = 0.85f,
                    SourceSystemA = "src-a", SourceRecordIdA = id, SourceSystemB = "src-b", SourceRecordIdB = id,
                });
            }
            Db.Add(new CaseCategoryCount { Category = nameof(CaseCat.StewardBand), RunID = rowRun, Total = 2, Sampled = 0 });
            foreach (int run in finishedRuns)
                Db.Add(new ResolveRun { RunID = run, StartedUtc = new DateTime(2026, 1, run), FinishedUtc = new DateTime(2026, 1, run) });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task FinishAsync(int run)
        {
            Db.Add(new ResolveRun { RunID = run, StartedUtc = new DateTime(2026, 2, run), FinishedUtc = new DateTime(2026, 2, run) });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public void Dispose()
        {
            scope.Dispose();
            services.Dispose();
        }
    }

    private sealed class RegistryTestDbContext(DbContextOptions<RegistryTestDbContext> options) : ShiftDbContext(options);
}
