using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ShiftSoftware.ADP.Cases.API.Controllers;
using ShiftSoftware.ADP.Cases.Shared.DTOs;
using ShiftSoftware.ADP.Cases.Shared.Flow;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.TypeAuth.Core;
using ShiftSoftware.TypeAuth.Core.Actions;
using Xunit;
using static ShiftSoftware.ADP.Cases.Shared.Tests.CaseDraftTests;
using static ShiftSoftware.ADP.Cases.Shared.Tests.TestReports;

namespace ShiftSoftware.ADP.Cases.Shared.Tests;

/// <summary>A note whose save is committed but whose step after the commit fails is answered as saved, not as an error.</summary>
public class CaseSavedWithFailureTests
{
    [Fact]
    public async Task A_note_is_answered_as_saved_when_a_step_after_the_commit_fails()
    {
        await using var host = await Host.CreateAsync(services => services.AddSaveHandler<NotificationFails>());

        long id;
        using (var scope = host.As(isDistributor: false))
        {
            var report = new Report { CompanyID = 1, Number = 2, Status = Status.New, Text = "sent" };
            report.StatusHistory.Add(new Line { ToStatus = Status.New });
            scope.Db().Add(report);
            await scope.Db().SaveChangesAsync();
            id = report.ID;
        }

        using (var scope = host.As(isDistributor: false))
        {
            var controller = new ReportController(scope.Reports(), scope.ServiceProvider.GetRequiredService<IHashIdService>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider } },
            };

            var answer = Assert.IsType<OkObjectResult>(await controller.Note(id.ToString(), new CaseActionDTO { Comment = "hello" }, DispatchProxy.Create<ITypeAuthService, Allows>()));
            var body = Assert.IsType<ShiftEntityResponse<ReportDTO>>(answer.Value);

            Assert.Equal(true, body.Additional![ShiftEntityResponse.SavedWithFailure]);
            Assert.Equal("Not Sent", body.Message!.Title);
            Assert.Equal(id.ToString(), body.Entity!.ID);
        }

        using (var scope = host.As(isDistributor: false))
            Assert.Equal(2, await scope.Db().Set<Line>().CountAsync(x => EF.Property<long>(x, nameof(Line.ReportID)) == id));
    }

    private sealed class ReportController(ReportRepository repository, IHashIdService hashIds)
        : CaseController<ReportRepository, Report, ReportListDTO, ReportDTO, Status, Trigger>(
            repository, hashIds, new ReadWriteDeleteAction("Reports"), new BooleanAction("Change Status"))
    {
        protected override CaseDefinition<Status, Trigger> Definition => TestReports.Definition;

        protected override bool IsDistributor => false;
    }

    private sealed class NotificationFails : IAfterCommitHandler<Line>
    {
        // Only for the note: the seeded lines have no comment.
        public ValueTask AfterCommitAsync(SavedRows<Line> rows, CancellationToken cancellationToken) =>
            rows.Any(x => x.Entity.Comment is not null)
                ? throw new ShiftEntityException(new Message("Not Sent", "The dealer's notification could not be sent."))
                : ValueTask.CompletedTask;
    }

    private class Allows : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(bool) ? true : null;
    }
}
