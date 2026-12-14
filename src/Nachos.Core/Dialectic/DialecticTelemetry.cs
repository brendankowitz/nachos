using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Nachos.Core.Dialectic;

/// <summary>
/// The <c>Nachos.Dialectic</c> activity source and meter: a span per tool call here, the chat span and the instruments
/// with the service.
/// </summary>
public static class DialecticTelemetry
{
    public const string SourceName = "Nachos.Dialectic";

    internal static ActivitySource Source { get; } = new(SourceName);

    internal static Meter Meter { get; } = new(SourceName);
}
