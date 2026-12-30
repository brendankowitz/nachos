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
/// Starts the whole AppHost (SQL Server 2025 container, the API and the worker) and exercises the API through the endpoint
/// Aspire assigns it. Needs Docker, like the SQL Server suite.
/// </summary>
[Collection("AppHost containers")]
public sealed class AppHostSmokeTests
{
    private static readonly TimeSpan DatabaseTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromMinutes(2);
    // Covers the database wait, the API wait and the requests that follow, with margin.
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(7);
    private static readonly TimeSpan ConclusionTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The API receives the <c>nachos</c> connection string from the AppHost, so it selects SQL Server: the first
    /// readiness check deploys the schema (the AppHost enables automatic deployment in Development), and the workspace
    /// written through the API is read back through the API and found in the database itself. The API's fail-closed
    /// auth gate is switched off here (this test only, in Development) because the key-based authentication is not wired yet.
    /// The run is isolated from the developer's machine: it gets its own throwaway SQL data (the persistent volume
    /// the AppHost uses for <c>dotnet run</c> is dropped) and its own SA password (so nothing is written to user
    /// secrets and a volume left by an earlier run cannot reject the login).
    /// </summary>
    [Fact]
    public async Task ApiReady_AndWorkspaceRoundTrip()
    {
        using var cts = new CancellationTokenSource(StartupTimeout);
        await using var app = await StartAsync(cts.Token);

        using var client = app.CreateHttpClient("api");
        using var ready = await client.GetAsync("/health/ready", cts.Token);
        ready.StatusCode.ShouldBe(HttpStatusCode.OK);

        var id = $"smoke-{Guid.NewGuid():N}";
        using var created = await client.PostAsJsonAsync("/v3/workspaces", new { id }, cts.Token);
        created.StatusCode.ShouldBe(HttpStatusCode.OK);

        // Read back through the API...
        using var listed = await client.PostAsJsonAsync("/v3/workspaces/list", new { }, cts.Token);
        listed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await listed.Content.ReadAsStringAsync(cts.Token)).ShouldContain($"\"{id}\"");

