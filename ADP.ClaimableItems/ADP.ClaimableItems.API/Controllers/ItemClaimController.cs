using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data;
using ShiftSoftware.ADP.Cases.Shared;
using ShiftSoftware.ADP.Cases.Shared.DTOs;
using ShiftSoftware.ADP.Cases.Shared.Enums;
using ShiftSoftware.ADP.ClaimableItems.API.Extensions;
using ShiftSoftware.ADP.ClaimableItems.Data.Entities;
using ShiftSoftware.ADP.ClaimableItems.Data.Repositories;
using ShiftSoftware.ADP.ClaimableItems.Shared.DTOs.ItemClaim;
using ShiftSoftware.ADP.ClaimableItems.Shared.Localization;
using ShiftSoftware.ShiftEntity.Core;
using ShiftSoftware.ShiftEntity.Core.Services;
using ShiftSoftware.ShiftEntity.EFCore;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Model.Dtos;
using ShiftSoftware.ShiftEntity.Web;
using ShiftSoftware.TypeAuth.Core;
using System.Text;

namespace ShiftSoftware.ADP.ClaimableItems.API.Controllers;

/// <summary>
/// The item-claim controller, including the production hot path <c>POST {prefix}/ItemClaim/claim</c>
/// that the ADP vehicle-item-claim-form web component submits to. The wire contract is FROZEN:
/// multipart <c>payload</c> (LookupServices ItemClaimDTO JSON) +
/// repeated <c>document</c> files; 200 → <c>{Success, ID}</c>; error → <c>{Success:false, Message}</c>;
/// HMAC signature validated against the host's <c>ADPSigningSecreteKey</c> configuration value.
/// Org-specific concerns are consumer seams: <see cref="IItemClaimQRValidator"/> (QR/voucher policy)
/// and <see cref="IItemClaimFailureLogger"/> (failed-claim persistence).
/// </summary>
[Route("[controller]")]
public class ItemClaimController : ShiftEntitySecureControllerAsync<ItemClaimRepository, ItemClaim, ItemClaimListDTO, ItemClaimDTO>
{
    private readonly IConfiguration configuration;
    private readonly IStringLocalizer<ClaimableItemsResource> loc;
    private readonly AzureStorageService azureStorageService;
    private readonly ItemClaimRepository repository;
    private readonly ITypeAuthService typeAuthService;
    private readonly IOptions<ClaimableItemsApiOptions> options;
    private readonly IItemClaimQRValidator? qrValidator;
    private readonly IItemClaimFailureLogger? failureLogger;

    public ItemClaimController(
        IConfiguration configuration,
        IStringLocalizer<ClaimableItemsResource> loc,
        AzureStorageService azureStorageService,
        ItemClaimRepository itemClaimRepository,
        ITypeAuthService typeAuthService,
        IOptions<ClaimableItemsApiOptions> options,
        IItemClaimQRValidator? qrValidator = null,
        IItemClaimFailureLogger? failureLogger = null
    ) : base(options.Value.EnableClaimableItemsActionTreeAuthorization ? options.Value.ClaimingAction : null)
    {
        this.configuration = configuration;
        this.loc = loc;
        this.azureStorageService = azureStorageService;
        this.repository = itemClaimRepository;
        this.typeAuthService = typeAuthService;
        this.options = options;
        this.qrValidator = qrValidator;
        this.failureLogger = failureLogger;
    }

    // Voucher QR codes are typed on Cyrillic keyboard layouts in the field — normalize the hex
    // characters + separators. Harmless for correctly-typed input; kept in the module bug-for-bug.
    private static readonly Dictionary<char, char> HexInputNormalizationMap = new()
    {
        ['ф'] = 'a',
        ['и'] = 'b',
        ['с'] = 'c',
        ['в'] = 'd',
        ['у'] = 'e',
        ['а'] = 'f',

        ['б'] = ',',
        ['ю'] = ','
    };

