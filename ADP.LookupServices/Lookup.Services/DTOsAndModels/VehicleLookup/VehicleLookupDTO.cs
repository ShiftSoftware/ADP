using Newtonsoft.Json;
using ShiftSoftware.ADP.Lookup.Services.Diagnostics;
using ShiftSoftware.ADP.Models;
using ShiftSoftware.ADP.Models.JsonConverters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace ShiftSoftware.ADP.Lookup.Services.DTOsAndModels.VehicleLookup;

/// <summary>
/// The main result returned by the vehicle lookup service.
/// Contains all vehicle data including identifiers, sale information, warranty, service history, service items, accessories, and safety recalls.
/// </summary>
[TypeScriptModel]
[Docable]
public class VehicleLookupDTO
{
    /// <summary>Server-resolved host classifications. Labels are display-only.</summary>
    public IReadOnlyList<VehicleClassificationDTO> Classifications { get; set; } = Array.Empty<VehicleClassificationDTO>();

    /// <summary>
    /// The Vehicle Identification Number (VIN) that was looked up.
    /// </summary>
    public string VIN { get; set; } = default!;

    /// <summary>
    /// The vehicle's <see cref="VehicleIdentifiersDTO">identifiers</see> (VIN, Variant, Katashiki, Color, Trim, Brand).
    /// </summary>
    public VehicleIdentifiersDTO Identifiers { get; set; }

    /// <summary>
    /// The vehicle's <see cref="VehicleSaleInformation">sale information</see> including invoice date, dealer, and broker details.
    /// </summary>
    public VehicleSaleInformation SaleInformation { get; set; }

    /// <summary>
    /// A list of <see cref="PaintThicknessInspectionDTO">paint thickness inspections</see> performed on this vehicle.
    /// </summary>
    public IEnumerable<PaintThicknessInspectionDTO> PaintThicknessInspections { get; set; }

    /// <summary>
    /// Whether a <b>Paint Thickness Certificate</b> can be produced for this vehicle: the distributor has an
    /// invoiced entry and a PDI paint-thickness inspection exists strictly before that invoice date.
    /// Lets UIs decide whether to offer the certificate (e.g. a print button) without re-implementing the
    /// anchor logic client-side.
    /// </summary>
    public bool PaintThicknessCertificateAvailable { get; set; }

    /// <summary>
    /// Signed public URLs that serve the Paint Thickness Certificate — one
    /// <see cref="PaintThicknessCertificateUrlDTO">entry</see> per print language the issuing host
    /// supports (the host owns the template set, so it declares the languages by what it issues
    /// here; list order is display order). The same kind of links the printed certificate's QR
    /// carries. Set only when <see cref="PaintThicknessCertificateAvailable"/> is true, the
    /// request opted in via
    /// <c>VehicleLookupRequestOptions.GeneratePaintThicknessCertificateUrls</c> (the endpoint's
    /// server-side permission check), and the host configured
    /// <c>LookupOptions.PaintThicknessCertificateUrlsResolver</c>. UIs render a print menu from
    /// the list and simply open the chosen URL in a new tab — no authenticated download round-trip.
    /// </summary>
    public List<PaintThicknessCertificateUrlDTO> PaintThicknessCertificateUrls { get; set; }

    [DocIgnore]
    [Obsolete("This property is deprecated. Use PaintThicknessInspections instead.")]
    public LegacyPaintThicknessDTO PaintThickness { get; set; }

    /// <summary>
    /// Indicates whether the vehicle is authorized (has official VIN entries or SSC records).
    /// </summary>
    public bool IsAuthorized { get; set; }

    /// <summary>
    /// What the VIN's first 8 characters say about a vehicle the distributor has no record of. Set only when
    /// <see cref="IsAuthorized"/> is false, the request asked for it and the host has a row for those characters.
    /// It is inferred, so nothing else reads it: <see cref="Identifiers"/>, <see cref="VehicleSpecification"/>
    /// and everything derived from them stay empty.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VehicleVinDecodeDTO VinDecode { get; set; }

    /// <summary>
    /// What the manufacturer says about this VIN, for an authorized and an unauthorized vehicle alike. Set only
    /// when the request asked for it and the host has such a record. It never makes a VIN authorized. It is kept
    /// apart from the distributor's record: <see cref="Identifiers"/> and <see cref="VehicleSpecification"/>
    /// take from it only the fields named in <see cref="VehicleManufacturerRecordDTO.UsedFor"/>, and nothing
    /// for a VIN the distributor has no record of.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VehicleManufacturerRecordDTO ManufacturerRecord { get; set; }

