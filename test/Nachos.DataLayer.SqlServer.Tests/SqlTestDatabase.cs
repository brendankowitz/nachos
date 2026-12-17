using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.DataLayer.SqlServer.Search;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Testing;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>
/// A database with the Nachos schema deployed, shared by every test of one purpose (xunit creates a class instance per
/// test, so the database cannot live on the instance). The schema is deployed through <see cref="SchemaGate"/>, exactly
/// as a store with automatic deployment enabled would on first use.
/// </summary>
internal sealed partial class SqlTestDatabase
{
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, Lazy<Task<SqlTestDatabase>>>> Databases = [];

    private SqlTestDatabase(SqlServerOptions options, SchemaGate gate)
    {
        Options = options;
        Gate = gate;
    }

    public SqlServerOptions Options { get; }

    public SchemaGate Gate { get; }

    public string ConnectionString => Options.ConnectionString;

    /// <summary>Returns the database for <paramref name="purpose"/>, creating and deploying it on first use.</summary>
    public static Task<SqlTestDatabase> GetAsync(SqlServerFixture fixture, string purpose) =>
        GetAsync(fixture, purpose, fixture.CreateDatabaseAsync);

    /// <summary>Returns the database for <paramref name="purpose"/> on the container without Full-Text Search.</summary>
    public static Task<SqlTestDatabase> GetAsync(SqlServerNoFtsFixture fixture, string purpose) =>
        GetAsync(fixture, purpose, fixture.CreateDatabaseAsync);

    /// <summary>Creates a database of its own, not shared with any other test, and deploys the schema.</summary>
    public static Task<SqlTestDatabase> CreateAsync(SqlServerFixture fixture) => CreateAsync(fixture.CreateDatabaseAsync);

    /// <inheritdoc cref="CreateAsync(SqlServerFixture)"/>
    public static Task<SqlTestDatabase> CreateAsync(SqlServerNoFtsFixture fixture) => CreateAsync(fixture.CreateDatabaseAsync);

    /// <summary>
    /// A store over this database; every store shares the one verified gate. Unless <paramref name="fullTextIndex"/> is
    /// given, its lexical search uses <c>LIKE</c>: its full-text index state is never ready.
    /// </summary>
    public SqlMemoryStore CreateStore(TimeProvider clock, FullTextIndexState? fullTextIndex = null) =>
        new(Options, Gate, fullTextIndex ?? new FullTextIndexState(), clock, NullLogger<SqlMemoryStore>.Instance);

    /// <summary>A store over any database and gate, whose lexical search uses <c>LIKE</c>.</summary>
    public static SqlMemoryStore CreateStore(SqlServerOptions options, SchemaGate gate, TimeProvider clock) =>
        new(options, gate, new FullTextIndexState(), clock, NullLogger<SqlMemoryStore>.Instance);

    /// <summary>A full-text index maintenance over this database, not started, that reports into <paramref name="state"/>.</summary>
    public FullTextIndexMaintenance CreateFullTextIndexMaintenance(
        FullTextIndexState state, TimeProvider clock, ILogger<FullTextIndexMaintenance>? logger = null)
    {
        logger ??= NullLogger<FullTextIndexMaintenance>.Instance;
        return new FullTextIndexMaintenance(
            Options, Gate, state, new SqlWorkQueue(new SqlStoreRuntime(Options, Gate, clock, logger)), clock, logger);
    }

