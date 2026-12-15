using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nachos.Evals;

/// <summary>
/// The JSON shape shared by the corpora, the pricing file and the results: snake_case names, kebab-case enum names, and
/// strict reading (an unknown property, a missing required one or a null where none is allowed is an error).
/// </summary>
internal static class EvalJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        WriteIndented = true,
        IndentSize = 2,
    };

    /// <summary>The name an enum value is written with, exactly as <see cref="Options"/> writes it.</summary>
    public static string Name<TEnum>(TEnum value)
        where TEnum : struct, Enum =>
        JsonNamingPolicy.KebabCaseLower.ConvertName(value.ToString());
}
