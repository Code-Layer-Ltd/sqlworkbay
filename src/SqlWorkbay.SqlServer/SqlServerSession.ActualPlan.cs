using System.Text;
using System.Xml;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession
{
    public async Task<(QuerySummary Summary, ExecutionPlan? Plan, string? PlanNotice)> ExecuteWithActualPlanAsync(
        string sql, Func<QueryUpdate, ValueTask> publish, CancellationToken token, int? defaultSelectLimit = null, int firstLine = 1)
    {
        var batches = SqlServerLanguage.SplitBatches(sql, firstLine);
        if (batches.Any(batch => SqlServerLanguage.ChangesPlanMode(batch.Text)))
        {
            throw new InvalidOperationException("Use Execute for statements that set STATISTICS XML, STATISTICS PROFILE, SHOWPLAN, NOEXEC, PARSEONLY, or FMTONLY.");
        }

        var capture = new ActualPlanCapture();
        bool enable = !await IsStatisticsXmlOnAsync(token).ConfigureAwait(false);
        QuerySummary summary;
        try
        {
            if (enable)
            {
                await SetStatisticsXmlAsync(true, token).ConfigureAwait(false);
            }
            summary = await ExecuteBatchesAsync(batches, publish, token, defaultSelectLimit, capture).ConfigureAwait(false);
        }
        finally
        {
            if (enable)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await SetStatisticsXmlAsync(false, cleanup.Token).ConfigureAwait(false);
                }
                catch
                {
                    _usable = false;
                }
            }
        }

        if (!IsConnected)
        {
            throw new InvalidOperationException("The tab session was closed because SQL Server could not restore its plan settings.");
        }
        return (summary, capture.Build(), capture.Notice);
    }

    private async Task<bool> IsStatisticsXmlOnAsync(CancellationToken token)
    {
        // STATISTICS XML is absent from @@OPTIONS. A constant scan also detects active SHOWPLAN or NOEXEC.
        using var probe = new SqlCommand("SELECT n FROM (VALUES (1), (2)) AS plan_probe(n);", _connection) { CommandTimeout = 3 };
        await using var reader = await probe.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (reader.FieldCount != 1 || reader.GetFieldType(0) != typeof(int) ||
            !await reader.ReadAsync(token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("SQL Server is in a mode that prevents query execution. Restore normal execution before capturing an actual plan.");
        }

        while (await reader.NextResultAsync(token).ConfigureAwait(false))
        {
            if (ActualPlanCapture.IsPlanColumn(reader))
            {
                return true;
            }
        }
        return false;
    }

    private async Task SetStatisticsXmlAsync(bool enabled, CancellationToken token)
    {
        using var command = new SqlCommand(enabled ? "SET STATISTICS XML ON;" : "SET STATISTICS XML OFF;", _connection)
        {
            CommandTimeout = 3
        };
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private sealed class ActualPlanCapture
    {
        private readonly List<string> _documents = [];
        private int _remainingCharacters = 16 * 1024 * 1024;
        private bool _limited;

        public string? Notice => _limited ? "Some actual plans exceeded the capture size limit." :
            _documents.Count == 0 ? "SQL Server returned no actual plan for this execution." : null;

        public static bool IsPlanColumn(SqlDataReader reader) => reader.FieldCount == 1 &&
            reader.GetDataTypeName(0) == "nvarchar" &&
            reader.GetName(0) is "Microsoft SQL Server 2005 XML Showplan" or "Microsoft SQL Server XML Showplan";

        public async Task<ResultRow?> ReadCandidateAsync(SqlDataReader reader, CancellationToken token)
        {
            if (await reader.IsDBNullAsync(0, token).ConfigureAwait(false))
            {
                return new ResultRow([null]);
            }

            using var text = reader.GetTextReader(0);
            var buffer = new char[TextLimit + 1];
            int count = await text.ReadBlockAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            string start = new(buffer, 0, count);
            if (!SqlServerPlan.HasPlanRoot(start))
            {
                return count <= TextLimit ? new ResultRow([start]) : new ResultRow([start[..TextLimit]], [true]);
            }

            var xml = new StringBuilder();
            while (count > 0)
            {
                if (count > _remainingCharacters - xml.Length)
                {
                    _limited = true;
                    return null;
                }
                xml.Append(buffer, 0, count);
                count = await text.ReadBlockAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            }
            _remainingCharacters -= xml.Length;
            _documents.Add(xml.ToString());
            return null;
        }

        public ExecutionPlan? Build()
        {
            if (_documents.Count == 0)
            {
                return null;
            }

            try
            {
                return SqlServerPlan.Read(_documents, isActual: true) with { Note = Notice };
            }
            catch (XmlException)
            {
                return new ExecutionPlan(string.Join(Environment.NewLine, _documents), "XML", null, false, IsActual: true,
                    Note: "Some actual plan XML could not be diagrammed.");
            }
        }
    }
}
