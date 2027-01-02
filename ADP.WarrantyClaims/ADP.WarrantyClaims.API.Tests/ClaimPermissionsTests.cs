using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Entities;
using ShiftSoftware.ADP.Cases.Data.Extensions;
using ShiftSoftware.ADP.Cases.Shared.Enums;
using ShiftSoftware.ADP.Cases.Shared.Services;
using ShiftSoftware.ADP.Models.Enums;
using ShiftSoftware.ADP.WarrantyClaims.API.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Entities;
using ShiftSoftware.ADP.WarrantyClaims.Data.Services;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Print;
using ShiftSoftware.ShiftIdentity.Core;
using ShiftSoftware.TypeAuth.AspNetCore.Extensions;
using ShiftSoftware.TypeAuth.Core;
using ShiftSoftware.TypeAuth.Core.Actions;
using Xunit;

namespace ShiftSoftware.ADP.WarrantyClaims.API.Tests;

/// <summary>Who may submit, certify and invoice warranty claims over HTTP.</summary>
public sealed class ClaimPermissionsTests : IAsyncLifetime
{
    private const long Draft = 1;
    private const long Accepted = 2;
    private const long OtherCompanysAccepted = 3;
    private const long Certified = 4;
    private const long CertificateId = 1;

    private static readonly int[] Read = [1];
    private static readonly int[] Write = [1, 2];
    private static readonly int[] Delete = [1, 2, 3];

    private WebApplication app = default!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private record Caller(bool IsDistributor = false, int[]? Claims = null, int[]? Certificates = null, int[]? Invoices = null, bool EveryCompany = false);

    [Theory]
    [InlineData(false, 403, ClaimStatus.Draft)]
    [InlineData(true, 200, ClaimStatus.PendingProcess)]
    public async Task Submitting_a_claim_needs_write(bool canWrite, int status, ClaimStatus after)
    {
        var dealer = new Caller(Claims: canWrite ? Write : Read);

        Assert.Equal(status, await this.PostAsync(dealer, $"api/WarrantyClaim/{Draft}/action/{UpdateStatusActionTypes.SubmitToDistributor}", new { }));
        Assert.Equal(after, await this.StatusAsync(Draft));
    }

    [Theory]
    [InlineData(false, 403, ClaimStatus.Draft)]
    [InlineData(true, 200, ClaimStatus.PendingProcess)]
    public async Task Submitting_from_the_list_needs_write(bool canWrite, int status, ClaimStatus after)
    {
        var dealer = new Caller(Claims: canWrite ? Write : Read);

        Assert.Equal(status, await this.PostAsync(dealer, $"api/WarrantyClaim/UpdateStatus/{UpdateStatusActionTypes.SubmitToDistributor}", Selected(Draft)));
        Assert.Equal(after, await this.StatusAsync(Draft));
    }

    [Fact]
    public async Task The_distributor_still_answers_a_claim_with_read_only()
    {
        var distributor = new Caller(IsDistributor: true, Claims: Read, EveryCompany: true);

        Assert.Equal(200, await this.PostAsync(distributor, $"api/WarrantyClaim/{Accepted}/action/{UpdateStatusActionTypes.DistributorRejected}", new { }));
        Assert.Equal(200, await this.PostAsync(distributor, $"api/WarrantyClaim/UpdateStatus/{UpdateStatusActionTypes.DistributorRejected}", Selected(OtherCompanysAccepted)));

        Assert.Equal(ClaimStatus.RejectedPermanently, await this.StatusAsync(Accepted));
        Assert.Equal(ClaimStatus.RejectedPermanently, await this.StatusAsync(OtherCompanysAccepted));
    }

    [Theory]
    [InlineData(true, true, 200)]
    [InlineData(true, false, 403)]
    [InlineData(false, true, 403)]
    public async Task Invoicing_is_for_the_distributor_with_write_on_invoices(bool isDistributor, bool canWriteInvoices, int status)
    {
        var caller = new Caller(isDistributor, Certificates: Write, Invoices: canWriteInvoices ? Write : Read);

        Assert.Equal(status, await this.PostAsync(caller, "api/WarrantyCertificate/Invoice/2026-06-30", Selected(CertificateId)));
        Assert.Equal(status == 200 ? ClaimStatus.Invoiced : ClaimStatus.Certified, await this.StatusAsync(Certified));
        Assert.Equal(status == 200, (await this.CertificatesAsync()).Single().InvoiceDate is not null);
    }

