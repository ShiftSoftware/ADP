using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.WarrantyClaims.API.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.Financial;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ShiftEntity.Core.Attention;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using ShiftSoftware.ShiftEntity.Web;
using ShiftSoftware.TypeAuth.Core;

namespace ShiftSoftware.ADP.WarrantyClaims.API.Controllers;

/// <summary>
/// The dealer-side financial analytics list. Its route is frozen. It is a list only: every address that
/// reads one claim answers 404, and the repository refuses saves and deletes. A host may leave
/// <see cref="WarrantyClaimsApiOptions.DealerFinancialAction"/> null; the list then has only the
/// <see cref="WarrantyClaimsApiOptions.WarrantyClaimFinancialAction"/> read check.
/// </summary>
[Route("[controller]")]
public class DealerFinancialController : ShiftEntitySecureControllerAsync<DealerFinancialRepository, Data.Entities.WarrantyClaim, DealerFinancialListDTO, WarrantyClaimDTO>
{
    private readonly ITypeAuthService typeAuthService;
    private readonly IOptions<WarrantyClaimsApiOptions> options;

    public DealerFinancialController(ITypeAuthService typeAuthService, IOptions<WarrantyClaimsApiOptions> options)
        : base(options.Value.EnableWarrantyClaimsActionTreeAuthorization ? options.Value.DealerFinancialAction : null)
    {
        this.typeAuthService = typeAuthService;
        this.options = options;
    }

    public override async Task<ActionResult<ODataDTO<DealerFinancialListDTO>>> Get(ODataQueryOptions<DealerFinancialListDTO> oDataQueryOptions)
    {
        if (options.Value.EnableWarrantyClaimsActionTreeAuthorization &&
            options.Value.WarrantyClaimFinancialAction is not null &&
            !this.typeAuthService.CanRead(options.Value.WarrantyClaimFinancialAction))
            return Unauthorized();

        return await base.Get(oDataQueryOptions);
    }

    // What the secure base offers for one claim, except its save and its delete, which the repository refuses.
    // The view, the print and the revisions would give out the whole claim, past the claim controller's rules.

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
