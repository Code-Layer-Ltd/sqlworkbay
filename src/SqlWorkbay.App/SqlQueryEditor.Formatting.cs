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
        string Sql = Text;
        int Start = SelectionStart;
        int Length = SelectionLength;
        var EngineValue = Engine;
        var Format = Sql.Length <= SynchronousCompletionLimit
            ? SqlQueryFormatter.Format(Sql, EngineValue, Start, Length)
            : await Task.Run(() => SqlQueryFormatter.Format(Sql, EngineValue, Start, Length));

        if (Format is not { } Result || !IsVisible || IsReadOnly ||
            !ReferenceEquals(Text, Sql) || SelectionStart != Start || SelectionLength != Length || Engine != EngineValue)
        {
            return;
        }

        BeginChange();
        try
        {
            if (Length == 0)
            {
                SelectAll();
                SelectedText = Result.Text;
                CaretIndex = Result.Caret;
            }
            else
            {
                int ReplacementLength = Result.Text.Length - (Sql.Length - Length);
                SelectedText = Result.Text.Substring(Start, ReplacementLength);
                Select(Start, ReplacementLength);
            }
        }
        finally
        {
            EndChange();
        }
    }
}