    [Fact]
    public async Task Invoicing_certificates_that_the_user_can_not_read_is_refused() =>
        Assert.Equal(403, await this.PostAsync(new Caller(IsDistributor: true, Invoices: Write), "api/WarrantyCertificate/Invoice/2026-06-30", Selected(CertificateId)));

    [Fact]
    public async Task Invoicing_needs_a_sign_in() =>
        Assert.Equal(401, await this.PostAsync(null, "api/WarrantyCertificate/Invoice/2026-06-30", Selected(CertificateId)));

    [Theory]
    [InlineData(Accepted, 201)]
    [InlineData(OtherCompanysAccepted, 400)]
    public async Task A_certificate_takes_only_claims_that_the_user_may_read(long claim, int status)
    {
        Assert.Equal(status, await this.PostAsync(Certifier, "api/WarrantyCertificate", Certificate(claim)));
        Assert.Equal(status == 201 ? ClaimStatus.Certified : ClaimStatus.Accepted, await this.StatusAsync(claim));
        Assert.Equal(status == 201 ? 2 : 1, (await this.CertificatesAsync()).Count);
    }

    [Fact]
    public async Task A_certificate_does_not_take_a_deleted_claim()
    {
        await this.ChangeAsync(db => db.Set<WarrantyClaim>().Single(x => x.ID == Accepted).IsDeleted = true);

        Assert.Equal(400, await this.PostAsync(Certifier, "api/WarrantyCertificate", Certificate(Accepted)));
        Assert.Single(await this.CertificatesAsync());
    }

    [Fact]
    public async Task A_new_certificate_is_not_invoiced_by_its_own_body()
    {
        Assert.Equal(201, await this.PostAsync(Certifier, "api/WarrantyCertificate", Certificate(Accepted, invoiceDate: "2026-06-30")));

        var certificate = (await this.CertificatesAsync()).Single(x => x.ID != CertificateId);
        Assert.Null(certificate.InvoiceDate);
        Assert.StartsWith("WRAC-26-", certificate.DisplayDistributorCertificateNo);
    }

