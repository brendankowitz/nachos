using System.Diagnostics.CodeAnalysis;

namespace Nachos.Abstractions.Domain;

/// <summary>Which messages of a search's candidates a range read returns, and in what order: one of the nested cases, and nothing else.</summary>
[SuppressMessage("Design", "CA1034", Justification = "The nested records are the closed set of cases of this union.")]
public abstract record MessageWindow
{
    private MessageWindow()
    {
    }

    /// <summary>
    /// The messages with <c><paramref name="From"/> &lt;= CreatedAt &lt; <paramref name="Before"/></c> (null leaves that end
    /// open), ordered by <c>CreatedAt</c>, then <c>Seq</c>, then public id, ascending, or all descending when
    /// <paramref name="NewestFirst"/>.
    /// </summary>
    public sealed record Time(DateTimeOffset? From, DateTimeOffset? Before, bool NewestFirst) : MessageWindow;

    /// <summary>
    /// The messages of one session with <c><paramref name="FromSeq"/> &lt;= Seq &lt;= <paramref name="ToSeq"/></c>, in
    /// <c>Seq</c> order, descending when <paramref name="NewestFirst"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="SessionName"/> is null.</exception>
    public sealed record SeqRange(string SessionName, long FromSeq, long ToSeq, bool NewestFirst) : MessageWindow
    {
        /// <summary>The session's name; never null, whether set by the constructor or a <c>with</c> expression.</summary>
        public string SessionName { get; init => field = Required(value); } = Required(SessionName);

        private static string Required(string value)
        {
            ArgumentNullException.ThrowIfNull(value, nameof(SessionName));
            return value;
        }
    }
}
