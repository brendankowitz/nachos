using System.ClientModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Core.Dialectic;
using Nachos.Hosting;

namespace Nachos.Evals;

/// <summary>The eval console app: a run (<c>--mode offline|live</c>) or a <c>report</c> that re-prices a recorded run.</summary>
internal static class Program
{
    public const int Succeeded = 0;
    public const int Failed = 1;
    public const int UsageError = 2;
    public const int LiveRefused = 3;

    private const string Usage = """
        Usage:
          Nachos.Evals --mode offline|live --corpora-dir <dir> [--corpus <id>[,<id>...]] --levels <level>[,<level>...]
                       --out <dir> [--pricing <path>]
          Nachos.Evals report --results <run-id>.json --pricing <path>

        A run asks every question of every selected corpus (every corpus in the directory without --corpus) at every level
        (minimal, low, medium, high, max) and writes <out>/<run-id>.json and <out>/<run-id>.md. Live mode refuses to start
        unless NACHOS_EVALS_LIVE_APPROVED is 'azure-live', AzureOpenAI:Endpoint is an absolute https URI, and
        AzureOpenAI:ChatDeployment and AzureOpenAI:EmbeddingDeployment are set; only the owner-gated evals-live.yml
        workflow runs it.
        report writes <run-id>.priced.json and <run-id>.priced.md beside the recorded run.

        Exit codes: 0 succeeded, 1 the run or report failed (including a model provider or credential failure), 2 invalid
        arguments, 3 live mode refused.
        """;

    private static readonly string[] RunOptions = ["--mode", "--corpora-dir", "--corpus", "--levels", "--out", "--pricing"];
    private static readonly string[] ReportOptions = ["--results", "--pricing"];

    public static async Task<int> Main(string[] args)
    {
        using var cancel = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancel.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            // Environment variables are the configuration: AzureOpenAI__Endpoint is AzureOpenAI:Endpoint.
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            return await RunAsync(args, Environment.GetEnvironmentVariable(LiveGuard.ApprovalVariable), configuration,
                EvalHost.AzureOpenAI, Console.Out, Console.Error, cancel.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    /// <param name="liveApproval">The value of <see cref="LiveGuard.ApprovalVariable"/>.</param>
    /// <param name="configuration">The <c>AzureOpenAI</c> settings for live mode, and any host setting to override.</param>
    /// <param name="liveAI">The live run's AI, selected from the approved settings only (<see cref="EvalHost.AzureOpenAI"/>).</param>
    /// <param name="addServices">Adds to the services of a run's host once its AI is selected; for tests only.</param>
    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string? liveApproval, IConfiguration configuration,
        Func<LiveSettings, Action<NachosBuilder>> liveAI, TextWriter output, TextWriter error, CancellationToken ct,
        Action<IServiceCollection>? addServices = null)
    {
        if (args is ["--help"] or ["-h"])
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return Succeeded;
        }

        var report = args is ["report", ..];
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var problem = ReadOptions(report ? args.Skip(1).ToList() : args, report ? ReportOptions : RunOptions, options);
        try
        {
            return problem is not null
                ? await UsageErrorAsync(error, problem).ConfigureAwait(false)
                : report
                    ? await ReportAsync(options, output, error, ct).ConfigureAwait(false)
                    : await RunEvalAsync(options, liveApproval, configuration, liveAI, addServices, output, error, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex) || EvalFailure.Category(ex, ct) is not null)
        {
            // A live run's output is public, and a provider's message can echo what the model was sent.
            await error.WriteLineAsync($"error: {(CarriesProviderText(ex) ? StderrLogger.Types(ex) : ex.Message)}").ConfigureAwait(false);
            return Failed;
        }
    }

    /// <summary>Whether a provider's or credential's exception is among <paramref name="ex"/> and what it wraps.</summary>
    private static bool CarriesProviderText(Exception ex) =>
        ex is ClientResultException or RequestFailedException or HttpRequestException or ServiceUnavailableException
        || EvalFailure.IsAzureAuthenticationFailure(ex)
        || (ex is AggregateException many && many.InnerExceptions.Any(CarriesProviderText))
        || (ex.InnerException is { } inner && CarriesProviderText(inner));

