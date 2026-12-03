using System.Text;
using System.Xml;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;

namespace SqlWorkbay.SqlServer;

public sealed partial class SqlServerSession
{
    public async Task<(QuerySummary Summary, ExecutionPlan? Plan, string? PlanNotice)> ExecuteWithActualPlanAsync(
        string Sql, Func<QueryUpdate, ValueTask> Publish, CancellationToken Token, int? DefaultSelectLimit = null, int FirstLine = 1,
        StructuredValueStore? ValueStore = null)
    {
        var Batches = SqlServerLanguage.SplitBatches(Sql, FirstLine);
        if (Batches.Any(Batch => SqlServerLanguage.ChangesPlanMode(Batch.Text)))
        {
            throw new InvalidOperationException("Use Execute for statements that set STATISTICS XML, STATISTICS PROFILE, SHOWPLAN, NOEXEC, PARSEONLY, or FMTONLY.");
        }

        var Capture = new ActualPlanCapture();
        bool Enable = !await IsStatisticsXmlOnAsync(Token).ConfigureAwait(false);
        QuerySummary Summary;
        try
        {
            if (Enable)
            {
                await SetStatisticsXmlAsync(true, Token).ConfigureAwait(false);
            }
            Summary = await ExecuteBatchesAsync(Batches, Publish, Token, DefaultSelectLimit, Capture, ValueStore).ConfigureAwait(false);
        }
        finally
        {
            if (Enable)
            {
                try
                {
                    using var Cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await SetStatisticsXmlAsync(false, Cleanup.Token).ConfigureAwait(false);
                }
                catch
                {
                    Usable = false;
                }
            }
        }

        if (!IsConnected)
        {
            throw new InvalidOperationException("The tab session was closed because SQL Server could not restore its plan settings.");
        }
        return (Summary, Capture.Build(), Capture.Notice);
    }

    private async Task<bool> IsStatisticsXmlOnAsync(CancellationToken Token)
    {
        // STATISTICS XML is absent from @@OPTIONS. A constant scan also detects active SHOWPLAN or NOEXEC.
        await using var Probe = new SqlCommand("SELECT n FROM (VALUES (1), (2)) AS plan_probe(n);", Connection) { CommandTimeout = 3 };
        await using var Reader = await Probe.ExecuteReaderAsync(Token).ConfigureAwait(false);
        if (Reader.FieldCount != 1 || Reader.GetFieldType(0) != typeof(int) ||
            !await Reader.ReadAsync(Token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("SQL Server is in a mode that prevents query execution. Restore normal execution before capturing an actual plan.");
        }

        while (await Reader.NextResultAsync(Token).ConfigureAwait(false))
        {
            if (ActualPlanCapture.IsPlanColumn(Reader))
            {
                return true;
            }
        }
        return false;
    }

    private async Task SetStatisticsXmlAsync(bool Enabled, CancellationToken Token)
    {
        await using var Command = new SqlCommand(Enabled ? "SET STATISTICS XML ON;" : "SET STATISTICS XML OFF;", Connection)
        {
            CommandTimeout = 3
        };
        await Command.ExecuteNonQueryAsync(Token).ConfigureAwait(false);
    }

    private sealed class ActualPlanCapture
    {
        private readonly List<string> Documents = [];
        private int RemainingCharacters = 16 * 1024 * 1024;
        private bool Limited;

        public string? Notice => Limited ? "Some actual plans exceeded the capture size limit." :
            Documents.Count == 0 ? "SQL Server returned no actual plan for this execution." : null;

        public static bool IsPlanColumn(SqlDataReader Reader) => Reader.FieldCount == 1 &&
            Reader.GetDataTypeName(0) == "nvarchar" &&
            Reader.GetName(0) is "Microsoft SQL Server 2005 XML Showplan" or "Microsoft SQL Server XML Showplan";

        public async Task<ResultRow?> ReadCandidateAsync(SqlDataReader Reader, CancellationToken Token)
        {
            if (await Reader.IsDBNullAsync(0, Token).ConfigureAwait(false))
            {
                return new ResultRow([null]);
            }

            using var Text = Reader.GetTextReader(0);
            var Buffer = new char[TextLimit + 1];
            int Count = await Text.ReadBlockAsync(Buffer.AsMemory(), Token).ConfigureAwait(false);
            string Start = new(Buffer, 0, Count);
            if (!SqlServerPlan.HasPlanRoot(Start))
            {
                return Count <= TextLimit ? new ResultRow([Start]) : new ResultRow([Start[..TextLimit]], [true]);
            }

            var Xml = new StringBuilder();
            while (Count > 0)
            {
                if (Count > RemainingCharacters - Xml.Length)
                {
                    Limited = true;
                    return null;
                }
                Xml.Append(Buffer, 0, Count);
                Count = await Text.ReadBlockAsync(Buffer.AsMemory(), Token).ConfigureAwait(false);
            }
            RemainingCharacters -= Xml.Length;
            Documents.Add(Xml.ToString());
            return null;
        }

        public ExecutionPlan? Build()
        {
            if (Documents.Count == 0)
            {
                return null;
            }

            try
            {
                return SqlServerPlan.Read(Documents, IsActual: true) with { Note = Notice };
            }
            catch (XmlException)
            {
                return new ExecutionPlan(string.Join(Environment.NewLine, Documents), "XML", null, false, IsActual: true,
                    Note: "Some actual plan XML could not be diagrammed.");
            }
        }
    }
}
