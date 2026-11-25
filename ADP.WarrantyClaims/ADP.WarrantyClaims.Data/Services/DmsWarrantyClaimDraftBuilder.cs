using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Service;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Constants;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;
using ShiftSoftware.ADP.WarrantyClaims.Shared.Enums;
using System.Text;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Services;

/// <summary>
/// Turns a DMS work order into the claim a dealer would otherwise type in: everything the work order and the
/// lookups can tell, and nothing they cannot. No I/O: the caller passes what the lookups returned, so the rules
/// are testable on their own.
/// <para>
/// What the dealer still has to complete before saving the claim on the form: the pay codes, the part local flags and
/// the OFP part, and Condition, Cause and Remedy rewritten in English (they are exported to the manufacturer) from the
/// work order's labor text they are pre-filled with.
/// </para>
/// <para>
/// When the vehicle's brand is not known (no <see cref="DmsWarrantyClaimDraftRequest.Franchise"/>) the draft is still
/// made: the franchise is left for the dealer, and since the flat-rate manual is per brand, every labor code of the
/// work order is claimed without hours instead of only the ones the manual knows.
/// </para>
/// </summary>
public static class DmsWarrantyClaimDraftBuilder
{
    public static WarrantyClaimDTO Build(
        DmsWarrantyClaimDraftRequest request,
        IReadOnlyList<FlatRateDTO> flatRates,
        IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO?> partPrices,
        DateTime? deliveryDate,
        WarrantyRatesDTO? rates)
    {
        var vin = (request.VIN ?? "").Trim().ToUpperInvariant();

        if (vin.Length != 17)
            throw new ArgumentException($"A DMS draft needs a 17-character VIN, got '{request.VIN}'.", nameof(request));

        var labor = BuildLaborLines(request, flatRates, out var notInFlatRate);
        var parts = BuildPartLines(request, partPrices);
        var laborText = LaborText(request);

        return new WarrantyClaimDTO
        {
            WarrantyType = WarrantyTypes.VE.Key,
            OperationType = OperationTypes.General,
            // Empty when the brand is not known: the form requires it, so the dealer picks it before saving.
            Franchise = KnowsBrand(request) ? request.Franchise!.Trim() : "",
            YearModel = request.YearModel,

            // A 17-character VIN is WMI (3) + VDS (5) + check digit (1) + VIS (8), the split the form expects
            // when the check digit is given.
            VIN_WMI = vin[..3],
            VIN_VDS = vin[3..8],
            VIN_CD = vin[8..9],
            VIN_VIS = vin[9..],

            RepairOrderNo = request.RepairOrderNo?.Trim() ?? "",
            RepairDate = request.RepairDate,
            RepairCompletionDate = request.RepairCompletionDate ?? request.RepairDate,
            Odometer = request.Odometer,
            DeliveryDate = deliveryDate,

            // Pre-filled with the work order's labor text (the DMS SERTEXT), which the dealer rewrites on the form.
            Condition = laborText,
            Cause = laborText,
            Remedy = laborText,

            PRR1 = rates?.PRR ?? 0,
            LaborExchangeRate = rates?.LaborExchangeRate ?? 0,
            SubletExchangeRate = rates?.SubletExchangeRate ?? 0,
            PartExchangeRate = rates?.PartExchangeRate ?? 0,

            WarrantyClaimLaborLines = labor,
            WarrantyClaimPartLines = parts,

            DmsLaborText = BuildDmsText(request, notInFlatRate),
        };
    }

