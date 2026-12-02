namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    internal async Task FormatSqlAsync()
    {
        if (IsReadOnly)
        {
            return;
        }

        ResetCompletion();
        string sql = Text;
        int start = SelectionStart;
        int length = SelectionLength;
        var engine = Engine;
        var format = sql.Length <= SynchronousCompletionLimit
            ? SqlQueryFormatter.Format(sql, engine, start, length)
            : await Task.Run(() => SqlQueryFormatter.Format(sql, engine, start, length));

        if (format is not { } result || !IsVisible || IsReadOnly ||
            !ReferenceEquals(Text, sql) || SelectionStart != start || SelectionLength != length || Engine != engine)
        {
            return;
        }

        BeginChange();
        try
        {
            if (length == 0)
            {
                SelectAll();
                SelectedText = result.Text;
                CaretIndex = result.Caret;
            }
            else
            {
                int replacementLength = result.Text.Length - (sql.Length - length);
                SelectedText = result.Text.Substring(start, replacementLength);
                Select(start, replacementLength);
            }
        }
        finally
        {
            EndChange();
        }
    }
}
