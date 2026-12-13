using MudBlazor;

namespace ShiftSoftware.ADP.Darlastic.Web;

/// <summary>Words and colours the review group pages share.</summary>
internal static class StewardText
{
    /// <summary>At or above this score the pages call a link a strong likeness: the closest calls, nearest the score
    /// at which the engine joins two records by itself.</summary>
    public const float StrongLikeness = 0.88f;

    public static string LikenessCue(float score) => score >= StrongLikeness ? "Strong likeness" : "Borderline";

    public static Color ScoreColor(float score) => score switch
    {
        >= StrongLikeness => Color.Warning,
        >= 0.84f => Color.Info,
        _ => Color.Default,
    };

    /// <summary>A field key of a link ("phone", "national-id", ...) in words.</summary>
    public static string Field(string key) => key switch
    {
        "phone" => "phone",
        "national-id" => "national ID",
        "name" => "name",
        "email" => "e-mail",
        "city" => "city",
        _ => key,
    };
}