    /// <summary>
    /// One claim line per distinct labor code the flat-rate manual knows, with its hours for the model year; without
    /// the brand, one line per distinct labor code, without hours. The main operation is the line with the most
    /// hours; on a tie (or with no hours at all) the first one.
    /// </summary>
    private static List<WarrantyClaimLaborLineDTO> BuildLaborLines(
        DmsWarrantyClaimDraftRequest request, IReadOnlyList<FlatRateDTO> flatRates, out HashSet<string> notInFlatRate)
    {
        var byCode = flatRates
            .Where(x => !string.IsNullOrWhiteSpace(x.LaborCode))
            .GroupBy(x => Normalize(x.LaborCode))
            .ToDictionary(x => x.Key, x => x.First());

        var year = request.YearModel?.ToString();
        var checkFlatRate = KnowsBrand(request);

        var lines = new List<WarrantyClaimLaborLineDTO>();
        notInFlatRate = new(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var dmsLabor in request.Labor)
        {
            var code = Normalize(dmsLabor.LaborCode);

            if (code.Length == 0 || !seen.Add(code))
                continue;

            if (!checkFlatRate)
            {
                lines.Add(new WarrantyClaimLaborLineDTO { OperationNumber = code, PayCode = NotChosen });
                continue;
            }

            if (!byCode.TryGetValue(code, out var flatRate))
            {
                notInFlatRate.Add(code);
                continue;
            }

            decimal? hour = null;

            if (year is not null && flatRate.Times is not null && flatRate.Times.TryGetValue(year, out var time))
                hour = time;

            lines.Add(new WarrantyClaimLaborLineDTO
            {
                OperationNumber = flatRate.LaborCode,
                Hour = hour,
                PayCode = NotChosen,
            });
        }

        if (lines.Count > 0)
        {
            var main = lines.Aggregate((best, x) => (x.Hour ?? -1) > (best.Hour ?? -1) ? x : best);
            main.MainOperation = true;
        }

        return lines;
    }

    /// <summary>
    /// One claim line per distinct part number, the DMS quantities added up and rounded up to a whole number.
    /// Description and price come from the part lookup; the DMS description stands in when the lookup has none.
    /// </summary>
    private static List<WarrantyClaimPartLineDTO> BuildPartLines(
        DmsWarrantyClaimDraftRequest request, IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO?> partPrices)
    {
        return request.Parts
            .Where(x => !string.IsNullOrWhiteSpace(x.PartNumber))
            .GroupBy(x => x.PartNumber.Trim())
            .Select(group =>
            {
                var quantity = group.Sum(x => x.Quantity);
                var lookup = partPrices.GetValueOrDefault(group.Key);

                return new
                {
                    Quantity = quantity,
                    Line = new WarrantyClaimPartLineDTO
                    {
                        PartNumber = group.Key,
                        Qty = (int)Math.Ceiling(quantity),
                        PartDescription = FirstNonEmpty(lookup?.PartDescription, group.Select(x => x.Description).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))),
                        Price = lookup?.WarrantyPrice,
                        FoundInLookup = lookup is not null,
                        PayCode = NotChosen,
                        LocalF = NotChosen,
                    },
                };
            })
            .Where(x => x.Quantity > 0)
            .Select(x => x.Line)
            .ToList();
    }

    /// <summary>The descriptions of the work order's labor, each once, in work order order: "" when it has none.</summary>
    private static string LaborText(DmsWarrantyClaimDraftRequest request) =>
        string.Join("; ", request.Labor
            .Select(x => x.Description?.Trim())
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>The work order as the DMS describes it, for the dealer's reference on the form.</summary>
    private static string? BuildDmsText(DmsWarrantyClaimDraftRequest request, HashSet<string> notInFlatRate)
    {
        var text = new StringBuilder();

        if (request.Labor.Count > 0)
        {
            text.AppendLine("Labor:");

            foreach (var labor in request.Labor)
            {
                var code = labor.LaborCode?.Trim();
                var flag = notInFlatRate.Contains(Normalize(code)) ? " [not in flat rate, not claimed]" : "";

                text.AppendLine($"- {code} {labor.Description?.Trim()}{flag}".TrimEnd());
            }
        }

        if (request.Parts.Count > 0)
        {
            text.AppendLine("Parts:");

            foreach (var part in request.Parts)
                text.AppendLine($"- {part.PartNumber?.Trim()} x {part.Quantity:0.###} {part.Description?.Trim()}".TrimEnd());
        }

        return text.Length == 0 ? null : text.ToString().TrimEnd();
    }

    /// <summary>Toyota or Lexus: the brands the flat-rate manual and the claim know.</summary>
    private static bool KnowsBrand(DmsWarrantyClaimDraftRequest request) =>
        Franchises.FlatRateBrandHashId(request.Franchise?.Trim()).Length > 0;

    /// <summary>
    /// A pay code or local flag the dealer still has to choose: empty rather than null, since the columns are NOT NULL.
    /// The form requires them before it saves.
    /// </summary>
    private const string NotChosen = "";

    private static string Normalize(string? code) => (code ?? "").Trim().ToUpperInvariant();

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
}
