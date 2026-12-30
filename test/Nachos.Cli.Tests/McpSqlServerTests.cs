using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using ModelContextProtocol.Client;
using Shouldly;

namespace Nachos.Cli.Tests;

/// <summary>
/// The MCP tools from end to end with a database: the built API on SQL Server, with authentication and the fake AI, reached
/// through its own <c>/mcp</c> and through the built <c>nachos mcp</c>. Each way does the same work in a workspace of its own.
/// What the tools promise in detail is tested without a database.
/// </summary>
[Collection(SqlServerDockerGroup.Name)]
public sealed class McpSqlServerTests(McpSqlServerTests.ApiProcess api) : IClassFixture<McpSqlServerTests.ApiProcess>
{
    // Only waited out by a test that fails.
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    // The API of this machine is reached directly.
    private static readonly string[] Proxies =
        ["HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy"];

    [Fact]
    public async Task HttpEndpoint_WorksOnSqlServer()
    {
        using var limit = new CancellationTokenSource(Limit);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await using var transport = new HttpClientTransport(new()
        {
            Endpoint = new Uri(api.Url + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + await api.CreateWorkspaceAsync("over-http") },
        }, http);

        await UseTheToolsAsync(transport, "over-http", limit.Token);
    }

    [Fact]
    public async Task StdioServer_WorksOnSqlServer()
    {
        using var limit = new CancellationTokenSource(Limit);
        var environment = Proxies.ToDictionary(name => name, _ => (string?)null);
        environment["NACHOS_API_KEY"] = await api.CreateWorkspaceAsync("over-stdio");
        var transport = new StdioClientTransport(new()
        {
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "Nachos.Cli.dll"), "mcp", "--server", api.Url, "--enable-deletes"],
            EnvironmentVariables = environment,
        });

        await UseTheToolsAsync(transport, "over-stdio", limit.Token);
    }

    /// <param name="transport">The way to the tools, with a key for <paramref name="workspace"/>.</param>
    /// <param name="workspace">The workspace, which is empty.</param>
    /// <param name="ct">Ends the calls.</param>
    private async Task UseTheToolsAsync(IClientTransport transport, string workspace, CancellationToken ct)
    {
        const string Tea = "Alice möchte morgen 抹茶 kaufen";
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);

        // A session and its messages.
        await DoneAsync("session_create", new() { ["workspace_id"] = workspace, ["session_id"] = "s", ["peers"] = new[] { new { peer_id = "alice" } } });
        var added = await DoneAsync("message_add", new()
        {
            ["workspace_id"] = workspace, ["session_id"] = "s",
            ["messages"] = new object[]
            {
                new { peer_id = "alice", content = Tea, metadata = new { mood = "froh ☕" }, created_at = "2026-03-01T08:30:00.1234567+02:00" },
                new { peer_id = "bob", content = "The train leaves at nine" },
            },
        });
        var message = added.GetProperty("messages")[0].GetProperty("id").GetString();
        var read = await DoneAsync("message_get", new() { ["workspace_id"] = workspace, ["session_id"] = "s", ["message_id"] = message });
        read.GetProperty("content").GetString().ShouldBe(Tea);
        read.GetProperty("metadata").GetProperty("mood").GetString().ShouldBe("froh ☕");
        read.GetProperty("created_at").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 3, 1, 6, 30, 0, TimeSpan.Zero).AddTicks(1234567));

        // The tools write to this database and not to the memory of the API.
        (await api.CountAsync("SELECT COUNT(*) FROM dbo.Messages m JOIN dbo.Workspaces w ON w.Id = m.WorkspaceId WHERE w.Name = @value", workspace)).ShouldBe(2);

        // A search finds the one message that has the word.
        var found = await DoneAsync("workspace_search", new() { ["workspace_id"] = workspace, ["query"] = "抹茶", ["limit"] = 1 });
        found.GetProperty("messages").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe(message);

        // Conclusions, found by their vectors.
        var stored = await DoneAsync("conclusion_create", new()
        {
            ["workspace_id"] = workspace,
            ["conclusions"] = new[]
            {
                new { content = "Alice likes green tea", observer_id = "alice", observed_id = "alice", session_id = "s" },
                new { content = "Bob travels by train", observer_id = "alice", observed_id = "bob", session_id = "s" },
            },
        });
        var conclusion = stored.GetProperty("conclusions")[0].GetProperty("id").GetString();
        var closest = await DoneAsync("conclusion_query", new() { ["workspace_id"] = workspace, ["query"] = "Alice likes green tea", ["limit"] = 1 });
        var first = closest.GetProperty("conclusions").EnumerateArray().ShouldHaveSingleItem();
        first.GetProperty("id").GetString().ShouldBe(conclusion);
        first.GetProperty("content").GetString().ShouldBe("Alice likes green tea");

        // A peer card.
        string[] card = ["Name: Alice", "Mag 抹茶"];
        await DoneAsync("peer_set_card", new() { ["workspace_id"] = workspace, ["peer_id"] = "alice", ["peer_card"] = card });
        var facts = await DoneAsync("peer_get_card", new() { ["workspace_id"] = workspace, ["peer_id"] = "alice" });
        facts.GetProperty("peer_card").EnumerateArray().Select(entry => entry.GetString()).ShouldBe(card);

        // The key is for this workspace only.
        var other = workspace + "-other";
        await api.CreateWorkspaceAsync(other);
        (await RefusedAsync("session_create", new() { ["workspace_id"] = other, ["session_id"] = "s" })).ShouldBe("unauthorized");
        (await api.CountAsync("SELECT COUNT(*) FROM dbo.Sessions s JOIN dbo.Workspaces w ON w.Id = s.WorkspaceId WHERE w.Name = @value", other)).ShouldBe(0);

        // A deletion takes the conclusion it names and no other.
        var one = new Dictionary<string, object?> { ["workspace_id"] = workspace, ["conclusion_id"] = conclusion };
        await DoneAsync("conclusion_delete", one);
        (await RefusedAsync("conclusion_get", one)).ShouldBe("not_found");
        var left = await DoneAsync("conclusion_list", new() { ["workspace_id"] = workspace });
        left.GetProperty("conclusions").EnumerateArray().ShouldHaveSingleItem().GetProperty("content").GetString().ShouldBe("Bob travels by train");

        async Task<JsonElement> DoneAsync(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
            (result.IsError ?? false).ShouldBeFalse($"{tool}: {result.StructuredContent}\n{api.Log}");
            return result.StructuredContent!.Value;
        }

        async Task<string?> RefusedAsync(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
            (result.IsError ?? false).ShouldBeTrue($"{tool}: {result.StructuredContent}");
            return result.StructuredContent!.Value.GetProperty("code").GetString();
        }
    }

    /// <summary>The built API as a process of its own, on a new database of the shared container.</summary>
    public sealed class ApiProcess(SqlServerFixture sql) : IAsyncLifetime, IDisposable
    {
        private const string SigningSecret = "0123456789abcdef0123456789abcdef-test-secret";
        private const string Listening = "Now listening on: ";

        private readonly StringBuilder _log = new();
        private readonly TaskCompletionSource<string> _url = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _connectionString = "";
        private Process? _process;

        internal string Url { get; private set; } = "";

        /// <summary>What the API has written so far.</summary>
        internal string Log { get { lock (_log) return _log.ToString(); } }

        /// <summary>Creates a workspace, which no tool does, and returns the key for it, made as an operator makes it.</summary>
        internal async Task<string> CreateWorkspaceAsync(string workspace)
        {
            var run = await CliRun.RunAsync("keys", "create", "--workspace", workspace, "--signing-secret", SigningSecret);
            run.ExitCode.ShouldBe(0, run.Error);
            var key = run.Out.Trim();
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            http.DefaultRequestHeaders.Authorization = new("Bearer", key);
            using var created = await http.PostAsJsonAsync(Url + "/v3/workspaces", new { id = workspace });
            created.StatusCode.ShouldBe(HttpStatusCode.OK, Log);
            return key;
        }

        internal async Task<int> CountAsync(string query, string value)
        {
            await using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(query, connection);
            command.Parameters.AddWithValue("@value", value);
            return (int)(await command.ExecuteScalarAsync())!;
        }

        public async Task InitializeAsync()
        {
            _connectionString = await sql.CreateDatabaseAsync();
            var upgrade = await CliRun.RunAsync("schema", "upgrade", "--connection", _connectionString);
            upgrade.ExitCode.ShouldBe(0, upgrade.Error);

            var start = new ProcessStartInfo("dotnet", [ApiAssembly()]) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (name, value) in new Dictionary<string, string>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
                ["Logging__LogLevel__Default"] = "Warning",
                ["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information",
                ["Nachos__SqlServer__ConnectionString"] = _connectionString,
                ["Nachos__Ai__Mode"] = "Fake",
                ["Nachos__Auth__Enabled"] = "true",
                ["Nachos__Auth__NachosKey__Keys__0__Kid"] = "0",
                ["Nachos__Auth__NachosKey__Keys__0__Secret"] = SigningSecret,
                ["Nachos__Mcp__EnableDeletes"] = "true",
            })
            {
                start.Environment[name] = value;
            }

            _process = new Process { StartInfo = start, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, line) => Read(line.Data);
            _process.ErrorDataReceived += (_, line) => Read(line.Data);
            _process.Exited += (_, _) => _url.TrySetException(new InvalidOperationException("The API ended."));
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            try
            {
                Url = await _url.Task.WaitAsync(Limit);
            }
            catch (Exception failure) when (failure is InvalidOperationException or TimeoutException)
            {
                await DisposeAsync();
                throw new InvalidOperationException($"The API did not start: {failure.Message}\n{Log}", failure);
            }
        }

        public async Task DisposeAsync()
        {
            if (_process is null) return;
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            // Also waits for the rest of the output.
            await _process.WaitForExitAsync();
        }

        public void Dispose() => _process?.Dispose();

        private void Read(string? line)
        {
            if (line is null) return;
            lock (_log) _log.AppendLine(line);
            if (line.IndexOf(Listening, StringComparison.Ordinal) is >= 0 and var at) _url.TrySetResult(line[(at + Listening.Length)..].Trim());
        }

        // .../test/Nachos.Cli.Tests/bin/<configuration>/<framework>/ has its counterpart under src/Nachos.Api.
        private static string ApiAssembly()
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory);
            var root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
            return Path.Combine(root, "src", "Nachos.Api", "bin", output.Parent.Name, output.Name, "Nachos.Api.dll");
        }
    }
}
