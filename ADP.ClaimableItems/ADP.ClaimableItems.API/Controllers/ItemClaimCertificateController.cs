using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Entities;
using ShiftSoftware.ADP.Cases.Shared.DTOs.Certificate;
using ShiftSoftware.ADP.Cases.Data;
using ShiftSoftware.ADP.ClaimableItems.API.Extensions;
using ShiftSoftware.ADP.ClaimableItems.Data.Repositories;
using ShiftSoftware.ADP.ClaimableItems.Shared.DTOs.ItemClaim;
using ShiftSoftware.ADP.ClaimableItems.Shared.DTOs.ItemClaimCertificate;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Web;

namespace ShiftSoftware.ADP.ClaimableItems.API.Controllers;

/// <summary>
/// Item-claim certificate CRUD + the batch Invoice endpoint. Routes and the EntitySet name are frozen
/// via the controller name + route-prefix convention.
/// </summary>
[Route("[controller]")]
public class ItemClaimCertificateController : ShiftEntitySecureControllerAsync<ItemClaimCertificateRepository, Certificate, CertificateListDTO, ItemClaimCertificateDTO>
{
    private readonly ItemClaimCertificateRepository repository;

    public ItemClaimCertificateController(ItemClaimCertificateRepository repository, IOptions<ClaimableItemsApiOptions> options)
        : base(options.Value.EnableClaimableItemsActionTreeAuthorization ? options.Value.CertifyingAction : null)
    {
        this.repository = repository;
    }

    [HttpPost("Invoice/{invoiceDate}")]
    public async Task<IActionResult> Invoice([FromBody] ShiftSoftware.ShiftEntity.Model.Dtos.SelectStateDTO<CertificateListDTO> selectedItems, [FromRoute] DateTime invoiceDate)
    {
        var items = await this.GetSelectedEntitiesAsync(selectedItems);

        try
        {
            try
            {
                await this.repository.Invoice(items, invoiceDate);
            }
            catch (AfterCommitException saved)
            {
                return Ok(SavedWithFailure.Answer(saved, items.Select(x => new ItemClaimListDTO { }), HttpContext.RequestServices));
            }

            // NOTE: the Entity payload is a list of default-valued DTOs the client never reads.
            return Ok(new ShiftEntityResponse<IEnumerable<ItemClaimListDTO>>()
            {
                Entity = items.Select(x => new ItemClaimListDTO { })
            });
        }
        catch (ShiftEntityException ex)
        {
            return StatusCode(ex.HttpStatusCode, new ShiftEntityResponse<ItemClaimCertificateDTO>
            {
                Message = ex.Message,
                Additional = ex.AdditionalData,
            });
        }
    }
}
