using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.WarrantyClaims.API.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.Financial;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ShiftEntity.Core.Attention;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using ShiftSoftware.ShiftEntity.Web;
using ShiftSoftware.TypeAuth.Core;

namespace ShiftSoftware.ADP.WarrantyClaims.API.Controllers;

/// <summary>
/// The distributor-side financial analytics list + PDF export. Its route is frozen. Both are for the distributor
/// with the <see cref="WarrantyClaimsApiOptions.WarrantyClaimFinancialAction"/> read access. Every address that
/// reads one claim answers 404, and a save or a delete answers 405.
/// </summary>
[Route("[controller]")]
public class DistributorFinancialController : ShiftEntitySecureControllerAsync<DistributorFinancialRepository, Data.Entities.WarrantyClaim, DistributorFinancialListDTO, WarrantyClaimDTO>
{
    private readonly IWarrantyClaimsCapabilityProvider capabilityProvider;
    private readonly ITypeAuthService typeAuthService;
    private readonly DistributorFinancialRepository distributorFinancialRepository;
    private readonly IOptions<WarrantyClaimsApiOptions> options;

    public DistributorFinancialController(
        IWarrantyClaimsCapabilityProvider capabilityProvider,
        ITypeAuthService typeAuthService,
        DistributorFinancialRepository distributorFinancialRepository,
        IOptions<WarrantyClaimsApiOptions> options
    )
        : base(options.Value.EnableWarrantyClaimsActionTreeAuthorization ? options.Value.DistributorFinancialAction : null)
    {
        this.capabilityProvider = capabilityProvider;
        this.typeAuthService = typeAuthService;
        this.distributorFinancialRepository = distributorFinancialRepository;
        this.options = options;
    }

    public override async Task<ActionResult<ODataDTO<DistributorFinancialListDTO>>> Get(ODataQueryOptions<DistributorFinancialListDTO> oDataQueryOptions)
    {
        if (!CanReadFinancials())
            return Unauthorized();

        return await base.Get(oDataQueryOptions);
    }

    private bool CanReadFinancials()
    {
        if (options.Value.EnableWarrantyClaimsActionTreeAuthorization &&
            options.Value.WarrantyClaimFinancialAction is not null &&
            !this.typeAuthService.CanRead(options.Value.WarrantyClaimFinancialAction))
            return false;

        return this.capabilityProvider.IsDistributor;
    }


    [HttpPost("Export")]
    [Authorize]

#if DEBUG
    [HttpGet("Export")]
    [AllowAnonymous]
#endif
    public async Task<IActionResult> Export([FromQuery] ODataQueryOptions<DistributorFinancialListDTO> oDataQueryOptions)
    {
        var skipAuthentication = false;
        var disableDefaultDataLevelAccess = false;
        var disableGlobalFilters = false;

        //Print in browser tab without auth during development
#if DEBUG
        if (Request.Method == HttpMethods.Get)
        {
            skipAuthentication = true;
            disableDefaultDataLevelAccess = true;
            disableGlobalFilters = true;
        }
#endif

        if (!skipAuthentication && !CanReadFinancials())
            return Unauthorized();

        var selectedItems = new List<DistributorFinancialListDTO>();

        if (Request.Method == HttpMethods.Post)
        {
            var selectState = await this.HttpContext.Request.ReadFromJsonAsync<SelectStateDTO<DistributorFinancialListDTO>>();

            selectedItems = await this.GetSelectedListDTOsAsync(
                selectState!,
                skipAuthentication: skipAuthentication,
                disableDefaultDataLevelAccess: disableDefaultDataLevelAccess,
                disableGlobalFilters: disableGlobalFilters
            );
        }
        else
        {
            selectedItems = await this.GetSelectedListDTOsAsync(
                oDataQueryOptions,
                skipAuthentication: skipAuthentication,
                disableDefaultDataLevelAccess: disableDefaultDataLevelAccess,
                disableGlobalFilters: disableGlobalFilters
            );
        }

        var export = await distributorFinancialRepository.PrintAsync(selectedItems);

        // Reset the stream position
        export.Position = 0;

        if (Request.Method == HttpMethods.Get)
            return new FileStreamResult(export, "application/pdf");

        return File(export, "application/pdf", "FinancialReport.pdf");
    }

    // What the secure base offers for one claim. The view, the print and the revisions would give out the whole claim,
    // and a save or a delete would change it, past the claim controller's rules.

    public override Task<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>> Post([FromBody] WarrantyClaimDTO dto)
        => Task.FromResult<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>>(StatusCode(StatusCodes.Status405MethodNotAllowed));

    public override Task<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>> Put(string key, [FromBody] WarrantyClaimDTO dto)
        => Task.FromResult<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>>(StatusCode(StatusCodes.Status405MethodNotAllowed));

    public override Task<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>> Delete(string key)
        => Task.FromResult<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>>(StatusCode(StatusCodes.Status405MethodNotAllowed));

    public override Task<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>> GetSingle(string key, [FromQuery] DateTimeOffset? asOf)
        => Task.FromResult<ActionResult<ShiftEntityResponse<WarrantyClaimDTO>>>(NotFound());

    public override Task<ActionResult<ODataDTO<List<RevisionDTO>>>> GetRevisions(string key, ODataQueryOptions<RevisionDTO> oDataQueryOptions)
        => Task.FromResult<ActionResult<ODataDTO<List<RevisionDTO>>>>(NotFound());

    public override Task<ActionResult> PrintToken(string key) => Task.FromResult<ActionResult>(NotFound());

    public override Task<ActionResult> Print(string key, [FromQuery] string? expires = null, [FromQuery] string? token = null)
        => Task.FromResult<ActionResult>(NotFound());

    public override Task<ActionResult> RevealPii(string key, string field) => Task.FromResult<ActionResult>(NotFound());

    public override Task<ActionResult> GetAttentionSignals(string key) => Task.FromResult<ActionResult>(NotFound());

    public override Task<ActionResult> ClearAttentionSignals(string key, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AttentionClearFilter? filter = null)
        => Task.FromResult<ActionResult>(NotFound());
}
