using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Entities;
using ShiftSoftware.ADP.Cases.Data.Extensions;
using ShiftSoftware.ADP.Cases.Shared.Enums;
using ShiftSoftware.ADP.Cases.Shared.Services;
using ShiftSoftware.ADP.ClaimableItems.API.Extensions;
using ShiftSoftware.ADP.ClaimableItems.Data.Entities;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftIdentity.Core;
using ShiftSoftware.TypeAuth.AspNetCore.Extensions;
using ShiftSoftware.TypeAuth.Core;
using ShiftSoftware.TypeAuth.Core.Actions;
using Xunit;

namespace ShiftSoftware.ADP.ClaimableItems.API.Tests;

/// <summary>Who may change campaigns, and submit, certify and invoice item claims, over HTTP.</summary>
public sealed class ClaimPermissionsTests : IAsyncLifetime
{
    private const long Draft = 1;
    private const long Accepted = 2;
    private const long OtherCompanysAccepted = 3;
    private const long Certified = 4;
    private const long CertificateId = 1;
    private const long CampaignId = 1;

    private static readonly int[] Read = [1];
    private static readonly int[] Write = [1, 2];
    private static readonly int[] Delete = [1, 2, 3];

    private WebApplication app = default!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private record Caller(int[]? Setup = null, int[]? Claiming = null, int[]? Certifying = null, int[]? Invoicing = null);

    [Fact]
    public async Task Every_signed_in_user_reads_campaigns()
    {
        Assert.Equal(200, (await this.SendAsync(new Caller(), "GET", "api/ServiceCampaign?$top=5")).Status);
        Assert.Equal(200, (await this.SendAsync(new Caller(), "GET", $"api/ServiceCampaign/{CampaignId}")).Status);
        Assert.Equal(401, (await this.SendAsync(null, "GET", "api/ServiceCampaign?$top=5")).Status);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("read")]
    public async Task Changing_a_campaign_needs_the_item_setup_permission(string setup)
    {
        var caller = new Caller(Setup: setup == "read" ? Read : null, Claiming: Delete);
        var campaign = await this.CampaignAsync();

        Assert.Equal(403, (await this.SendAsync(caller, "POST", "api/ServiceCampaign", Campaign("New"))).Status);
        Assert.Equal(403, (await this.SendAsync(caller, "PUT", $"api/ServiceCampaign/{CampaignId}", Campaign("Changed", campaign.LastSaveDate))).Status);
        Assert.Equal(403, (await this.SendAsync(caller, "DELETE", $"api/ServiceCampaign/{CampaignId}")).Status);

        var after = await this.CampaignAsync();
        Assert.Equal((campaign.Name, false), (after.Name, after.IsDeleted));
        Assert.Equal(1, await this.CountAsync<Campaign>());
    }

    [Fact]
    public async Task The_item_setup_permission_changes_campaigns()
    {
        var write = new Caller(Setup: Write);

        var created = await this.SendAsync(write, "POST", "api/ServiceCampaign", Campaign("New"));
        Assert.True(created.Status is 200 or 201, $"{created}");

        var changed = await this.SendAsync(write, "PUT", $"api/ServiceCampaign/{CampaignId}", Campaign("Changed", (await this.CampaignAsync()).LastSaveDate));
        Assert.True(changed.Status == 200, $"{changed}");
        Assert.Contains("Changed", (await this.CampaignAsync()).Name);

        Assert.Equal(403, (await this.SendAsync(write, "DELETE", $"api/ServiceCampaign/{CampaignId}")).Status);

        var deleted = await this.SendAsync(new Caller(Setup: Delete), "DELETE", $"api/ServiceCampaign/{CampaignId}");
        Assert.True(deleted.Status == 200, $"{deleted}");
        Assert.True((await this.CampaignAsync()).IsDeleted);
    }

    [Fact]
    public async Task A_claim_is_not_made_by_a_plain_save()
    {
        var answer = await this.SendAsync(new Caller(Claiming: Delete), "POST", "api/ItemClaim", new
        {
            VIN = "VIN00000000000001", ClaimDate = "2026-05-10T00:00:00Z", ClaimStatus = ClaimStatus.PendingProcess, Cost = 999999,
            Campaign = new { Value = CampaignId.ToString() }, ClaimableItem = new { Value = "1" }, Attachments = Array.Empty<object>(),
        });

        Assert.True(answer.Status == 405, $"{answer}");
        Assert.Equal(4, await this.CountAsync<ItemClaim>());
    }

    [Theory]
    [InlineData(false, 403, ClaimStatus.Draft)]
    [InlineData(true, 200, ClaimStatus.PendingProcess)]
    public async Task Submitting_a_claim_needs_write(bool canWrite, int status, ClaimStatus after)
    {
        var answer = await this.SendAsync(new Caller(Claiming: canWrite ? Write : Read), "POST", $"api/ItemClaim/{Draft}/action/{UpdateStatusActionTypes.SubmitToDistributor}", new { });

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(after, await this.StatusAsync(Draft));
    }

