namespace ShiftSoftware.ADP.WarrantyClaims.Shared.Constants;

public static class Franchises
{
    public static readonly KeyValuePair<string, string> Toyota = new("TYT", "Toyota");
    public static readonly KeyValuePair<string, string> Lexus = new("LEX", "Lexus");

    /// <summary>
    /// The brand hash id the flat-rate lookup (<see cref="IFlatRateProvider"/>) takes for a franchise, or an
    /// empty string for an unknown one. Shared by the claim form and the server-side DMS draft.
    /// </summary>
    public static string FlatRateBrandHashId(string? franchise) =>
        franchise == Toyota.Key ? "bArLe" :
        franchise == Lexus.Key ? "xAYGe" :
        "";

    /// <summary>
    /// The franchise of an Identity brand hash id (a vehicle's <c>BrandHashID</c>), or null for any other brand.
    /// The reverse of <see cref="FlatRateBrandHashId"/>.
    /// </summary>
    public static string? FromBrandHashId(string? brandHashId) =>
        brandHashId == "bArLe" ? Toyota.Key :
        brandHashId == "xAYGe" ? Lexus.Key :
        null;
}
