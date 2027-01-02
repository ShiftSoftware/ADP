using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.ClaimableItems.API.Extensions;
using ShiftSoftware.ADP.ClaimableItems.Data.Entities;
using ShiftSoftware.ADP.ClaimableItems.Data.Repositories;
using ShiftSoftware.ADP.ClaimableItems.Shared.DTOs.Campaign;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Web;
using ShiftSoftware.TypeAuth.Core;

namespace ShiftSoftware.ADP.ClaimableItems.API.Controllers;

// Route/EntitySet name "ServiceCampaign" is frozen so the admin Blazor list keeps resolving.
// base(null): every signed-in user reads the campaigns, because the claim pages filter by campaign. Changing one needs
// the permission of the item setup, which a campaign is part of.
[Route("[controller]")]
public class ServiceCampaignController : ShiftEntitySecureControllerAsync<CampaignRepository, Campaign, CampaignListDTO, CampaignDTO>
{
    private readonly ITypeAuthService typeAuthService;
    private readonly IOptions<ClaimableItemsApiOptions> options;

    public ServiceCampaignController(ITypeAuthService typeAuthService, IOptions<ClaimableItemsApiOptions> options) : base(null)
    {
        this.typeAuthService = typeAuthService;
        this.options = options;
    }

    public override async Task<ActionResult<ShiftEntityResponse<CampaignDTO>>> Post([FromBody] CampaignDTO dto)
        => Can(Access.Write) ? await base.Post(dto) : Forbid();

    public override async Task<ActionResult<ShiftEntityResponse<CampaignDTO>>> Put(string key, [FromBody] CampaignDTO dto)
        => Can(Access.Write) ? await base.Put(key, dto) : Forbid();

    public override async Task<ActionResult<ShiftEntityResponse<CampaignDTO>>> Delete(string key)
        => Can(Access.Delete) ? await base.Delete(key) : Forbid();

    private bool Can(Access access) =>
        !options.Value.EnableClaimableItemsActionTreeAuthorization || options.Value.ClaimableItemSetupAction is not { } action || typeAuthService.Can(action, access);
}
