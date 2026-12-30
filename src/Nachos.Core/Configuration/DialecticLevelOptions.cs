namespace Nachos.Core.Configuration;

/// <summary>
/// What one dialectic reasoning level may spend: the model profile it runs on, how many tool rounds it gets before the
/// answer is written, an output cap and the tools it offers.
/// </summary>
public sealed class DialecticLevelOptions
{
    /// <summary>
    /// The model profile (a key of <c>Llm:Profiles</c>) this level's calls use. Null uses the profile of the
    /// <c>dialectic</c> agent (<c>Llm:Agents:dialectic</c>, else the <c>default</c> profile).
    /// </summary>
    public string? Profile { get; set; }

    /// <summary>
    /// Tool rounds the model may take before the answer is written; at least 1. A round is one model call that asks for
    /// tools, plus running them.
    /// </summary>
    public int MaxToolIterations { get; set; }

    /// <summary>
    /// The most tokens one model call of this level may write. Null uses the profile's own limit; otherwise at least 1.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// The tools this level offers, by name, each at most once. Null offers every tool, except at <c>minimal</c>, which
    /// offers <c>search_conclusions</c> and <c>search_messages</c>; an empty list offers none. At <c>minimal</c> only those
    /// two names are allowed. Null by default, because the configuration binder appends to a non-null default array
    /// instead of replacing it.
    /// </summary>
    public string[]? Tools { get; set; }
}
