using System.Windows.Threading;
using SqlWorkbay.Core;

namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    private DispatcherTimer? _statementHighlightTimer;
    private (string Document, SqlTextSpan Range)? _executedStatement;

    internal void ShowExecutedStatement(SqlTextSpan range)
    {
        _executedStatement = (Text, range);
        if (_statementHighlightTimer is null)
        {
            _statementHighlightTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _statementHighlightTimer.Tick += (_, _) => ClearExecutedStatement();
        }
        _statementHighlightTimer.Stop();
        _statementHighlightTimer.Start();
        InvalidateSyntax();
    }

    private void ClearExecutedStatement()
    {
        _statementHighlightTimer?.Stop();
        _executedStatement = null;
        InvalidateSyntax();
    }
}