    /// <summary>
    /// The vehicle's <see cref="VehicleWarrantyDTO">warranty information</see> including start/end dates and extended warranty.
    /// </summary>
    public VehicleWarrantyDTO Warranty { get; set; }

    /// <summary>
    /// The next scheduled service date for this vehicle.
    /// </summary>
    [JsonCustomDateTime("yyyy-MM-dd")]
    public DateTime? NextServiceDate { get; set; }

    /// <summary>
    /// The vehicle's <see cref="VehicleServiceHistoryDTO">service history</see> — a list of past service invoices with labor and part lines.
    /// </summary>
    public IEnumerable<VehicleServiceHistoryDTO> ServiceHistory { get; set; }

    [DocIgnore]
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SSCLogId { get; set; }

    /// <summary>
    /// A list of <see cref="SscDTO">Special Service Campaigns (SSC)</see> / safety recalls affecting this vehicle.
    /// </summary>
    public IEnumerable<SscDTO> SSC { get; set; }

    /// <summary>
    /// Parsed <see cref="VehicleVariantInfoDTO">variant information</see> (ModelCode, SFX, ModelYear) derived from the Variant string.
    /// </summary>
    public VehicleVariantInfoDTO VehicleVariantInfo
    {
        get
        {
            try
            {
                var variant = Identifiers?.Variant;

                if (!string.IsNullOrWhiteSpace(variant))
                {
                    var modelCode = variant.Substring(0, variant.Length - 8);
                    var sfx = variant.Substring(variant.Length - 8, 2);
                    var yearModel = variant.Substring(variant.Length - 6, 4);

                    return new VehicleVariantInfoDTO
                    {
                        ModelCode = modelCode,
                        SFX = sfx,
                        ModelYear = int.Parse(yearModel)
                    };
                }
                else
                {
                    return new VehicleVariantInfoDTO
                    {
                        ModelCode = this.VehicleSpecification?.ModelCode,
                        ModelYear = this.VehicleSpecification?.ModelYear,
                        SFX = null,
                    };
                }
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The vehicle's <see cref="VehicleSpecificationDTO">technical specifications</see> (model, body, engine, transmission, colors).
    /// </summary>
    public VehicleSpecificationDTO VehicleSpecification { get; set; }

    /// <summary>
    /// The <see cref="VehicleServiceItemDTO">service items</see> available for this vehicle (free and paid).
    /// </summary>
    public IEnumerable<VehicleServiceItemDTO> ServiceItems { get; set; }

    /// <summary>
    /// The <see cref="AccessoryDTO">accessories</see> installed on this vehicle.
    /// </summary>
    public IEnumerable<AccessoryDTO> Accessories { get; set; }

    /// <summary>
    /// Diagnostic trace of the service-item evaluator (filters, expansions, status,
    /// post-processing). Populated only when
    /// <see cref="VehicleLookupRequestOptions.TraceServiceItemEvaluation"/> is true.
    /// Excluded from production responses and from the generated TypeScript model.
    /// Render via <see cref="ServiceItemTraceRenderer"/>.
    /// </summary>
    [DocIgnore]
    [TypeScriptIgnore]
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ServiceItemTrace ServiceItemTrace { get; set; }

    /// <summary>
    /// The model's <see cref="VehicleServiceMenuDTO">service menu</see> — the DMS menu codes, labour codes and
    /// prices for every service this vehicle's model offers, looked up by <see cref="BasicModelCode"/>. Null
    /// unless the request asked for it via <see cref="VehicleServiceMenuRequestOptions.Include"/>. When
    /// present, read <see cref="VehicleServiceMenuDTO.Status"/> first: an empty service list has several
    /// distinct causes and only the status tells them apart. A menu fault never fails the vehicle lookup.
    /// </summary>
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VehicleServiceMenuDTO ServiceMenu { get; set; }

    /// <summary>
    /// The basic model code extracted from the Katashiki (first segment before the hyphen, with trailing L/R removed).
    /// Also the key the <see cref="ServiceMenu">service menu</see> joins on.
    /// </summary>
    public string BasicModelCode
    {
        get
        {
            // Null-safe on Identifiers: this getter is read on the lookup path (the service-menu join) and is
            // also reachable on a deserialized DTO, where nothing guarantees the identifiers survived.
            if (string.IsNullOrWhiteSpace(Identifiers?.Katashiki))
                return null;

            var partOne = Identifiers.Katashiki.Split('-')[0];

            //Remove L and R at the end if length more than 5
            if (partOne.Length > 5 && (partOne.Last() == 'L' || partOne.Last() == 'R'))
                partOne = partOne.Substring(0, partOne.Length - 1);

            return partOne;
        }
    }
}