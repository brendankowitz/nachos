using System.Collections.Frozen;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dreaming;

namespace Nachos.Core.Llm;

/// <summary>
/// Why one of Nachos's own checks failed, as a fixed code that a log may show where the exception's message may not be
/// (<see cref="FailureTypes"/>). What to do for each code is in the worker guide's table.
/// </summary>
/// <remarks>
/// The code travels in the exception's data, which anyone can write, so only a known code is ever read back.
/// </remarks>
internal static class FailureReasons
{
    /// <summary>An answer cut at its profile's <see cref="ModelProfile.MaxOutputTokens"/>.</summary>
    public const string CutAtProfileLimit = "cut_at_profile_max_output_tokens";

    /// <summary>A short summary cut at <c>Nachos:Summary:MaxTokensShort</c>.</summary>
    public const string CutAtShortSummaryLimit = "cut_at_summary_max_tokens_short";

    /// <summary>A long summary cut at <c>Nachos:Summary:MaxTokensLong</c>.</summary>
    public const string CutAtLongSummaryLimit = "cut_at_summary_max_tokens_long";

    public const string ContentFiltered = "stopped_by_content_filter";

    public const string InvalidJson = "answer_is_not_valid_json";

    public const string EmptySummary = "summary_is_empty";

    /// <summary>The wrong number or size of vectors.</summary>
    public const string WrongVectors = "wrong_embedding_count_or_dimensions";

    /// <summary>A vector with a component that is NaN or infinite.</summary>
    public const string VectorNotFinite = "embedding_not_finite";

    public const string MalformedWorkItem = "malformed_work_item";

    /// <summary>A dream specialist's <see cref="DreamPartialReason.ToolRoundCap"/>.</summary>
    public const string ToolRoundCap = nameof(DreamPartialReason.ToolRoundCap);

    /// <summary>A dream specialist's prompt, context and tool declarations over <see cref="DreamOptions.MaxInputTokens"/>.</summary>
    public const string DreamPromptTooLong = "prompt_over_dream_max_input_tokens";

    /// <summary>A tool result over what was left of <see cref="DreamOptions.MaxInputTokens"/> after its tool ran.</summary>
    public const string DreamToolResultTooLong = "tool_result_over_dream_max_input_tokens";

    /// <summary>A dream specialist that ended with no text, or with a tool call when it had no tools.</summary>
    public const string NoFinalAnswer = "no_final_answer";

    private static readonly FrozenSet<string> Known = FrozenSet.Create(
        StringComparer.Ordinal,
        CutAtProfileLimit, CutAtShortSummaryLimit, CutAtLongSummaryLimit, ContentFiltered, InvalidJson, EmptySummary, WrongVectors,
        VectorNotFinite, MalformedWorkItem, ToolRoundCap, DreamPromptTooLong, DreamToolResultTooLong, NoFinalAnswer);

    // Not a constant: every constant of this class is a code.
    private static readonly string Key = "nachos.failure_reason";

    /// <summary>Puts <paramref name="code"/> on <paramref name="exception"/> and returns it, to be thrown.</summary>
    public static T With<T>(T exception, string code)
        where T : Exception
    {
        exception.Data[Key] = code;
        return exception;
    }

    /// <summary>
    /// The known codes of the exception and its inner exceptions, each once, outermost first and separated by commas; or
    /// "none".
    /// </summary>
    public static string Of(Exception exception)
    {
        var codes = new List<string>();
        Collect(exception);
        return codes.Count == 0 ? "none" : string.Join(", ", codes);

        void Collect(Exception current)
        {
            if (CodeOf(current) is { } code && Known.TryGetValue(code, out var known) && !codes.Contains(known))
            {
                codes.Add(known);
            }

            foreach (var inner in FailureTypes.InnerOf(current))
            {
                Collect(inner);
            }
        }
    }

    private static string? CodeOf(Exception exception) =>
        exception.Data[Key] as string
        ?? (exception as DreamSpecialistException)?.Reason?.ToString();
}
