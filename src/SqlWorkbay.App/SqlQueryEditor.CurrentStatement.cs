using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    private DispatcherTimer? StatementHighlightTimer;
    private (string Document, SqlTextSpan Range)? ExecutedStatement;

    internal void ShowExecutedStatement(SqlTextSpan Range)
    {
        ExecutedStatement = (Text, Range);
        if (StatementHighlightTimer is null)
        {
            StatementHighlightTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            StatementHighlightTimer.Tick += (_, _) => ClearExecutedStatement();
        }
        StatementHighlightTimer.Stop();
        StatementHighlightTimer.Start();
        InvalidateSyntax();
    }

    private void ClearExecutedStatement()
    {
        StatementHighlightTimer?.Stop();
        ExecutedStatement = null;
        InvalidateSyntax();
    }
}