    /// <summary>
    /// A failure reported as <see cref="Failed"/>: bad input or output, a run that could not finish, or, in a live run, a
    /// model provider or credential that failed a call (an OpenAI SDK, Azure or HTTP error, or an Azure authentication
    /// failure). Anything else is a harness bug and is left to crash with its stack trace.
    /// </summary>
    private static bool IsFailure(Exception ex) =>
        ex is InvalidDataException or IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException
            or NachosException or ArgumentException or ClientResultException or RequestFailedException or HttpRequestException
        || EvalFailure.IsAzureAuthenticationFailure(ex);

    private static async Task<int> RunEvalAsync(Dictionary<string, string> options, string? liveApproval,
        IConfiguration configuration, Func<LiveSettings, Action<NachosBuilder>> liveAI, Action<IServiceCollection>? addServices,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (Missing(options, "--mode", "--corpora-dir", "--levels", "--out") is { } missing)
        {
            return await UsageErrorAsync(error, missing).ConfigureAwait(false);
        }

        var mode = options["--mode"] switch
        {
            "offline" => EvalMode.Offline,
            "live" => EvalMode.Live,
            _ => (EvalMode?)null,
        };
        if (mode is null)
        {
            return await UsageErrorAsync(error, $"--mode must be offline or live, not '{options["--mode"]}'.").ConfigureAwait(false);
        }

        var levels = List(options["--levels"]);
        if (levels.FirstOrDefault(level => ReasoningLevels.Parse(level) is null) is { } unknownLevel)
        {
            return await UsageErrorAsync(error, $"--levels: '{unknownLevel}' is not minimal, low, medium, high or max.").ConfigureAwait(false);
        }

        if (Repeated(levels) is { } repeatedLevel)
        {
            return await UsageErrorAsync(error, $"--levels names '{repeatedLevel}' twice.").ConfigureAwait(false);
        }

        // Before anything is read or built, so a refused live run makes no network call.
        LiveSettings? live = null;
        if (mode == EvalMode.Live)
        {
            live = LiveSettings.Approve(liveApproval, configuration, out var refusals);
            if (live is null)
            {
                await error.WriteLineAsync("Live mode refused:").ConfigureAwait(false);
                foreach (var refusal in refusals)
                {
                    await error.WriteLineAsync($"- {refusal}").ConfigureAwait(false);
                }

                return LiveRefused;
            }
        }

        var corpora = EvalCorpus.LoadDirectory(options["--corpora-dir"]);
        if (options.TryGetValue("--corpus", out var selection))
        {
            var ids = List(selection);
            if (ids.FirstOrDefault(id => corpora.All(corpus => corpus.Id != id)) is { } unknown)
            {
                return await UsageErrorAsync(error,
                    $"--corpus: no corpus '{unknown}' in {options["--corpora-dir"]}; it has {string.Join(", ", corpora.Select(c => c.Id))}.")
                    .ConfigureAwait(false);
            }

            if (Repeated(ids) is { } repeatedId)
            {
                return await UsageErrorAsync(error, $"--corpus names '{repeatedId}' twice.").ConfigureAwait(false);
            }

            corpora = [.. corpora.Where(corpus => ids.Contains(corpus.Id))];

            // A corpus of only dream comparisons has no live question: refused by name, alone or among ordinary ones, rather
            // than silently dropped. (A run that names no corpus skips it instead: EvalCorpus.ForMode.)
            if (live is not null && corpora.FirstOrDefault(corpus => corpus.ComparisonOnly) is { } comparisonOnly)
            {
                return await UsageErrorAsync(error,
                    $"--corpus: corpus '{comparisonOnly.Id}' is offline-only (it holds only dream-comparison questions) and cannot be run live.")
                    .ConfigureAwait(false);
            }
        }

        var pricing = options.TryGetValue("--pricing", out var pricingPath) ? PricingFile.Load(pricingPath) : null;
        var settings = new EvalRunSettings(live, corpora, levels, pricing, GitSha(configuration));
        var directory = options["--out"];
        var results = await EvalRunner.RunAsync(settings, configuration, liveAI, ct, addServices,
            (sofar, token) => sofar.WritePartialAsync(directory, token)).ConfigureAwait(false);
        var (jsonPath, markdownPath) = await results.WriteAsync(directory, ct).ConfigureAwait(false);
        results.DeletePartial(directory);

        await output.WriteLineAsync($"Run {results.RunId} ({EvalJson.Name(results.Mode)}): {results.Questions.Count} answers.")
            .ConfigureAwait(false);
        foreach (var row in results.Metrics.Accuracy.ByLevel)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"  {row.Key}: {row.Correct}/{row.Total} correct ({(row.Accuracy is { } share ? $"{share * 100:0.0}%" : "none scored")}), {row.Failed} failed"))
                .ConfigureAwait(false);
        }

        await output.WriteLineAsync($"Wrote {jsonPath}").ConfigureAwait(false);
        await output.WriteLineAsync($"Wrote {markdownPath}").ConfigureAwait(false);
        return await ExitCodeAsync(results, error).ConfigureAwait(false);
    }

    /// <summary>Failed only when so many calls failed that the run's figures mean nothing (<see cref="EvalFailure.MaxFailedShare"/>).</summary>
    private static async Task<int> ExitCodeAsync(EvalResults results, TextWriter error)
    {
        var failed = results.Questions.Where(question => question.Verdict == AnswerVerdict.Failed).ToList();
        var precision = results.Metrics.ConclusionPrecision;
        foreach (var group in failed.GroupBy(question => question.Failure).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            await error.WriteLineAsync($"{group.Count()} of {results.Questions.Count} answers failed: {group.Key}.").ConfigureAwait(false);
        }

        if (precision is { Failed: > 0 })
        {
            await error.WriteLineAsync($"{precision.Failed} of {precision.Total + precision.Failed} conclusions could not be judged.")
                .ConfigureAwait(false);
        }

        if (!EvalFailure.TooMany(failed.Count, results.Questions.Count)
            && (precision is null || !EvalFailure.TooMany(precision.Failed, precision.Total + precision.Failed)))
        {
            return Succeeded;
        }

        await error.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"error: more than {EvalFailure.MaxFailedShare * 100:0}% failed, so the run's figures are not usable. The results are written.")).ConfigureAwait(false);
        return Failed;
    }

    private static async Task<int> ReportAsync(Dictionary<string, string> options, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (Missing(options, "--results", "--pricing") is { } missing)
        {
            return await UsageErrorAsync(error, missing).ConfigureAwait(false);
        }

        var (jsonPath, markdownPath) = await EvalResults.ReportAsync(options["--results"], options["--pricing"], ct).ConfigureAwait(false);
        await output.WriteLineAsync($"Wrote {jsonPath}").ConfigureAwait(false);
        await output.WriteLineAsync($"Wrote {markdownPath}").ConfigureAwait(false);
        return Succeeded;
    }

    /// <summary>Reads <c>--name value</c> pairs into <paramref name="options"/>; the problem with them, if any.</summary>
    private static string? ReadOptions(IReadOnlyList<string> args, string[] known, Dictionary<string, string> options)
    {
        for (var i = 0; i < args.Count; i += 2)
        {
            var name = args[i];
            if (!known.Contains(name))
            {
                return $"Unknown argument '{name}'.";
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                return $"{name} needs a value.";
            }

            if (!options.TryAdd(name, args[i + 1]))
            {
                return $"{name} is given twice.";
            }
        }

        return null;
    }

    private static string? Missing(Dictionary<string, string> options, params string[] required) =>
        required.FirstOrDefault(name => !options.ContainsKey(name)) is { } name ? $"{name} is required." : null;

    /// <summary>A comma-separated list; an empty entry is kept, so it is reported rather than skipped.</summary>
    private static List<string> List(string value) => [.. value.Split(',', StringSplitOptions.TrimEntries)];

    private static string? Repeated(List<string> values) =>
        values.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1)?.Key;

    private static async Task<int> UsageErrorAsync(TextWriter error, string problem)
    {
        await error.WriteLineAsync(problem).ConfigureAwait(false);
        await error.WriteLineAsync().ConfigureAwait(false);
        await error.WriteLineAsync(Usage).ConfigureAwait(false);
        return UsageError;
    }

    /// <summary>The revision evaluated: <c>GITHUB_SHA</c> in a workflow, else the working tree's <c>HEAD</c>, else "unknown".</summary>
    private static string GitSha(IConfiguration configuration)
    {
        if (configuration["GITHUB_SHA"] is { Length: > 0 } sha)
        {
            return sha;
        }

        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", ["rev-parse", "HEAD"])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            });
            if (git is null)
            {
                return "unknown";
            }

            var head = git.StandardOutput.ReadToEnd().Trim();
            return git.WaitForExit(TimeSpan.FromSeconds(10)) && git.ExitCode == 0 && head.Length > 0 ? head : "unknown";
        }
        catch (Win32Exception)
        {
            // git is not installed.
            return "unknown";
        }
    }
}
