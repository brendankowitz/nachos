using System.Text.Json;

namespace Nachos.Evals;

/// <summary>
/// The owner's prices, <c>{ "&lt;model&gt;": { "input_per_million": n, "output_per_million": n } }</c>, supplied at run or
/// report time and never committed. A name matches a usage row's model, as recorded, ignoring case; nothing maps a model to
/// a deployment alias, so a price listed under a deployment name applies only to rows that recorded that name.
/// </summary>
internal sealed class PricingFile
{
    private const decimal Million = 1_000_000m;

    private readonly Dictionary<string, ModelPrice> _prices;

    private PricingFile(Dictionary<string, ModelPrice> prices)
    {
        _prices = prices;
    }

    /// <exception cref="InvalidDataException">The JSON is malformed, a price is missing or negative, or a name is empty or repeated.</exception>
    public static PricingFile Parse(string json)
    {
        Dictionary<string, ModelPrice>? prices;
        try
        {
            prices = JsonSerializer.Deserialize<Dictionary<string, ModelPrice>>(json, EvalJson.Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The pricing file does not match its format: {ex.Message}", ex);
        }

        if (prices is null)
        {
            throw new InvalidDataException("The pricing file is JSON null.");
        }

        var byModel = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        foreach (var (model, price) in prices)
        {
            // A null entry gets past the serializer: nullable annotations are not enforced on dictionary values.
            if (string.IsNullOrWhiteSpace(model) || price is null || price.InputPerMillion < 0 || price.OutputPerMillion < 0)
            {
                throw new InvalidDataException(
                    $"The pricing file's entry '{model}' needs a model name and non-negative input_per_million and output_per_million.");
            }

            if (!byModel.TryAdd(model, price))
            {
                throw new InvalidDataException($"The pricing file lists '{model}' twice (names match ignoring case).");
            }
        }

        return new PricingFile(byModel);
    }

    /// <inheritdoc cref="Parse"/>
    public static PricingFile Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Tokens × the model's prices; null ("not priced") for a model the file does not list or <see cref="UsageRecorder.UnknownModel"/>.</summary>
    public decimal? CostOf(string model, long inputTokens, long outputTokens) =>
        model != UsageRecorder.UnknownModel && _prices.TryGetValue(model, out var price)
            ? (inputTokens * price.InputPerMillion + outputTokens * price.OutputPerMillion) / Million
            : null;
}

internal sealed record ModelPrice(decimal InputPerMillion, decimal OutputPerMillion);