        // ...and in the database, which also shows the schema was deployed and that the SQL provider served the request.
        var connectionString = await app.GetConnectionStringAsync("nachos", cts.Token);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cts.Token);
        await using var command = new SqlCommand(
            "SELECT (SELECT COUNT(*) FROM dbo.SchemaVersion), (SELECT COUNT(*) FROM dbo.Workspaces WHERE Name = @id)", connection);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(cts.Token);
        (await reader.ReadAsync(cts.Token)).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(1, "the schema version row of a deployed database");
        reader.GetInt32(1).ShouldBe(1, "the workspace row written through the API");
    }

    /// <summary>
    /// End to end through the real hosts and SQL Server: a message posted to the API is claimed by the worker process,
    /// derived by the fake AI (the AppHost's default) and shows up as a conclusion, listed through the API. The fake AI is
    /// not a memory-quality mode, so the conclusion is a copy of the message.
    /// </summary>
    [Fact]
    public async Task MessageBecomesConclusion_WithFakeAI()
    {
        using var cts = new CancellationTokenSource(StartupTimeout + ConclusionTimeout);
        await using var app = await StartAsync(cts.Token);
        using var client = app.CreateHttpClient("api");

        var workspace = $"smoke-{Guid.NewGuid():N}";
        (await client.PostAsJsonAsync("/v3/workspaces", new { id = workspace }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/v3/workspaces/{workspace}/sessions", new { id = "s" }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var posted = await client.PostAsJsonAsync(
            $"/v3/workspaces/{workspace}/sessions/s/messages",
            new { messages = new[] { new { content = "alice likes green tea", peer_id = "alice" } } },
            cts.Token);
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);

        var conclusion = await WaitForConclusionAsync(client, workspace, "alice likes green tea", cts.Token);

        conclusion.GetProperty("observed_id").GetString().ShouldBe("alice");
        conclusion.GetProperty("level").GetString().ShouldBe("explicit");
    }

    /// <summary>
    /// The M4 dialectic chat end to end through the real hosts and SQL Server: once the worker has derived conclusions
    /// from two posted messages, <c>P/chat</c> answers from them as JSON (the fake AI quotes the conclusions it is given)
    /// and as Server-Sent Events, whose frames end with the terminal <c>done</c> frame. The chat runs on the API host, so
    /// the AppHost's fake AI has to reach it as well as the worker.
    /// </summary>
    [Fact]
    public async Task PeerChat_AnswersWithFakeAI()
    {
        using var cts = new CancellationTokenSource(StartupTimeout + 2 * ConclusionTimeout);
        await using var app = await StartAsync(cts.Token);
        using var client = app.CreateHttpClient("api");

        var workspace = $"smoke-{Guid.NewGuid():N}";
        string[] contents = ["alice likes green tea", "alice keeps a jar of saffron in the pantry"];
        (await client.PostAsJsonAsync("/v3/workspaces", new { id = workspace }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/v3/workspaces/{workspace}/sessions", new { id = "s" }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var posted = await client.PostAsJsonAsync(
            $"/v3/workspaces/{workspace}/sessions/s/messages",
            new { messages = contents.Select(content => new { content, peer_id = "alice" }).ToArray() },
            cts.Token);
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);

        foreach (var content in contents)
        {
            await WaitForConclusionAsync(client, workspace, content, cts.Token);
        }

        var chat = $"/v3/workspaces/{workspace}/peers/alice/chat";
        const string query = "what does alice like?";

        using var json = await client.PostAsJsonAsync(chat, new { query, reasoning_level = "minimal" }, cts.Token);
        json.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var answer = JsonDocument.Parse(await json.Content.ReadAsStringAsync(cts.Token));
        var text = answer.RootElement.GetProperty("content").GetString();
        text.ShouldNotBeNull("the observer has conclusions to answer from");
        text.ShouldContain(contents[0]);
        text.ShouldContain(contents[1]);

        using var withEvidence = await client.PostAsJsonAsync(chat,
            new { query, reasoning_level = "minimal", include_evidence = true }, cts.Token);
        withEvidence.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var evidenceAnswer = JsonDocument.Parse(await withEvidence.Content.ReadAsStringAsync(cts.Token));
        evidenceAnswer.RootElement.TryGetProperty("evidence", out _).ShouldBeTrue();

        using var sse = await client.PostAsJsonAsync(chat, new { query, reasoning_level = "minimal", stream = true }, cts.Token);
        sse.StatusCode.ShouldBe(HttpStatusCode.OK);
        sse.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe("text/event-stream");
        var body = await sse.Content.ReadAsStringAsync(cts.Token);
        body.ShouldEndWith("\n\n");
        var frames = body[..^2].Split("\n\n").Select(frame =>
        {
            frame.ShouldStartWith("data: ");
            return JsonSerializer.Deserialize<JsonElement>(frame["data: ".Length..]);
        }).ToList();
        frames[^1].GetProperty("done").GetBoolean().ShouldBeTrue("the stream ends with the terminal frame");
        frames[..^1].ShouldAllBe(frame => !frame.GetProperty("done").GetBoolean());
        string.Concat(frames[..^1].Select(frame => frame.GetProperty("delta").GetProperty("content").GetString()))
            .ShouldContain(contents[0]);
    }

    /// <summary>
    /// The M3 read path end to end through the real hosts and SQL Server (with Full-Text Search): the worker embeds the
    /// twenty messages' chunks and writes a short summary (the default cadence is one per 20 messages), a message is found by
    /// session and workspace search, and the session context stays within its token budget while taking the newest messages.
    /// </summary>
    /// <remarks>
    /// Every wait is polled: the reconciler embeds chunks on its own tick, the full-text index is created and populated in
    /// the background, and its change tracking indexes new rows asynchronously, so a message can be briefly invisible to
    /// lexical search once the index is ready.
    /// </remarks>
    [Fact]
    public async Task MessagesBecomeSearchableAndSummarized_WithFakeAI()
    {
        // The waits overlap (the worker does all of it at once), so two conclusion windows cover them with margin.
        using var cts = new CancellationTokenSource(StartupTimeout + 2 * ConclusionTimeout);
        await using var app = await StartAsync(cts.Token);
        using var client = app.CreateHttpClient("api");

        var workspace = $"smoke-{Guid.NewGuid():N}";
        var session = $"/v3/workspaces/{workspace}/sessions/s";
        (await client.PostAsJsonAsync("/v3/workspaces", new { id = workspace }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/v3/workspaces/{workspace}/sessions", new { id = "s" }, cts.Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var contents = Enumerable.Range(1, 20)
            .Select(i => i == 7 ? "alice keeps a jar of saffron in the pantry" : $"message number {i} about the weather")
            .ToArray();
        using var posted = await client.PostAsJsonAsync(
            $"{session}/messages",
            new { messages = contents.Select(content => new { content, peer_id = "alice" }).ToArray() },
            cts.Token);
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);

        // Lexical search alone would find the message; this proves the worker's reconciler embedded the chunks too.
        var connectionString = await app.GetConnectionStringAsync("nachos", cts.Token);
        await WaitUntilAsync(async () => await CountSyncedChunksAsync(connectionString, workspace, cts.Token) >= contents.Length,
            "embedded message chunks", cts.Token);

        await WaitUntilAsync(() => SearchFindsAsync(client, $"{session}/search", "saffron", contents[6], cts.Token),
            "session search", cts.Token);
        await WaitUntilAsync(() => SearchFindsAsync(client, $"/v3/workspaces/{workspace}/search", "saffron", contents[6], cts.Token),
            "workspace search", cts.Token);

        var summary = default(JsonElement);
        await WaitUntilAsync(async () =>
        {
            using var summaries = JsonDocument.Parse(await client.GetStringAsync($"{session}/summaries", cts.Token));
            summary = summaries.RootElement.GetProperty("short_summary").Clone();
            return summary.ValueKind != JsonValueKind.Null;
        }, "short summary", cts.Token);
        summary.GetProperty("summary_type").GetString().ShouldBe("short");

        const int budget = 40;
        using var context = JsonDocument.Parse(await client.GetStringAsync($"{session}/context?tokens={budget}&summary=false", cts.Token));
        var messages = context.RootElement.GetProperty("messages").EnumerateArray().ToList();
        messages.ShouldNotBeEmpty();
        messages.Sum(message => message.GetProperty("token_count").GetInt32()).ShouldBeLessThanOrEqualTo(budget);
        messages[^1].GetProperty("content").GetString().ShouldBe(contents[^1], "the context ends at the newest message");
    }

    private static async Task<bool> SearchFindsAsync(
        HttpClient client, string path, string query, string content, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(path, new { query }, cancellationToken);
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            return false;
        }

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var found = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return found.RootElement.EnumerateArray().Any(message => message.GetProperty("content").GetString() == content);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConclusionTimeout);
        try
        {
            while (!await condition())
            {
                await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No {what} within {ConclusionTimeout}.");
        }
    }

    private static async Task<int> CountSyncedChunksAsync(string? connectionString, string workspace, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT COUNT(*) FROM dbo.MessageEmbeddings AS e JOIN dbo.Workspaces AS w ON w.Id = e.WorkspaceId
            WHERE w.Name = @workspace AND e.SyncState = 1
            """, connection);
        command.Parameters.AddWithValue("@workspace", workspace);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<JsonElement> WaitForConclusionAsync(HttpClient client, string workspace, string content, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConclusionTimeout);
        while (!limit.IsCancellationRequested)
        {
            using var response = await client.PostAsJsonAsync($"/v3/workspaces/{workspace}/conclusions/list", new { }, cancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            foreach (var item in page.RootElement.GetProperty("items").EnumerateArray())
            {
                if (item.GetProperty("content").GetString() == content)
                {
                    return item.Clone();
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new TimeoutException($"The worker produced no conclusion within {ConclusionTimeout}.");
    }

    /// <summary>
    /// Starts the AppHost isolated from the developer's machine and returns once the database and the API are healthy.
    /// The caller disposes the application.
    /// </summary>
    private static async Task<DistributedApplication> StartAsync(CancellationToken cancellationToken)
    {
        // Development is stated explicitly: the AppHost passes its environment on to the API, and the auth override below is Development-only.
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
            // StartAsync returns only once every resource has started, and the API starts only after the database is healthy,
            // so it is awaited alongside the bounded, named database wait rather than before it.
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
