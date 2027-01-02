using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Extensions;
using ShiftSoftware.ADP.Cases.Shared.Printing;
using ShiftSoftware.ADP.Cases.Shared.Services;
using ShiftSoftware.ADP.WarrantyClaims.API.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Entities;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftIdentity.Core;
using ShiftSoftware.TypeAuth.AspNetCore.Extensions;
using ShiftSoftware.TypeAuth.Core;
using ShiftSoftware.TypeAuth.Core.Actions;
using Xunit;

namespace ShiftSoftware.ADP.WarrantyClaims.API.Tests;

/// <summary>
/// The two financial controllers over HTTP. They serve a list, and the distributor's export. The secure base controller
/// also offers every address of one claim, which would give out the whole claim past the claim controller's rules.
/// </summary>
public class FinancialListsTests(FinancialListsTests.Host host) : IClassFixture<FinancialListsTests.Host>
{
    private const string DealerList = "DealerFinancial";
    private const string DistributorList = "DistributorFinancial";

    // As the hosts set the module up: DealerFinancialAction is null.
    public enum Caller { DealerWithoutWarranty, Dealer, DealerWithFinancialRead, DistributorWithoutFinancialRead, Distributor }

    /// <summary>
    /// The addresses are read from the running host, so one that a newer framework adds is called here too.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryCallerOnBothLists))]
    public async Task No_address_of_one_claim_answers(string list, Caller caller)
    {
        var addresses = host.AddressesOfOneClaim(list);
        Assert.True(addresses.Count >= 7, $"Only {addresses.Count} addresses were found.");

        var answered = new List<string>();

        foreach (var (method, address) in addresses)
            foreach (var claim in new[] { Host.OwnClaim, Host.OtherDealersClaim })
            {
                var path = address.Replace("{key}", claim.ToString()).Replace("{field}", "VIN");
                var answer = await host.SendAsync(caller, method, path);

                if (answer.StatusCode != HttpStatusCode.NotFound)
                    answered.Add($"{method} {path}: {(int)answer.StatusCode}");
            }

        Assert.True(answered.Count == 0, string.Join(Environment.NewLine, answered));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Caller.DealerWithoutWarranty)]
    [InlineData(Caller.Dealer)]
    [InlineData(Caller.DealerWithFinancialRead)]
    [InlineData(Caller.DistributorWithoutFinancialRead)]
    public async Task Only_the_distributor_with_the_financial_read_gets_the_export(Caller? caller) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.ExportAsync(caller)).StatusCode);

    [Fact]
    public async Task The_distributor_gets_the_export()
    {
        var answer = await host.ExportAsync(Caller.Distributor);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)));
    }

#if !DEBUG
    /// <summary>The GET export without a sign-in is for development. A release build must not have it.</summary>
    [Fact]
    public void A_release_build_exports_only_by_post_to_a_signed_in_caller()
    {
        var export = Assert.Single(host.Endpoints(DistributorList), x => x.RoutePattern.RawText == $"api/{DistributorList}/Export");

        Assert.Equal(["POST"], export.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods);
        Assert.NotNull(export.Metadata.GetMetadata<IAuthorizeData>());
        Assert.Null(export.Metadata.GetMetadata<IAllowAnonymous>());
    }
