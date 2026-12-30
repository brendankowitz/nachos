namespace Nachos.Core.Llm;

/// <summary>
/// The provider a request has settled on: the index of the link in a <see cref="NachosFallbackChatClient"/> chain that
/// answered its first successful call (a first call that fails non-transiently leaves the pin unset). Once set, every
/// later call of the request goes to that link only, with no fallback.
/// A pin belongs to one request, whose calls run one at a time (concurrent calls before the pin is set may pick different
/// links, which <see cref="Set"/> rejects as a bug), and to one pipeline/chain: its link index means nothing in another.
/// It travels in <c>ChatOptions.AdditionalProperties</c> under <see cref="PropertyKey"/>; it is a reference type so that
/// <c>ChatOptions.Clone()</c>, which copies the property references, still shares one pin across the request's calls.
/// </summary>
public sealed class FallbackPin
{
    public const string PropertyKey = "nachos.llm.fallback_pin";

    private readonly Lock _gate = new();
    private int? _link;

    /// <summary>The chosen link (0 is the primary), or <see langword="null"/> while no call of the request has succeeded.</summary>
    public int? Link
    {
        get
        {
            lock (_gate)
            {
                return _link;
            }
        }
    }

    /// <summary>Records the answering link. Setting the same link again is a no-op.</summary>
    /// <exception cref="InvalidOperationException">The pin is already set to a different link; a request has one provider, so this is a bug.</exception>
    public void Set(int link)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(link);
        lock (_gate)
        {
            if (_link is { } existing && existing != link)
            {
                throw new InvalidOperationException(
                    $"The request is pinned to chain link {existing} and cannot move to link {link}.");
            }

            _link = link;
        }
    }
}