    /// <summary>
    /// Empties the work queue (items and leases). The queue spans workspaces, so the M2 contract suites, which claim
    /// whatever is due, start every test from an empty one.
    /// </summary>
    public async Task ResetQueueAsync()
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("DELETE dbo.WorkItems; DELETE dbo.WorkUnitLeases;", connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Every dream item of the database (D23), read straight from <c>dbo.WorkItems</c> with its session name, so the dream
    /// contract inspects the stored payload and row columns rather than the queue status.
    /// </summary>
    public async Task<IReadOnlyList<DreamItemSnapshot>> ReadDreamItemsAsync()
    {
        const string Sql = """
            SELECT w.WorkUnitKey, w.Payload, w.Status, w.Error, w.AvailableAt, s.Name
            FROM dbo.WorkItems w LEFT JOIN dbo.Sessions s ON s.Id = w.SessionId
            WHERE w.TaskType = 3
            ORDER BY w.Id;
            """;
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(Sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var items = new List<DreamItemSnapshot>();
        while (await reader.ReadAsync())
        {
            var key = reader.GetString(0);
            items.Add(DreamItemSnapshot.Parse(
                key,
                JsonNode.Parse(reader.GetString(1))?.AsObject() ?? throw new FormatException($"Dream item '{key}' has a null payload."),
                reader.GetByte(2) switch
                {
                    0 or 1 => DreamItemState.Open,
                    2 => DreamItemState.Succeeded,
                    3 => DreamItemState.DeadLettered,
                    var other => throw new InvalidOperationException($"Unknown work item status {other}."),
                },
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return items;
    }

    /// <summary>
    /// Creates an empty database through <paramref name="fixture"/> and, when <c>NACHOS_TEST_DATABASE_PREFIX</c> is set,
    /// renames it from <c>nachos_&lt;guid&gt;</c> to <c>&lt;prefix&gt;_&lt;guid&gt;</c>.
    /// </summary>
    public static async Task<string> CreateDatabaseAsync(SqlServerFixture fixture) => await ApplyPrefixAsync(await fixture.CreateDatabaseAsync());

    private static Task<SqlTestDatabase> GetAsync(object fixture, string purpose, Func<Task<string>> createDatabase) =>
        Databases.GetValue(fixture, _ => new())
            .GetOrAdd(purpose, _ => new Lazy<Task<SqlTestDatabase>>(() => CreateAsync(createDatabase)))
            .Value;

    private static async Task<SqlTestDatabase> CreateAsync(Func<Task<string>> createDatabase)
    {
        var options = new SqlServerOptions
        {
            ConnectionString = await ApplyPrefixAsync(await createDatabase()),
            AutomaticSchemaDeploymentEnabled = true,
        };
        var gate = new SchemaGate(new SchemaDeployer(options), options);
        await gate.EnsureAsync(CancellationToken.None);
        return new SqlTestDatabase(options, gate);
    }

    /// <summary>
    /// Renames a fresh <c>nachos_&lt;guid&gt;</c> database to <c>&lt;prefix&gt;_&lt;guid&gt;</c> when the run sets
    /// <c>NACHOS_TEST_DATABASE_PREFIX</c> (so concurrent runs on one server are told apart); without it the name is kept.
    /// The prefix is validated before it reaches SQL, which cannot parameterize a database name.
    /// </summary>
    private static async Task<string> ApplyPrefixAsync(string connectionString)
    {
        var prefix = Environment.GetEnvironmentVariable("NACHOS_TEST_DATABASE_PREFIX");
        if (string.IsNullOrEmpty(prefix))
        {
            return connectionString;
        }

        if (!DatabasePrefix().IsMatch(prefix))
        {
            throw new InvalidOperationException(
                $"NACHOS_TEST_DATABASE_PREFIX '{prefix}' must be a lowercase letter followed by up to 15 lowercase letters, digits or underscores.");
        }

        var builder = new SqlConnectionStringBuilder(connectionString);
        const string Default = "nachos_";
        var name = builder.InitialCatalog;
        if (!name.StartsWith(Default, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The test database '{name}' does not start with '{Default}'.");
        }

        var renamed = prefix + "_" + name[Default.Length..];
        builder.InitialCatalog = "master";
        await using (var connection = new SqlConnection(builder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand($"ALTER DATABASE [{name}] MODIFY NAME = [{renamed}];", connection);
            await command.ExecuteNonQueryAsync();
        }

        builder.InitialCatalog = renamed;
        return builder.ConnectionString;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,15}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatabasePrefix();
}