#endif

    [Theory]
    [InlineData(DealerList, null, 401)]
    [InlineData(DealerList, Caller.DealerWithoutWarranty, 401)]
    [InlineData(DealerList, Caller.Dealer, 401)]
    [InlineData(DealerList, Caller.DealerWithFinancialRead, 200, Host.OwnClaim)]
    [InlineData(DealerList, Caller.DistributorWithoutFinancialRead, 401)]
    [InlineData(DealerList, Caller.Distributor, 200, Host.OwnClaim, Host.OtherDealersClaim)]
    [InlineData(DistributorList, null, 401)]
    [InlineData(DistributorList, Caller.DealerWithoutWarranty, 401)]
    [InlineData(DistributorList, Caller.Dealer, 401)]
    [InlineData(DistributorList, Caller.DealerWithFinancialRead, 401)]
    [InlineData(DistributorList, Caller.DistributorWithoutFinancialRead, 401)]
    [InlineData(DistributorList, Caller.Distributor, 200, Host.OwnClaim, Host.OtherDealersClaim)]
    public async Task The_lists_answer_who_may_read_them(string list, Caller? caller, int status, params long[] claims)
    {
        var answer = await host.SendAsync(caller, "GET", $"api/{list}?$top=5");
        Assert.True(status == (int)answer.StatusCode, $"{(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");

        if (status != 200)
            return;

        var rows = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("Value").EnumerateArray().ToList();
        Assert.Equal(claims.Select(x => x.ToString()), rows.Select(x => x.GetProperty("ID").GetString()!).Order());

        Assert.All(rows, x => Assert.Equal(
            list == DistributorList ? Host.DistributorTotal : null,
            x.GetProperty("TotalClaimAmountDistributor").Deserialize<decimal?>()));
    }

    [Theory]
    [MemberData(nameof(EveryCallerOnBothLists))]
    public async Task Saves_and_deletes_are_refused(string list, Caller caller)
    {
        var claim = new WarrantyClaimDTO
        {
            WarrantyType = "VE", Franchise = "F", OperationType = OperationTypes.NotSpecified, PreDelivery = true, RepairDate = new DateTime(2026, 5, 10),
            RepairOrderNo = "RO", Condition = "C", Cause = "C", Remedy = "R", VIN_WMI = "AAA", VIN_VDS = "BBBBB", VIN_CD = "0", VIN_VIS = "00000001",
            PRR1 = 1, LaborExchangeRate = 1, PartExchangeRate = 1, SubletExchangeRate = 1, LastSaveDate = host.LastSaveDate.AddDays(-1),
        };

        foreach (var (method, path) in new[] { ("POST", $"api/{list}"), ("PUT", $"api/{list}/{Host.OwnClaim}"), ("DELETE", $"api/{list}/{Host.OwnClaim}") })
        {
            var answer = await host.SendAsync(caller, method, path, claim);
            Assert.True(answer.StatusCode == HttpStatusCode.MethodNotAllowed, $"{method}: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        }
    }

    public static TheoryData<string, Caller> EveryCallerOnBothLists()
    {
        var data = new TheoryData<string, Caller>();

        foreach (var list in new[] { DealerList, DistributorList })
            foreach (var caller in Enum.GetValues<Caller>())
                data.Add(list, caller);

        return data;
    }

    /// <summary>A host with the module, two dealerships with one claim each, and callers named by a header.</summary>
    public sealed class Host : IAsyncLifetime
    {
        public const long OwnClaim = 1;
        public const long OtherDealersClaim = 2;
        public const decimal DistributorTotal = 5555.55m;

        private const string CallerHeader = "X-Caller";
        private WebApplication app = default!;

        public DateTimeOffset LastSaveDate { get; private set; }

        public async ValueTask InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();

            var database = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<ClaimsDb>(x => x.UseInMemoryDatabase(database));
            builder.Services.AddSingleton<IModelBuildingContributor>(new CasesModelBuildingContributor(schema: null));

            builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, HeaderSignIn>("Header", null);
            builder.Services.AddTypeAuth(x => x.AddActionTree<ShiftIdentityActions>().AddActionTree<WarrantyActions>());

            var mvc = builder.Services.AddControllers();
            mvc.AddShiftEntityWeb(x => { });
            builder.Services.AddShiftEntityPrint(x => x.SASTokenKey = "test");

            builder.Services.AddSingleton<SharedClaimService>();
            builder.Services.AddSingleton<ICompanyInfoProvider, FixedCompanyInfo>();
            builder.Services.AddScoped<IWarrantyClaimsCapabilityProvider, Side>();
            builder.Services.AddWarrantyClaimsApiServices<ClaimsDb>(mvc, x =>
            {
                x.EnableWarrantyClaimsActionTreeAuthorization = true;
                x.WarrantyClaimAction = WarrantyActions.Claims;
                x.DistributorFinancialAction = WarrantyActions.Claims;
                x.WarrantyClaimFinancialAction = WarrantyActions.Financial;
            });

            this.app = builder.Build();

            // The test server rethrows what an endpoint throws. A real host answers 500.
            this.app.Use(async (context, next) =>
            {
                try { await next(context); }
                catch (Exception) { context.Response.StatusCode = 500; }
            });
            this.app.UseAuthentication();
            this.app.UseAuthorization();
            this.app.MapControllers();
            await this.app.StartAsync();

            using var scope = this.app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ClaimsDb>();
            var own = Claim(OwnClaim, company: 1);
            db.AddRange(own, Claim(OtherDealersClaim, company: 2));
            await db.SaveChangesAsync();
            this.LastSaveDate = own.LastSaveDate;
        }

        public ValueTask DisposeAsync() => this.app.DisposeAsync();

        public IEnumerable<RouteEndpoint> Endpoints(string list) => ((IEndpointRouteBuilder)this.app).DataSources
            .SelectMany(x => x.Endpoints).OfType<RouteEndpoint>()
            .Where(x => x.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerName == list);

        /// <summary>Everything the controller answers on, except the list, the export, and the saves and the delete.</summary>
        public List<(string Method, string Address)> AddressesOfOneClaim(string list) =>
            [.. this.Endpoints(list)
                .SelectMany(x => x.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods, (x, method) => (method, x.RoutePattern.RawText!))
                .Except([("GET", $"api/{list}"), ("POST", $"api/{list}"), ("PUT", $"api/{list}/{{key}}"), ("DELETE", $"api/{list}/{{key}}")])
                .Where(x => x.Item2 != $"api/{DistributorList}/Export")];

        public Task<HttpResponseMessage> ExportAsync(Caller? caller) =>
            this.SendAsync(caller, "POST", $"api/{DistributorList}/Export", new { All = true, Items = Array.Empty<object>() });

        public Task<HttpResponseMessage> SendAsync(Caller? caller, string method, string path, object? body = null)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body is null ? null : JsonContent.Create(body) };

            if (caller is not null)
                request.Headers.Add(CallerHeader, caller.ToString());

            return this.app.GetTestClient().SendAsync(request, TestContext.Current.CancellationToken);
        }

        private static WarrantyClaim Claim(long id, long company) => new()
        {
            ID = id, CompanyID = company, CompanyBranchID = company,
            ClaimNumber = $"C-{id}", VIN = $"VIN{id}", WarrantyType = "VE", Franchise = "F", RepairOrderNo = "RO", DataID = "D",
            Condition = "C", Cause = "C", Remedy = "R", VIN_WMI = "AAA", VIN_VDS = "BBBBB", VIN_CD = "0", VIN_VIS = "00000001",
            TotalClaimAmount = 1000m, TotalClaimAmountDistributor = DistributorTotal,
        };

        private class HeaderSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                if (!Enum.TryParse<Caller>(this.Request.Headers[CallerHeader], out var caller))
                    return Task.FromResult(AuthenticateResult.NoResult());

                var identity = new ClaimsIdentity(
                    [
                        new(ClaimTypes.NameIdentifier, "7"),
                        new(ShiftEntity.Core.Constants.CompanyIdClaim, "1"),
                        new(ShiftEntity.Core.Constants.CompanyBranchIdClaim, "1"),
                        new(TypeAuthClaimTypes.AccessTree, AccessTree(caller)),
                    ], this.Scheme.Name);

                return Task.FromResult(AuthenticateResult.Success(new(new(identity), this.Scheme.Name)));
            }

            private static string AccessTree(Caller caller)
            {
                object rows = caller is Caller.Distributor or Caller.DistributorWithoutFinancialRead
                    ? new[] { 1, 2, 3 }
                    : new Dictionary<string, int[]> { [TypeAuthContext.SelfReferenceKey] = [1, 2, 3] };

                return JsonSerializer.Serialize(new
                {
                    ShiftIdentityActions = new { DataLevelAccess = new { Companies = rows, Branches = rows } },
                    WarrantyActions = new
                    {
                        Claims = caller == Caller.DealerWithoutWarranty ? [] : new[] { 1, 2, 3 },
                        Financial = caller is Caller.DealerWithFinancialRead or Caller.Distributor ? new[] { 1 } : [],
                    },
                });
            }
        }

        private class Side(IHttpContextAccessor http) : IWarrantyClaimsCapabilityProvider
        {
            public bool IsDistributor => http.HttpContext!.Request.Headers[CallerHeader].ToString().StartsWith(nameof(Caller.Distributor));
        }

        private class ClaimsDb(DbContextOptions<ClaimsDb> options) : ShiftDbContext(options);

        private class FixedCompanyInfo : ICompanyInfoProvider
        {
            private static Task<CompanyPrintInfo> Company(string name) => Task.FromResult(new CompanyPrintInfo(name, "", "", "", Logo: null, ShortCode: name));

            public Task<CompanyPrintInfo> GetDistributorAsync(string language) => Company("Distributor");
            public Task<CompanyPrintInfo> GetManufacturerAsync(string language) => Company("Manufacturer");
            public Task<CompanyPrintInfo> GetDealerAsync(string language, long companyId) => Company("Dealer");
            public Task<CompanyPrintInfo> GetBranchAsync(string language, long companyBranchId) => Company("Branch");
        }
    }

    [ActionTree("Warranty", "")]
    private class WarrantyActions
    {
        public static readonly ReadWriteDeleteAction Claims = new("Claims");
        public static readonly ReadAction Financial = new("Financial");
    }
}
