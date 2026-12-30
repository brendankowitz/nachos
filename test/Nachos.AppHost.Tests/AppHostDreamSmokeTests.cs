using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Nachos.AppHost.Tests;

/// <summary>
/// The M5 manual dream end to end through the real hosts and SQL Server, under the AppHost's default fake AI. Needs Docker, like
/// <see cref="AppHostSmokeTests"/>, and is excluded from the lanes that have none in the same way.
/// </summary>
[Collection("AppHost containers")]
public sealed class AppHostDreamSmokeTests
{
    // The work-item values of dbo.WorkItems: TaskType 3 is a dream; Status 2 is succeeded and 3 is dead-lettered.
    private const byte DreamTaskType = 3;
    private const byte SucceededStatus = 2;
    private const byte DeadLetteredStatus = 3;

    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(7);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Messages posted by a peer are derived by the worker; <c>POST W/schedule_dream</c> then returns 204 and the worker runs the
    /// dream under the fake AI (the dream agents answer without changing anything, so the dream succeeds with no partial reason):
    /// its work item succeeds with no error, the collection records its last dream, and the queue status has nothing pending or
    /// in progress. A dream whose agents fail never reaches that state, so making the fake AI throw for <c>dream-deduction</c>
    /// and <c>dream-induction</c> turns this test red.
    /// </summary>
    [Fact]
    public async Task ManualDreamCompletesWithFakeAi()
    {
        using var cts = new CancellationTokenSource(StartupTimeout + ApiTimeout + 3 * StepTimeout);
        await using var app = await StartAsync(cts.Token);
        using var client = app.CreateHttpClient("api");
        var connectionString = await app.GetConnectionStringAsync("nachos", cts.Token)
            ?? throw new InvalidOperationException("The AppHost gave no 'nachos' connection string.");

        var workspace = $"smoke-{Guid.NewGuid():N}";
        (await client.PostAsJsonAsync("/v3/workspaces", new { id = workspace }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/v3/workspaces/{workspace}/sessions", new { id = "s" }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string[] contents = ["alice likes green tea", "alice keeps a jar of saffron in the pantry"];
        using var posted = await client.PostAsJsonAsync(
            $"/v3/workspaces/{workspace}/sessions/s/messages",
            new { messages = contents.Select(content => new { content, peer_id = "alice" }).ToArray() },
            cts.Token);
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);

        // The dream has something to look at once the worker has derived both messages.
        await WaitUntilAsync(
            async () => await ScalarAsync(connectionString, workspace,
                "SELECT COUNT(*) FROM dbo.Conclusions AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId WHERE w.Name = @workspace",
                cts.Token) >= contents.Length,
            "derived conclusions", cts.Token);

        using var scheduled = await client.PostAsJsonAsync(
            $"/v3/workspaces/{workspace}/schedule_dream", new { dream_type = "omni", observer = "alice" }, cts.Token);
        scheduled.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // A failing dream can still be in retry backoff when this wait times out.
        await WaitUntilAsync(
            async () => await ScalarAsync(connectionString, workspace, EndedDreams, cts.Token) > 0,
            "ended dream", cts.Token);

        (await ScalarAsync(connectionString, workspace, DreamItems("i.Status = @succeeded AND i.Error IS NULL"), cts.Token))
            .ShouldBe(1, "one dream succeeded with no error or partial reason");
        (await ScalarAsync(connectionString, workspace, DreamItems("i.Status <> @succeeded OR i.Error IS NOT NULL"), cts.Token))
            .ShouldBe(0, "no dream failed, was dead-lettered or is still waiting");
        (await ScalarAsync(connectionString, workspace,
            """
            SELECT COUNT(*) FROM dbo.Collections AS c JOIN dbo.Workspaces AS w ON w.Id = c.WorkspaceId
            WHERE w.Name = @workspace AND c.LastDreamAt IS NOT NULL
            """, cts.Token)).ShouldBe(1, "the collection recorded its completed dream");

        await WaitUntilAsync(async () =>
        {
            using var status = JsonDocument.Parse(await client.GetStringAsync($"/v3/workspaces/{workspace}/queue/status", cts.Token));
            return status.RootElement.GetProperty("pending_work_units").GetInt64() == 0
                && status.RootElement.GetProperty("in_progress_work_units").GetInt64() == 0;
        }, "an empty queue", cts.Token);
    }

    private const string EndedDreams =
        "SELECT COUNT(*) FROM dbo.WorkItems AS i JOIN dbo.Workspaces AS w ON w.Id = i.WorkspaceId " +
        "WHERE w.Name = @workspace AND i.TaskType = @dream AND i.Status IN (@succeeded, @deadLettered)";

    private static string DreamItems(string condition) =>
        "SELECT COUNT(*) FROM dbo.WorkItems AS i JOIN dbo.Workspaces AS w ON w.Id = i.WorkspaceId " +
        $"WHERE w.Name = @workspace AND i.TaskType = @dream AND ({condition})";

    private static async Task<int> ScalarAsync(string connectionString, string workspace, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        command.Parameters.AddWithValue("@dream", DreamTaskType);
        command.Parameters.AddWithValue("@succeeded", SucceededStatus);
        command.Parameters.AddWithValue("@deadLettered", DeadLetteredStatus);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StepTimeout);
        try
        {
            while (!await condition())
            {
                await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No {what} within {StepTimeout}.");
        }
    }

    /// <summary>
    /// Starts the AppHost isolated from the developer's machine (throwaway SQL data and SA password, no auth gate) and returns
    /// once the database and the API are healthy. The caller disposes the application. The same startup as
    /// <see cref="AppHostSmokeTests"/>, whose helper is private.
    /// </summary>
    private static async Task<DistributedApplication> StartAsync(CancellationToken cancellationToken)
    {
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.Nachos_AppHost>(
            ["--environment=Development", "--AzureOpenAI:Endpoint=", $"--Parameters:sql-password={NewSqlPassword()}"], cancellationToken);

        var sql = appHost.Resources.Single(resource => resource.Name == "sql");
        foreach (var mount in sql.Annotations.OfType<ContainerMountAnnotation>().ToList())
        {
            sql.Annotations.Remove(mount);
        }
        appHost.CreateResourceBuilder<ProjectResource>("api")
            .WithEnvironment("Nachos__Auth__Enabled", "false");

        var app = await appHost.BuildAsync(cancellationToken);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(StartupTimeout);
            var starting = app.StartAsync(startup.Token);
            try
            {
                await WaitHealthyAsync(app, "nachos", DatabaseTimeout, cancellationToken);
            }
            catch
            {
                await startup.CancelAsync();
                await starting.ContinueWith(_ => { }, TaskScheduler.Default);
                throw;
            }
            try
            {
                await starting;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The AppHost's resources had not all started within {StartupTimeout}.");
            }

            await WaitHealthyAsync(app, "api", ApiTimeout, cancellationToken);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task WaitHealthyAsync(DistributedApplication app, string resource, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await app.ResourceNotifications.WaitForResourceHealthyAsync(resource, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Resource '{resource}' was not healthy within {timeout}.");
        }
    }

    // SQL Server rejects weak passwords; the fixed prefix guarantees upper, lower, digit and symbol.
    private static string NewSqlPassword() => "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
