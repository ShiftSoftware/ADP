using ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.Service;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs;
using ShiftSoftware.ADP.WarrantyClaims.Shared.DTOs.WarrantyClaim;

namespace ShiftSoftware.ADP.WarrantyClaims.Data.Services;

/// <summary>
/// Turns a <see cref="WarrantyClaimDraftRequest"/> into the claim a dealer would otherwise type in: what the
/// request says, plus what the lookups know (flat-rate hours, part descriptions and prices, the delivery date,
/// the warranty rates). It decides nothing about the business: the kind of claim, the pay codes and the texts
/// are the request's, and whatever the request leaves empty stays empty for the dealer. No I/O: the caller
/// passes what the lookups returned.
/// </summary>
public static class WarrantyClaimDraftBuilder
{
    /// <param name="flatRates">
    /// The flat-rate manual for the vehicle, or null when it could not be read (the brand is not known). With
    /// a manual, only the labor codes it knows are claimed. Without one, every labor code is, without hours.
    /// </param>
    /// <param name="laborCodesNotInFlatRate">The request's labor codes the manual does not know.</param>
    public static WarrantyClaimDTO Build(
        WarrantyClaimDraftRequest request,
        IReadOnlyList<FlatRateDTO>? flatRates,
        IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO> partPrices,
        DateTime? deliveryDate,
        WarrantyRatesDTO? rates,
        out List<string> laborCodesNotInFlatRate)
    {
        var vin = (request.VIN ?? "").Trim().ToUpperInvariant();

        if (vin.Length != 17)
            throw new ArgumentException($"A draft needs a 17-character VIN, got '{request.VIN}'.", nameof(request));

        if (string.IsNullOrWhiteSpace(request.WarrantyType))
            throw new ArgumentException("A draft needs its warranty type.", nameof(request));

        return new WarrantyClaimDTO
        {
            WarrantyType = request.WarrantyType.Trim(),
            OperationType = request.OperationType,
            // Empty when the brand is not known: the form requires it, so the dealer picks it before saving.
            Franchise = request.Franchise?.Trim() ?? "",
            YearModel = request.YearModel,

            // WMI (3) + VDS (5) + check digit (1) + VIS (8).
            VIN_WMI = vin[..3],
            VIN_VDS = vin[3..8],
            VIN_CD = vin[8..9],
            VIN_VIS = vin[9..],

            RepairOrderNo = request.RepairOrderNo?.Trim() ?? "",
            RepairDate = request.RepairDate,
            RepairCompletionDate = request.RepairCompletionDate ?? request.RepairDate,
            Odometer = request.Odometer,
            DeliveryDate = deliveryDate,

            // Empty rather than null: the columns take no null.
            Condition = request.Condition?.Trim() ?? "",
            Cause = request.Cause?.Trim() ?? "",
            Remedy = request.Remedy?.Trim() ?? "",

            PRR1 = rates?.PRR ?? 0,
            LaborExchangeRate = rates?.LaborExchangeRate ?? 0,
            SubletExchangeRate = rates?.SubletExchangeRate ?? 0,
            PartExchangeRate = rates?.PartExchangeRate ?? 0,

            WarrantyClaimLaborLines = BuildLaborLines(request, flatRates, out laborCodesNotInFlatRate),
            WarrantyClaimPartLines = BuildPartLines(request, partPrices),
        };
    }

    /// <summary>
    /// One line per distinct labor code, the first mention of a code deciding its pay code. The main operation
    /// is the one the request marks; with none marked, or several, the line with the most hours, and on a tie
    /// the first.
    /// </summary>
    private static List<WarrantyClaimLaborLineDTO> BuildLaborLines(
        WarrantyClaimDraftRequest request, IReadOnlyList<FlatRateDTO>? flatRates, out List<string> notInFlatRate)
    {
        var byCode = flatRates?
            .Where(x => !string.IsNullOrWhiteSpace(x.LaborCode))
            .GroupBy(x => Normalize(x.LaborCode))
            .ToDictionary(x => x.Key, x => x.First());

        var year = request.YearModel?.ToString();

        var lines = new List<WarrantyClaimLaborLineDTO>();
        var marked = new List<WarrantyClaimLaborLineDTO>();
        notInFlatRate = new();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var labor in request.Labor)
        {
            var code = Normalize(labor.LaborCode);

            if (code.Length == 0 || !seen.Add(code))
                continue;

            var line = new WarrantyClaimLaborLineDTO { OperationNumber = code, PayCode = labor.PayCode?.Trim() ?? "" };

            if (byCode is not null)
            {
                if (!byCode.TryGetValue(code, out var flatRate))
                {
                    notInFlatRate.Add(code);
                    continue;
                }

                line.OperationNumber = flatRate.LaborCode;

                if (year is not null && flatRate.Times is not null && flatRate.Times.TryGetValue(year, out var time))
                    line.Hour = time;
            }

            lines.Add(line);

            if (labor.MainOperation)
                marked.Add(line);
        }

        if (marked.Count == 1)
            marked[0].MainOperation = true;
        else if (lines.Count > 0)
            lines.Aggregate((best, x) => (x.Hour ?? -1) > (best.Hour ?? -1) ? x : best).MainOperation = true;

        return lines;
    }

    /// <summary>
    /// One line per distinct part number, its quantities added up and rounded up to a whole number (a claim
    /// counts whole parts). A line counts as found in the lookup, which locks its price on the form, only when
    /// the lookup priced it.
    /// </summary>
    private static List<WarrantyClaimPartLineDTO> BuildPartLines(
        WarrantyClaimDraftRequest request, IReadOnlyDictionary<string, WarrantyClaimPartPriceDTO> partPrices)
    {
        return request.Parts
            .Where(x => !string.IsNullOrWhiteSpace(x.PartNumber))
            .GroupBy(x => x.PartNumber.Trim())
            .Select(group => new { Quantity = group.Sum(x => x.Quantity), Lookup = partPrices.GetValueOrDefault(group.Key), Lines = group })
            .Where(x => x.Quantity > 0)
            .Select(x => new WarrantyClaimPartLineDTO
            {
                PartNumber = x.Lines.Key,
                Qty = (int)Math.Ceiling(x.Quantity),
                PartDescription = FirstNonEmpty([x.Lookup?.PartDescription, .. x.Lines.Select(y => y.Description)]),
                Price = x.Lookup?.WarrantyPrice,
                FoundInLookup = x.Lookup?.WarrantyPrice > 0,
                // Empty rather than null: the columns take no null.
                PayCode = FirstNonEmpty(x.Lines.Select(y => y.PayCode))?.Trim() ?? "",
                LocalF = FirstNonEmpty(x.Lines.Select(y => y.LocalFlag))?.Trim() ?? "",
            })
            .ToList();
    }

    private static string Normalize(string? code) => (code ?? "").Trim().ToUpperInvariant();

    private static string? FirstNonEmpty(IEnumerable<string?> values) =>
        values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
}
