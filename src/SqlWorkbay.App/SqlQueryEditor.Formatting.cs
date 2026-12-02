namespace SqlWorkbay.App;

public sealed partial class SqlQueryEditor
{
    internal async Task FormatSqlAsync()
    {
        var Provider = DatabaseProviders.Get(Engine);
        if (IsReadOnly || !Provider.SupportsSqlFormatting)
        {
            return;
        }

        ResetCompletion();
        string Sql = Text;
        int Start = SelectionStart;
        int Length = SelectionLength;
        var Format = Sql.Length <= SynchronousCompletionLimit
            ? Provider.FormatSql(Sql, Start, Length)
            : await Task.Run(() => Provider.FormatSql(Sql, Start, Length));

        if (Format is not { } Result || !IsVisible || IsReadOnly ||
            !ReferenceEquals(Text, Sql) || SelectionStart != Start || SelectionLength != Length || Engine != Provider.Engine)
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
