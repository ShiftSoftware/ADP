using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShiftSoftware.ADP.Cases.Data.Entities;
using ShiftSoftware.ADP.Cases.Shared.DTOs.Certificate;
using ShiftSoftware.ADP.WarrantyClaims.API.Extensions;
using ShiftSoftware.ADP.WarrantyClaims.Data.Repositories;
using ShiftSoftware.ADP.WarrantyClaims.Shared;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.Certificate;
using ShiftSoftware.ShiftEntity.Model;
using ShiftSoftware.ShiftEntity.Web;

namespace ShiftSoftware.ADP.WarrantyClaims.API.Controllers;

[Route("[controller]")]
public class WarrantyInvoiceController : ShiftEntitySecureControllerAsync<WarrantyCertificateRepository, Certificate, CertificateListDTO, CertificateDTO>
{
    private readonly IWarrantyClaimsCapabilityProvider capabilityProvider;

    public WarrantyInvoiceController(WarrantyCertificateRepository repository, IOptions<WarrantyClaimsApiOptions> options, IWarrantyClaimsCapabilityProvider capabilityProvider)
        : base(options.Value.EnableWarrantyClaimsActionTreeAuthorization ? options.Value.InvoicesAction : null)
    {
        repository.IsInvoiceMode = true;
        this.capabilityProvider = capabilityProvider;
    }

    // The distributor makes the invoices (WarrantyCertificateController.Invoice), so only the distributor takes one back.
    public override async Task<ActionResult<ShiftEntityResponse<CertificateDTO>>> Delete(string key)
        => this.capabilityProvider.IsDistributor ? await base.Delete(key) : Forbid();
}