    [Fact]
    public async Task A_saved_certificate_keeps_its_numbers_and_is_not_invoiced()
    {
        var (status, body) = await this.ResaveCertificateAsync(x =>
        {
            x["InvoiceDate"] = "2026-06-30";
            x["CertificateNo"] = 999;
            x["DisplayDistributorCertificateNo"] = "FAKE";
            x["PeriodEndDate"] = "2026-05-30";
        });
        Assert.True(status == 200, body);

        var certificate = (await this.CertificatesAsync()).Single();
        Assert.Equal((null, 5, "WRAC-26-0008"), (certificate.InvoiceDate, certificate.CertificateNo, certificate.DisplayDistributorCertificateNo));
        Assert.Equal(new DateTime(2026, 5, 30), certificate.PeriodEndDate);
        Assert.Equal(ClaimStatus.Certified, await this.StatusAsync(Certified));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_certificate_with_a_claim_that_the_user_can_not_read_is_not_saved(bool keepsTheClaim)
    {
        await this.AddAClaimOfAnotherBranchAsync();

        var (status, body) = await this.ResaveCertificateAsync(x =>
        {
            if (!keepsTheClaim)
                x["WarrantyClaims"] = new JsonArray(x["WarrantyClaims"]!.AsArray().Single(c => (string?)c!["WarrantyClaim"]!["Value"] == Certified.ToString())!.DeepClone());
        });

        Assert.True(status == 400, $"{status} {body}");
        Assert.Equal(ClaimStatus.Certified, await this.StatusAsync(OtherCompanysAccepted));
    }

    [Theory]
    [InlineData(true, 400, ClaimStatus.Certified)]
    [InlineData(false, 200, ClaimStatus.Accepted)]
    public async Task A_certificate_with_a_claim_that_the_user_can_not_read_is_not_deleted(bool hasOne, int status, ClaimStatus after)
    {
        if (hasOne)
            await this.AddAClaimOfAnotherBranchAsync();

        var answer = await this.SendAsync(new Caller(IsDistributor: true, Certificates: Delete), HttpMethod.Delete, $"api/WarrantyCertificate/{CertificateId}");

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(after, await this.StatusAsync(Certified));
        Assert.Equal(!hasOne, (await this.CertificatesAsync()).Single().IsDeleted);
    }

    /// <summary>Puts a claim on the certificate that is of the user's company, but of another branch.</summary>
    private Task AddAClaimOfAnotherBranchAsync() => this.ChangeAsync(db =>
    {
        var hidden = db.Set<WarrantyClaim>().Single(x => x.ID == OtherCompanysAccepted);
        (hidden.CompanyID, hidden.ClaimStatus, hidden.CertificateID) = (1, ClaimStatus.Certified, CertificateId);
    });

    [Theory]
    [InlineData(null, 401)]
    [InlineData(false, 403)]
    [InlineData(true, 200)]
    public async Task Only_the_distributor_deletes_an_invoice(bool? isDistributor, int status)
    {
        await this.ChangeAsync(db =>
        {
            db.Set<Certificate>().Single().InvoiceDate = new DateTime(2026, 6, 30);
            db.Set<WarrantyClaim>().Single(x => x.ID == Certified).ClaimStatus = ClaimStatus.Invoiced;
        });

        var answer = await this.SendAsync(isDistributor is { } side ? new Caller(side, Invoices: Delete) : null, HttpMethod.Delete, $"api/WarrantyInvoice/{CertificateId}");

        Assert.True(answer.Status == status, $"{answer}");
        Assert.Equal(status == 200 ? ClaimStatus.Certified : ClaimStatus.Invoiced, await this.StatusAsync(Certified));
        Assert.Equal(status != 200, (await this.CertificatesAsync()).Single().InvoiceDate.HasValue);
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData(false, 403)]
    [InlineData(true, 200)]
    public async Task Only_the_distributor_prints_the_invoice_to_the_manufacturer(bool? isDistributor, int status) =>
        Assert.Equal(status, (await this.SendAsync(isDistributor is { } side ? new Caller(side, Claims: Write) : null, HttpMethod.Get, "api/WarrantyClaim/print-invoice-token/INV-1")).Status);

    private static readonly Caller Certifier = new(IsDistributor: true, Certificates: Write);

    private static object Certificate(long claim, string? invoiceDate = null) => new
    {
        CertificateDate = "2026-06-01", PeriodStartDate = "2026-05-01", PeriodEndDate = "2026-05-31", InvoiceDate = invoiceDate,
        WarrantyClaims = new[] { new { WarrantyClaim = new { Value = claim.ToString() } } },
    };

    /// <summary>Opens the certificate, changes it and saves it, as the form does.</summary>
    private async Task<(int Status, string Body)> ResaveCertificateAsync(Action<JsonNode> change)
    {
        var certificate = JsonNode.Parse((await this.SendAsync(Certifier, HttpMethod.Get, $"api/WarrantyCertificate/{CertificateId}")).Body)!["Entity"]!;
        change(certificate);
        return await this.SendAsync(Certifier, HttpMethod.Put, $"api/WarrantyCertificate/{CertificateId}", certificate);
    }

    private static object Selected(long id) => new { All = false, Items = new[] { new { ID = id.ToString() } } };

    private async Task<int> PostAsync(Caller? caller, string path, object body) => (await this.SendAsync(caller, HttpMethod.Post, path, body)).Status;

    private async Task<(int Status, string Body)> SendAsync(Caller? caller, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };

        if (caller is not null)
            request.Headers.Add(SignIn.Header, JsonSerializer.Serialize(caller));

        var answer = await this.app.GetTestClient().SendAsync(request, Ct);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct));
    }

    private async Task ChangeAsync(Action<ClaimsDb> change)
    {
        using var scope = this.app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClaimsDb>();
        change(db);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<ClaimStatus?> StatusAsync(long claim)
    {
        using var scope = this.app.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ClaimsDb>().Set<WarrantyClaim>().SingleAsync(x => x.ID == claim, Ct)).ClaimStatus;
    }

    private async Task<List<Certificate>> CertificatesAsync()
    {
        using var scope = this.app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClaimsDb>().Set<Certificate>().ToListAsync(Ct);
    }

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ClaimsDb>(x => x.UseInMemoryDatabase(database));
        builder.Services.AddSingleton<IModelBuildingContributor>(new CasesModelBuildingContributor(schema: null));

        builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, SignIn>("Header", null);
        builder.Services.AddTypeAuth(x => x.AddActionTree<ShiftIdentityActions>().AddActionTree<WarrantyActions>());

        var mvc = builder.Services.AddControllers();
        mvc.AddShiftEntityWeb(x => { });
        builder.Services.AddShiftEntityPrint(x => x.SASTokenKey = "a-key-of-the-tests");

        builder.Services.AddSingleton<SharedClaimService>();
        builder.Services.AddScoped<WarrantyClaimService>();
        builder.Services.AddScoped<DeliveryDateService>();
        builder.Services.AddScoped<IWarrantyClaimsCapabilityProvider, Side>();
        builder.Services.AddWarrantyClaimsApiServices<ClaimsDb>(mvc, x =>
        {
            x.EnableWarrantyClaimsActionTreeAuthorization = true;
            x.WarrantyClaimAction = WarrantyActions.Claims;
            x.CertificatesAction = WarrantyActions.Certificates;
            x.InvoicesAction = WarrantyActions.Invoices;
        });

        this.app = builder.Build();
        this.app.UseAuthentication();
        this.app.UseAuthorization();
        this.app.MapControllers();
        await this.app.StartAsync(Ct);

        using var scope = this.app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClaimsDb>();
        db.Add(new Certificate { ID = CertificateId, CompanyID = 1, CertificateNo = 5, DistributorCertificateNo = 8, DisplayDistributorCertificateNo = "WRAC-26-0008", CertificateType = CertificateTypes.WarrantyClaim, CertificateDate = new DateTime(2026, 6, 1), PeriodStartDate = new DateTime(2026, 5, 1), PeriodEndDate = new DateTime(2026, 5, 31) });
        db.AddRange(
            Claim(Draft, company: 1, ClaimStatus.Draft),
            Claim(Accepted, company: 1, ClaimStatus.Accepted),
            Claim(OtherCompanysAccepted, company: 2, ClaimStatus.Accepted),
            Claim(Certified, company: 1, ClaimStatus.Certified, CertificateId));
        await db.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync() => this.app.DisposeAsync();

    private static WarrantyClaim Claim(long id, long company, ClaimStatus status, long? certificate = null) => new()
    {
        ID = id, CompanyID = company, CompanyBranchID = company, ClaimStatus = status, CertificateID = certificate,
        ClaimNumber = $"C-{id}", VIN = $"VIN{id}", WarrantyType = "VE", Franchise = "F", RepairOrderNo = "RO", DataID = "D",
        Condition = "C", Cause = "C", Remedy = "R", VIN_WMI = "AAA", VIN_VDS = "BBBBB", VIN_CD = "0", VIN_VIS = "00000001",
    };

    private class SignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-Caller";

        public static Caller? Read(HttpRequest request) =>
            request.Headers[Header].ToString() is { Length: > 0 } header ? JsonSerializer.Deserialize<Caller>(header) : null;

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Read(this.Request) is not { } caller)
                return Task.FromResult(AuthenticateResult.NoResult());

            // Every caller is of company 1.
            object rows = caller.EveryCompany ? new[] { 1, 2, 3 } : new Dictionary<string, int[]> { [TypeAuthContext.SelfReferenceKey] = [1, 2, 3] };

            var accessTree = JsonSerializer.Serialize(new
            {
                ShiftIdentityActions = new { DataLevelAccess = new { Companies = rows, Branches = rows } },
                WarrantyActions = new { Claims = caller.Claims ?? [], Certificates = caller.Certificates ?? [], Invoices = caller.Invoices ?? [] },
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

    private class Side(IHttpContextAccessor http) : IWarrantyClaimsCapabilityProvider
    {
        public bool IsDistributor => http.HttpContext is { } context && SignIn.Read(context.Request)?.IsDistributor == true;
    }

    private class ClaimsDb(DbContextOptions<ClaimsDb> options) : ShiftDbContext(options);

    [ActionTree("Warranty", "")]
    private class WarrantyActions
    {
        public static readonly ReadWriteDeleteAction Claims = new("Claims");
        public static readonly ReadWriteDeleteAction Certificates = new("Certificates");
        public static readonly ReadWriteDeleteAction Invoices = new("Invoices");
    }
}
