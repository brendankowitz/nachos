using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

namespace Nachos.DataLayer.SqlServer.Tests;

/// <summary>What the actual plans of one command did with <c>dbo.Conclusions</c> and <c>dbo.DreamRuns</c>, and how long it took.</summary>
/// <param name="Accesses">Every operator on one of the two tables, writes included.</param>
/// <param name="ServerMs">The elapsed time SQL Server reports for the command's statements, without compiling them.</param>
/// <param name="TotalMs">The time the command took the client, compiling and returning the plans included.</param>
internal sealed record StatementPlan(IReadOnlyList<StatementPlan.Access> Accesses, long ServerMs, long TotalMs)
{
    public long RowsRead => Accesses.Sum(access => access.Rows);

    /// <summary>Runs the command in a transaction that is rolled back, with <c>SET STATISTICS XML</c> on.</summary>
    public static async Task<StatementPlan> MeasureAsync(string connectionString, string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection))
        {
            await on.ExecuteNonQueryAsync();
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        var plans = new List<XDocument>();
        var watch = Stopwatch.StartNew();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        plans.Add(XDocument.Parse(text));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        watch.Stop();
        await transaction.RollbackAsync();
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var accesses = plans.Descendants(ns + "RelOp")
            .Select(op => new Access(
                (string)op.Attribute("PhysicalOp")!,
                // The operator's own object, not one of an operator below it.
                (string?)op.Elements().Where(e => e.Name != ns + "RelOp").Elements(ns + "Object").FirstOrDefault()?.Attribute("Table") ?? string.Empty,
                op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                    .Sum(t => long.Parse((string?)t.Attribute("ActualRowsRead") ?? (string)t.Attribute("ActualRows")!, CultureInfo.InvariantCulture))))
            .Where(access => access.Table is "[Conclusions]" or "[DreamRuns]")
            .ToList();
        var serverMs = plans.Descendants(ns + "QueryTimeStats").Sum(stats => (long?)stats.Attribute("ElapsedTime") ?? 0);
        return new StatementPlan(accesses, serverMs, watch.ElapsedMilliseconds);
    }

    public override string ToString() => $"{RowsRead} rows read, {ServerMs} ms in SQL Server, {TotalMs} ms in all";

    /// <param name="Operator">The physical operator.</param>
    /// <param name="Table">The table, in brackets.</param>
    /// <param name="Rows">The rows it read over all its executions, or for a write those it passed on.</param>
    internal sealed record Access(string Operator, string Table, long Rows)
    {
        public bool IsScan => Operator.Contains("Scan", StringComparison.Ordinal);

        public bool IsWrite => Operator.EndsWith("Update", StringComparison.Ordinal)
            || Operator.EndsWith("Insert", StringComparison.Ordinal)
            || Operator.EndsWith("Delete", StringComparison.Ordinal);
    }
}
