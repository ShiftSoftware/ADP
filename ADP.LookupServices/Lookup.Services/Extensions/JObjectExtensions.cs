using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ShiftSoftware.ADP.Lookup.Services.Extensions;

internal static class JObjectExtensions
{
    /// <summary>
    /// <see cref="JToken.ToObject{T}()"/> with the decimals of <see cref="DecimalConversion"/>. A parsed document
    /// holds a number with a fraction as a double, unless the host's serializer reads it as a decimal; then the
    /// decimal is used as it is.
    /// </summary>
    public static T ToModel<T>(this JObject document)
    {
        using var reader = new DocumentReader(document);

        return JsonSerializer.CreateDefault().Deserialize<T>(reader);
    }

    private sealed class DocumentReader(JToken token) : JTokenReader(token)
    {
        public override decimal? ReadAsDecimal()
        {
            var value = base.ReadAsDecimal();

            if (value is null || CurrentToken is not JValue { Value: double or float } stored)
                return value;

            value = DecimalConversion.ToDecimal(stored.Value);
            SetToken(JsonToken.Float, value, false);

            return value;
        }
    }
}