    [Theory]
    [InlineData(false, 403, ClaimStatus.Draft)]
    [InlineData(true, 200, ClaimStatus.PendingProcess)]
    public async Task Submitting_from_the_list_needs_write(bool canWrite, int status, ClaimStatus after)
    {
        var answer = await this.SendAsync(new Caller(Claiming: canWrite ? Write : Read), "POST", $"api/ItemClaim/UpdateStatus/{UpdateStatusActionTypes.SubmitToDistributor}", Selected(Draft));

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(after, await this.StatusAsync(Draft));
    }

    [Fact]
    public async Task Who_certifies_still_answers_a_claim_with_read_only()
    {
        var answer = await this.SendAsync(new Caller(Claiming: Read, Certifying: Write), "POST", $"api/ItemClaim/{Accepted}/action/{UpdateStatusActionTypes.DistributorRejected}", new { });

        Assert.True(answer.Status == 200, $"{answer}");
        Assert.Equal(ClaimStatus.RejectedPermanently, await this.StatusAsync(Accepted));
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 403)]
    public async Task Invoicing_needs_write_on_invoices(bool canWriteInvoices, int status)
    {
        var answer = await this.SendAsync(new Caller(Certifying: Write, Invoicing: canWriteInvoices ? Write : Read), "POST", "api/ItemClaimCertificate/Invoice/2026-06-30", Selected(CertificateId));

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(status == 200 ? ClaimStatus.Invoiced : ClaimStatus.Certified, await this.StatusAsync(Certified));
    }

    [Fact]
    public async Task Invoicing_certificates_that_the_user_can_not_read_is_refused() =>
        Assert.Equal(403, (await this.SendAsync(new Caller(Invoicing: Write), "POST", "api/ItemClaimCertificate/Invoice/2026-06-30", Selected(CertificateId))).Status);

    [Fact]
    public async Task Invoicing_needs_a_sign_in() =>
        Assert.Equal(401, (await this.SendAsync(null, "POST", "api/ItemClaimCertificate/Invoice/2026-06-30", Selected(CertificateId))).Status);

    [Theory]
    [InlineData(Accepted, true)]
    [InlineData(OtherCompanysAccepted, false)]
    public async Task A_certificate_takes_only_claims_that_the_user_may_read(long claim, bool saved)
    {
        var answer = await this.SendAsync(Certifier, "POST", "api/ItemClaimCertificate", Certificate(claim));

        Assert.True(saved ? answer.Status is 200 or 201 : answer.Status == 400, $"{answer}");
        Assert.Equal(saved ? ClaimStatus.Certified : ClaimStatus.Accepted, await this.StatusAsync(claim));
        Assert.Equal(saved ? 2 : 1, await this.CountAsync<Certificate>());
    }

    [Fact]
    public async Task A_certificate_does_not_take_a_deleted_claim()
    {
        await this.ChangeAsync(db => db.Set<ItemClaim>().Single(x => x.ID == Accepted).IsDeleted = true);

        var answer = await this.SendAsync(Certifier, "POST", "api/ItemClaimCertificate", Certificate(Accepted));

        Assert.True(answer.Status == 400, $"{answer}");
        Assert.Equal(1, await this.CountAsync<Certificate>());
    }

    [Fact]
    public async Task A_new_certificate_is_not_invoiced_by_its_own_body()
    {
        var answer = await this.SendAsync(Certifier, "POST", "api/ItemClaimCertificate", Certificate(Accepted, invoiceDate: "2026-06-30"));
        Assert.True(answer.Status == 201, $"{answer}");

        Assert.Null((await this.ReadAsync(db => db.Set<Certificate>().SingleAsync(x => x.ID != CertificateId, Ct))).InvoiceDate);
    }

    [Fact]
    public async Task A_saved_certificate_keeps_its_numbers_and_is_not_invoiced()
    {
        var answer = await this.ResaveCertificateAsync(x =>
        {
            x["InvoiceDate"] = "2026-06-30";
            x["CertificateNo"] = 999;
            x["DisplayDistributorCertificateNo"] = "FAKE";
            x["PeriodEndDate"] = "2026-05-30";
        });
        Assert.True(answer.Status == 200, $"{answer}");

        var certificate = await this.ReadAsync(db => db.Set<Certificate>().SingleAsync(Ct));
        Assert.Equal((null, 5, "26-0001"), (certificate.InvoiceDate, certificate.CertificateNo, certificate.DisplayDistributorCertificateNo));
        Assert.Equal(new DateTime(2026, 5, 30), certificate.PeriodEndDate);
        Assert.Equal(ClaimStatus.Certified, await this.StatusAsync(Certified));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_certificate_with_a_claim_that_the_user_can_not_read_is_not_saved(bool keepsTheClaim)
    {
        await this.AddAClaimOfAnotherBranchAsync();

        var answer = await this.ResaveCertificateAsync(x =>
        {
            if (!keepsTheClaim)
                x["ReimbursementItemClaims"] = new JsonArray(x["ReimbursementItemClaims"]!.AsArray().Single(c => (string?)c!["ID"] == Certified.ToString())!.DeepClone());
        });

        Assert.True(answer.Status == 400, $"{answer}");
        Assert.Equal(ClaimStatus.Certified, await this.StatusAsync(OtherCompanysAccepted));
    }

    [Theory]
    [InlineData(true, 400, ClaimStatus.Certified)]
    [InlineData(false, 200, ClaimStatus.Accepted)]
    public async Task A_certificate_with_a_claim_that_the_user_can_not_read_is_not_deleted(bool hasOne, int status, ClaimStatus after)
    {
        if (hasOne)
            await this.AddAClaimOfAnotherBranchAsync();

        var answer = await this.SendAsync(new Caller(Certifying: Delete), "DELETE", $"api/ItemClaimCertificate/{CertificateId}");

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(after, await this.StatusAsync(Certified));
        Assert.Equal(!hasOne, (await this.ReadAsync(db => db.Set<Certificate>().SingleAsync(Ct))).IsDeleted);
    }

    /// <summary>Puts a claim on the certificate that is of the user's company, but of another branch.</summary>
    private Task AddAClaimOfAnotherBranchAsync() => this.ChangeAsync(db =>
    {
        var hidden = db.Set<ItemClaim>().Single(x => x.ID == OtherCompanysAccepted);
        (hidden.CompanyID, hidden.ClaimStatus, hidden.ReimbursementCertificateID) = (1, ClaimStatus.Certified, CertificateId);
    });

    private static readonly Caller Certifier = new(Certifying: Write);

    private static object Certificate(long claim, string? invoiceDate = null) => new
    {
        CertificateDate = "2026-06-01", PeriodStartDate = "2026-05-01", PeriodEndDate = "2026-05-31", InvoiceDate = invoiceDate,
        ReimbursementItemClaims = new[] { new { ID = claim.ToString(), VIN = "V", ClaimableItemName = "{}", ClaimableItemID = "1", CampaignID = "1" } },
    };

    /// <summary>Opens the certificate, changes it and saves it, as the form does.</summary>
    private async Task<(int Status, string Body)> ResaveCertificateAsync(Action<JsonNode> change)
    {
        var opened = await this.SendAsync(Certifier, "GET", $"api/ItemClaimCertificate/{CertificateId}");
        Assert.True(opened.Status == 200, $"{opened}");

        var certificate = JsonNode.Parse(opened.Body)!["Entity"]!;
        change(certificate);
        return await this.SendAsync(Certifier, "PUT", $"api/ItemClaimCertificate/{CertificateId}", certificate);
    }

    private static object Selected(long id) => new { All = false, Items = new[] { new { ID = id.ToString(), VIN = "V", ClaimableItemName = "{}", ClaimableItemID = "1", CampaignID = "1" } } };

    private static object Campaign(string name, DateTimeOffset? lastSaveDate = null) => new
    {
        Name = $$"""{"en":"{{name}}"}""", StartDate = "2026-01-01", ExpireDate = "2026-12-31", LastSaveDate = lastSaveDate ?? default,
        ActivationTrigger = nameof(ClaimableItemCampaignActivationTrigger.ManualVinEntry), ActivationType = nameof(ClaimableItemCampaignActivationTypes.EveryTrigger),
    };

    private async Task<(int Status, string Body)> SendAsync(Caller? caller, string method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body is null ? null : JsonContent.Create(body) };

        if (caller is not null)
            request.Headers.Add(SignIn.Header, JsonSerializer.Serialize(caller));

        var answer = await this.app.GetTestClient().SendAsync(request, Ct);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct));
    }

    private async Task<T> ReadAsync<T>(Func<ClaimsDb, Task<T>> read)
    {
        using var scope = this.app.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<ClaimsDb>());
    }

    private async Task ChangeAsync(Action<ClaimsDb> change)
    {
        using var scope = this.app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClaimsDb>();
        change(db);
        await db.SaveChangesAsync(Ct);
    }

    private Task<ClaimStatus?> StatusAsync(long claim) => this.ReadAsync(db => db.Set<ItemClaim>().Where(x => x.ID == claim).Select(x => x.ClaimStatus).SingleAsync(Ct));
    private Task<Campaign> CampaignAsync() => this.ReadAsync(db => db.Set<Campaign>().SingleAsync(x => x.ID == CampaignId, Ct));
    private Task<int> CountAsync<T>() where T : class => this.ReadAsync(db => db.Set<T>().CountAsync(Ct));

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ClaimsDb>(x => x.UseInMemoryDatabase(database));
        builder.Services.AddSingleton<IModelBuildingContributor>(new CasesModelBuildingContributor(schema: null));

        builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, SignIn>("Header", null);
        builder.Services.AddTypeAuth(x => x.AddActionTree<ShiftIdentityActions>().AddActionTree<ItemActions>());

        var mvc = builder.Services.AddControllers();
        mvc.AddShiftEntityWeb(x => { });

        builder.Services.AddSingleton<SharedClaimService>();
        builder.Services.AddClaimableItemsApiServices<ClaimsDb>(mvc, x =>
        {
            x.EnableClaimableItemsActionTreeAuthorization = true;
            x.Schema = null;
            x.ClaimableItemSetupAction = ItemActions.Setup;
            x.ClaimingAction = ItemActions.Claiming;
            x.CertifyingAction = ItemActions.Certifying;
            x.InvoicingAction = ItemActions.Invoicing;
        });

        this.app = builder.Build();
        this.app.UseAuthentication();
        this.app.UseAuthorization();
        this.app.MapControllers();
        await this.app.StartAsync(Ct);

        using var scope = this.app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClaimsDb>();
        var campaign = new Campaign { ID = CampaignId, Name = """{"en":"Campaign"}""" };
        var item = new ClaimableItem { ID = 1, Name = "{}", Costs = "[]", Campaign = campaign };
        db.AddRange(campaign, item, new Certificate { ID = CertificateId, CompanyID = 1, CampaignID = CampaignId, CertificateNo = 5, DistributorCertificateNo = 1, DisplayDistributorCertificateNo = "26-0001", CertificateType = CertificateTypes.ClaimableItemClaim, CertificateDate = new DateTime(2026, 6, 1), PeriodStartDate = new DateTime(2026, 5, 1), PeriodEndDate = new DateTime(2026, 5, 31) });
        db.AddRange(
            Claim(Draft, company: 1, ClaimStatus.Draft),
            Claim(Accepted, company: 1, ClaimStatus.Accepted),
            Claim(OtherCompanysAccepted, company: 2, ClaimStatus.Accepted),
            Claim(Certified, company: 1, ClaimStatus.Certified, CertificateId));
        await db.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync() => this.app.DisposeAsync();

    private static ItemClaim Claim(long id, long company, ClaimStatus status, long? certificate = null) => new()
    {
        ID = id, CompanyID = company, CompanyBranchID = company, ClaimStatus = status, ReimbursementCertificateID = certificate,
        VIN = $"VIN{id}", ClaimNumber = (int)id, ClaimDate = new DateTimeOffset(2026, 5, 10, 0, 0, 0, TimeSpan.Zero), CampaignID = CampaignId, ClaimableItemID = 1,
    };

    private class SignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-Caller";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (this.Request.Headers[Header].ToString() is not { Length: > 0 } header)
                return Task.FromResult(AuthenticateResult.NoResult());

            var caller = JsonSerializer.Deserialize<Caller>(header)!;

            // Every caller is of company 1 and reads only its rows.
            var rows = new Dictionary<string, int[]> { [TypeAuthContext.SelfReferenceKey] = [1, 2, 3] };

            var accessTree = JsonSerializer.Serialize(new
            {
                ShiftIdentityActions = new { DataLevelAccess = new { Companies = rows, Branches = rows } },
                ItemActions = new { Setup = caller.Setup ?? [], Claiming = caller.Claiming ?? [], Certifying = caller.Certifying ?? [], Invoicing = caller.Invoicing ?? [] },
            });

            var identity = new ClaimsIdentity(
                [
                    new(ClaimTypes.NameIdentifier, "7"),
                    new(ShiftEntity.Core.Constants.CompanyIdClaim, "1"),
                    new(ShiftEntity.Core.Constants.CompanyBranchIdClaim, "1"),
                    new(TypeAuthClaimTypes.AccessTree, accessTree),
                ], this.Scheme.Name);

            return Task.FromResult(AuthenticateResult.Success(new(new(identity), this.Scheme.Name)));
        }
    }

    private class ClaimsDb(DbContextOptions<ClaimsDb> options) : ShiftDbContext(options);

    [ActionTree("Items", "")]
    private class ItemActions
    {
        public static readonly ReadWriteDeleteAction Setup = new("Setup");
        public static readonly ReadWriteDeleteAction Claiming = new("Claiming");
        public static readonly ReadWriteDeleteAction Certifying = new("Certifying");
        public static readonly ReadWriteDeleteAction Invoicing = new("Invoicing");
    }
}
