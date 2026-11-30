using System.Net;
using System.Reflection;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Flow;
using ShiftSoftware.ADP.Cases.Data.Repositories;
using ShiftSoftware.ADP.Cases.Shared.DTOs;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using ShiftSoftware.ShiftEntity.Model.Flags;
using Xunit;
using static ShiftSoftware.ADP.Cases.Shared.Tests.TestReports;

namespace ShiftSoftware.ADP.Cases.Shared.Tests;

/// <summary>The distributor reads a dealer's draft but cannot work on it until the dealer sends it in.</summary>
public class CaseDraftTests
{
    [Fact]
    public async Task The_distributor_sees_a_dealers_draft_in_the_list_and_by_id()
    {
        await using var host = await Host.CreateAsync();
        using var scope = host.As(isDistributor: true);
        var reports = scope.Reports();

        Assert.Contains(host.DraftID, (await reports.GetIQueryable(null, null, false, false)).Select(x => x.ID));
        Assert.Equal(Status.Draft, (await reports.FindAsync(host.DraftID, null, false, false))!.Status);
    }

    [Fact]
    public async Task The_distributor_cannot_change_delete_act_on_or_note_a_draft_or_raise_one()
    {
        await using var host = await Host.CreateAsync();

        await host.RefusedAsync(HttpStatusCode.BadRequest, "still the dealer's draft", async reports =>
        {
            var draft = (await reports.FindAsync(host.DraftID, null, false, false))!;
            await reports.UpsertAsync(draft, new ReportDTO { Status = Status.Draft, Text = "changed" }, ActionTypes.Update, null, null, false, false);
        });
        await host.RefusedAsync(HttpStatusCode.Forbidden, "Only the dealer can delete it", async reports =>
            await reports.DeleteAsync((await reports.FindAsync(host.DraftID, null, false, false))!, null, false, false));
        await host.RefusedAsync(HttpStatusCode.BadRequest, null, reports => reports.ApplyActionAsync(host.DraftID, Trigger.Approve, null));
        await host.RefusedAsync(HttpStatusCode.Forbidden, "cannot add a note", reports => reports.AddNoteAsync(host.DraftID, "a note"));
        await host.RefusedAsync(HttpStatusCode.BadRequest, "Only a dealer can save", reports =>
            reports.UpsertAsync(new Report(), new ReportDTO { Status = Status.Draft }, ActionTypes.Insert, null, null, false, false).AsTask());

        using var scope = host.As(isDistributor: false);
        var stored = await scope.Db().Set<Report>().Include(x => x.StatusHistory).SingleAsync();
        Assert.Equal((Status.Draft, "draft", false, 1), (stored.Status!.Value, stored.Text!, stored.IsDeleted, stored.StatusHistory.Count));
    }

    internal sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider provider;

        private Host(ServiceProvider provider) => this.provider = provider;

        public long DraftID { get; private set; }

        public static async Task<Host> CreateAsync(Action<IServiceCollection>? configure = null)
        {
            var name = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            configure?.Invoke(services);
            services.AddDbContext<ShiftDbContext, ReportsDb>(o => o.UseInMemoryDatabase(name));
            services.AddSingleton<ICurrentUserProvider, Pat>();
            services.AddScoped<IdentityClaimProvider>();
            services.AddSingleton(DispatchProxy.Create<IDefaultDataLevelAccess, EveryRow>());
            services.AddSingleton<IHashIdService>(new HashIdService(Options.Create(new ShiftEntityOptions())));
            services.AddScoped<Side>();
            services.AddScoped(x => new ReportRepository((ReportsDb)x.GetRequiredService<ShiftDbContext>(), x.GetRequiredService<Side>()));

            var host = new Host(services.BuildServiceProvider());

            using var scope = host.As(isDistributor: false);
            var draft = new Report { CompanyID = 1, Number = 1, Status = Status.Draft, Text = "draft" };
            draft.StatusHistory.Add(new Line { ToStatus = Status.Draft });
            scope.Db().Add(draft);
            await scope.Db().SaveChangesAsync();
            host.DraftID = draft.ID;

            return host;
        }

        public IServiceScope As(bool isDistributor)
        {
            var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<Side>().IsDistributor = isDistributor;
            return scope;
        }

        public async Task RefusedAsync(HttpStatusCode status, string? message, Func<ReportRepository, Task> attempt)
        {
            using var scope = As(isDistributor: true);
            var reports = scope.Reports();

            var refused = await Assert.ThrowsAsync<ShiftEntityException>(() => attempt(reports));
            Assert.Equal((int)status, refused.HttpStatusCode);
            if (message is not null)
                Assert.Contains(message, refused.Message.Body);

            await reports.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    public class Report : ShiftEntity<Report>, ICase<Status>, ICaseWithHistory<Line>, IEntityHasCompany<Report>
    {
        public Status? Status { get; set; }
        public long? CompanyID { get; set; }
        public long Number { get; set; }
        public string? Text { get; set; }
        public ICollection<Line> StatusHistory { get; set; } = new List<Line>();
        public string GetCaseIdentifier() => Number.ToString();
    }

    public class Line : CaseStatusHistoryBase<Line, Status>
    {
        public long ReportID { get; set; }
    }

    public class ReportDTO : ShiftEntityViewAndUpsertDTO, ICaseDTO<Status>
    {
        public override string? ID { get; set; }
        public Status? Status { get; set; }
        public string? Text { get; set; }
    }

    public class ReportListDTO : ShiftEntityListDTO
    {
        public override string? ID { get; set; }
    }

    public class ReportRepository(ReportsDb db, Side side)
        : CaseRepository<ReportsDb, Report, ReportListDTO, ReportDTO, Line, Status, Trigger>(db, Definition, o => o.UseMapper(new ReportMapper()))
    {
        protected override bool IsDistributor => side.IsDistributor;
        protected override IQueryable<long> NumbersOf(long companyID) => db.Set<Report>().Where(x => x.CompanyID == companyID).Select(x => x.Number);
        protected override void SetNumber(Report raised, long number) => raised.Number = number;
    }

    private class ReportMapper : IShiftEntityMapper<Report, ReportListDTO, ReportDTO>
    {
        public ReportDTO MapToView(Report entity, MappingContext context = default) => new() { ID = entity.ID.ToString(), Status = entity.Status, Text = entity.Text };

        public Report MapToEntity(ReportDTO dto, Report existing, MappingContext context = default)
        {
            existing.Text = dto.Text;
            return existing;
        }

        public IQueryable<ReportListDTO> MapToList(IQueryable<Report> query, MappingContext context = default) =>
            query.Select(x => new ReportListDTO { ID = x.ID.ToString() });

        public void CopyEntity(Report source, Report target, MappingContext context = default) => target.Text = source.Text;
    }

    public class ReportsDb(DbContextOptions<ReportsDb> options) : ShiftDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Report>();
        }
    }

    public class Side { public bool IsDistributor { get; set; } }

    private class Pat : ICurrentUserProvider
    {
        public ClaimsPrincipal? GetUser() => new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "7"), new(ClaimTypes.GivenName, "Pat")], "test"));
    }

    private class EveryRow : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(bool) ? true : args!.Single(method.ReturnType.IsInstanceOfType);
    }
}

internal static class CaseDraftScopes
{
    public static CaseDraftTests.ReportRepository Reports(this IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<CaseDraftTests.ReportRepository>();

    public static ShiftDbContext Db(this IServiceScope scope) => scope.ServiceProvider.GetRequiredService<ShiftDbContext>();
}