    public static string NormalizeHexQrInput(string input)
    {
        var sb = new StringBuilder(input.Length);

        foreach (var ch in input)
        {
            if (HexInputNormalizationMap.TryGetValue(ch, out var mapped))
            {
                sb.Append(mapped);
            }
            else
            {
                sb.Append(ch); // Accept a-z, 0-9, commas that are already correct
            }
        }
        return sb.ToString();
    }

    // A claim is made by the endpoint below, from an item that the lookup signed together with its cost. A plain create
    // would take the status and the cost from the caller.
    public override Task<ActionResult<ShiftEntityResponse<ItemClaimDTO>>> Post([FromBody] ItemClaimDTO dto)
        => Task.FromResult<ActionResult<ShiftEntityResponse<ItemClaimDTO>>>(StatusCode(StatusCodes.Status405MethodNotAllowed));

    [HttpPost("claim")]
    public async Task<ActionResult<ShiftEntityResponse<ItemClaimDTO>>> Claim([FromForm] string payload, [FromForm] IFormFile[] document)
    {
        // The Claiming node is consumer-owned (D9), so the Write check runs imperatively against the
        // options-supplied action.
        if (options.Value.EnableClaimableItemsActionTreeAuthorization &&
            options.Value.ClaimingAction is not null &&
            !typeAuthService.Can(options.Value.ClaimingAction, Access.Write))
        {
            return Forbid();
        }

        try
        {
            var claimDTO = System.Text.Json.JsonSerializer.Deserialize<ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup.ItemClaimDTO>(
                payload,
                new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                })!;


            if (claimDTO.QRCode is not null)
                claimDTO.QRCode = NormalizeHexQrInput(claimDTO.QRCode!).ToLower();

            if (DateTime.UtcNow > claimDTO.ServiceItem.SignatureExpiry)
            {
                return Unauthorized(new { Success = false, Message = loc["Expired Signature. Please reload the items and claim again."].Value });
            }

            var adpSecreteSigningKey = this.configuration.GetValue<string>("ADPSigningSecreteKey")!;

            if (!claimDTO.ServiceItem!.ValidateSignature(claimDTO.VIN, adpSecreteSigningKey))
            {
                return Unauthorized(new { Success = false, Message = loc["Invalid signature."].Value });
            }

            // Claimable is part of what the signature covers, but a valid signature only proves the
            // lookup issued this item — not that it offered it. That distinction did not exist while
            // every item the lookup returned was claimable; now that locked and missed items are
            // returned too, so a customer can see what returning is worth, an untampered
            // Claimable:false item would otherwise walk straight through this endpoint.
            if (!claimDTO.ServiceItem.Claimable)
            {
                return BadRequest(new { Success = false, Message = loc["This item is not claimable yet."].Value });
            }

            if (!string.IsNullOrWhiteSpace(claimDTO.ServiceItem?.VehicleInspectionID))
            {
                // Inspection-based claims carry a voucher QR whose validity rules are org policy —
                // delegated to the consumer's validator. Fail closed when none is registered.
                if (this.qrValidator is null)
                    throw new InvalidOperationException(
                        "An inspection-based claim was received but no IItemClaimQRValidator is registered. Register one in the consumer's DI.");

                var qrError = await this.qrValidator.ValidateAsync(claimDTO, adpSecreteSigningKey);

                if (qrError is not null)
                {
                    return Unauthorized(new { Success = false, Message = qrError });
                }
            }

            List<ShiftFileDTO> attachments = new();

            foreach (var doc in document)
            {
                // Handle the file as needed (example: read to memory)
                if (doc != null && doc.Length > 0)
                {
                    using var stream = new MemoryStream();

                    await doc.CopyToAsync(stream);

                    var blobName = await this.azureStorageService.UploadAsync(
                        fileName: doc.FileName,
                        stream: stream
                    );

                    attachments.Add(new ShiftFileDTO
                    {
                        Name = doc.FileName,
                        ContentType = doc.ContentType,
                        Size = doc.Length,
                        Blob = blobName,
                    });
                }
            }

            var dto = new ItemClaimDTO
            {
                ClaimDate = DateTimeOffset.UtcNow,
                VIN = claimDTO.VIN!,
                InvoiceNumber = claimDTO.Invoice,
                JobNumber = claimDTO.JobNumber,
                QRCode = claimDTO.QRCode,
                Cost = claimDTO.ServiceItem?.Cost ?? 0m,
                ClaimableItem = new ShiftSoftware.ShiftEntity.Model.Dtos.ShiftEntitySelectDTO { Value = claimDTO.ServiceItem!.ServiceItemID.ToString() },
                PackageCode = claimDTO.ServiceItem!.PackageCode,
                Campaign = new ShiftSoftware.ShiftEntity.Model.Dtos.ShiftEntitySelectDTO { Value = claimDTO.ServiceItem!.CampaignID!.ToString()! },
                VehicleInspectionResult = claimDTO.ServiceItem?.VehicleInspectionID is null ? null : new ShiftSoftware.ShiftEntity.Model.Dtos.ShiftEntitySelectDTO { Value = claimDTO.ServiceItem!.VehicleInspectionID!.ToString() },
                Attachments = attachments,
                ClaimStatus = ShiftSoftware.ADP.Models.Enums.ClaimStatus.PendingProcess,
                ModelDescription = $"{claimDTO.VehicleSpecification?.ModelCode}{(claimDTO.VehicleSpecification?.ModelDescription is null ? "" : $" - {claimDTO.VehicleSpecification?.ModelDescription}")}",
                Katashiki = claimDTO.Identifiers?.Katashiki,
                CampaignVINEntry = claimDTO.ServiceItem?.CampaignVinEntryID is null ? null : new ShiftSoftware.ShiftEntity.Model.Dtos.ShiftEntitySelectDTO { Value = claimDTO.ServiceItem!.CampaignVinEntryID!.ToString() },
            };

            if (dto.VehicleInspectionResult is null && dto.CampaignVINEntry is null && string.IsNullOrWhiteSpace(dto.Katashiki))
            {
                //This should never happen, as ADP calculates eligibility based on either Katashiki, and the user serves the same item details back to this endpoint.
                //But we have seen some edge cases in the field where free service items come without Katashiki. To avoid that, we add this check.
                throw new Exception("Unknown edge case: Free Service Items coming without Katashiki");
            }

            try
            {
                var item = await this.repository.UpsertAsync(
                    entity: new(),
                    dto: dto,
                    actionType: ShiftSoftware.ShiftEntity.Core.ActionTypes.Insert,
                    userId: this.HttpContext.GetUserID(),
                    idempotencyKey: null,
                    disableDefaultDataLevelAccess: false,
                    disableGlobalFilters: false
                );

                this.repository.Add(item);

                try
                {
                    await this.repository.SaveChangesAsync();
                }
                catch (AfterCommitException saved)
                {
                    // The claim is saved: a failure here must not send the user to claim it again.
                    SavedWithFailure.Log(saved, HttpContext.RequestServices);

                    return Ok(new
                    {
                        Success = true,
                        ID = item.ID.ToString(),
                        Message = saved.SavedMessage(),
                        SavedWithFailure = true,
                    });
                }

                var tokenResult = await this.PrintToken(item.ID.ToString()) as OkObjectResult;

                return Ok(new
                {
                    Success = true,
                    ID = item.ID.ToString(),
                    //PrintURL intentionally not returned (the web component's print box only fires when it's
                    //present).
                });
            }
            catch (ShiftEntityException ex)
            {
                return BadRequest(new { Success = false, Message = ex.Message });
            }
        }
        catch (Exception ex)
        {
            if (this.failureLogger is not null)
                await this.failureLogger.LogAsync(payload, document.Select(d => (object)new { d.FileName, d.ContentType, d.Length }), ex);

            return BadRequest(new { Success = false, Message = "Something went wrong. The issue is logged and a technician will investigate it." });
        }
    }

    [HttpPost("UpdateStatus/{actionType}/{inputText?}")]
    [Authorize]
    public async Task<IActionResult> ProcessBatchAction([FromBody] ShiftSoftware.ShiftEntity.Model.Dtos.SelectStateDTO<ItemClaimListDTO> selectedItems, [FromRoute] ShiftSoftware.ADP.Cases.Shared.Enums.UpdateStatusActionTypes actionType, [FromRoute] string? inputText)
    {
        // An unknown action in the route binds as the enum's zero, SubmitToDistributor.
        if (ModelState.GetFieldValidationState(nameof(actionType)) == ModelValidationState.Invalid)
            return BadRequest(new ShiftEntityResponse<ItemClaimListDTO> { Message = new Message("Operation Prevented", "Unknown action.") });

        if (!Can(AccessFor(actionType)))
            return Forbid();

        var items = await this.GetSelectedEntitiesAsync(selectedItems);

        try
        {
            try
            {
                await this.repository.UpdateClaimStatusAsync(items, actionType, inputText);
            }
            catch (AfterCommitException saved)
            {
                return Ok(SavedWithFailure.Answer(saved, items.Select(x => new ItemClaimListDTO { }), HttpContext.RequestServices));
            }

            // NOTE: the Entity payload is a list of default-valued ItemClaimListDTOs the client never reads.
            return Ok(new ShiftEntityResponse<IEnumerable<ItemClaimListDTO>>()
            {
                Entity = items.Select(x => new ItemClaimListDTO { })
            });
        }
        catch (ShiftEntityException ex)
        {
            return StatusCode(ex.HttpStatusCode, new ShiftEntityResponse<ItemClaimDTO>
            {
                Message = ex.Message,
                Additional = ex.AdditionalData,
            });
        }
    }

    /// <summary>
    /// UpdateStatus for one claim, from its form: submitting it, accepting it, returning it with an error or rejecting
    /// it. Answers with the claim as it now reads.
    /// </summary>
    [HttpPost("{key}/action/{actionType}")]
    [Authorize]
    public async Task<IActionResult> ApplyAction(string key, [FromRoute] UpdateStatusActionTypes actionType, [FromBody] CaseActionDTO? action)
    {
        if (ModelState.GetFieldValidationState(nameof(actionType)) == ModelValidationState.Invalid || !ClaimActionAccess.IsFormAction(actionType))
            return BadRequest(new ShiftEntityResponse<ItemClaimDTO> { Message = new Message("Operation Prevented", "Unknown action.") });

        if (!Can(AccessFor(actionType)))
            return Forbid();

        return await RespondAsync(key, id => this.repository.ApplyActionAsync(id, actionType, action?.Comment));
    }

    /// <summary>Adds a note to a claim: a history line that moves nothing. Answers with the claim as it now reads.</summary>
    [HttpPost("{key}/note")]
    [Authorize]
    public async Task<IActionResult> AddNote(string key, [FromBody] CaseActionDTO? note)
    {
        if (!Can(Access.Write))
            return Forbid();

        return await RespondAsync(key, id => this.repository.AddNoteAsync(id, note?.Comment));
    }

    // The repository gives every other action to the distributor only, who may act on a claim that it only reads.
    private static Access AccessFor(UpdateStatusActionTypes actionType) =>
        actionType == UpdateStatusActionTypes.SubmitToDistributor ? Access.Write : Access.Read;

    private bool Can(Access access) =>
        !options.Value.EnableClaimableItemsActionTreeAuthorization || options.Value.ClaimingAction is not { } action || typeAuthService.Can(action, access);

    private async Task<IActionResult> RespondAsync(string key, Func<long, Task<ItemClaim>> apply)
    {
        var id = HttpContext.RequestServices.GetRequiredService<IHashIdService>().Decode<ItemClaimDTO>(key);

        try
        {
            return Ok(new ShiftEntityResponse<ItemClaimDTO>(await this.repository.ViewAsync(await apply(id))));
        }
        catch (AfterCommitException saved)
        {
            // The repository saved before the step that failed, so the claim reads as it now is.
            return Ok(SavedWithFailure.Answer(saved, await this.repository.ViewAsync((await this.repository.FindAsync(id))!), HttpContext.RequestServices));
        }
        catch (ShiftEntityException ex)
        {
            return StatusCode(ex.HttpStatusCode, new ShiftEntityResponse<ItemClaimDTO>
            {
                Message = ex.Message,
                Additional = ex.AdditionalData,
            });
        }
    }
}
