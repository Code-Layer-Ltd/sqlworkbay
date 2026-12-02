using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerResultEdit : IResultEdit
{
    internal SqlServerResultEdit(ResultColumnOrigin target, SqlServerColumn column, string? original,
        IReadOnlyList<(SqlServerColumn Column, string Value)> keys)
    {
        Target = target;
        Column = column;
        OriginalValue = original;
        Keys = keys;
    }

    public ResultColumnOrigin Target { get; }
    public string? OriginalValue { get; }
    public bool AllowsNull => Column.Nullable;
    internal SqlServerColumn Column { get; }
    internal IReadOnlyList<(SqlServerColumn Column, string Value)> Keys { get; }

    public static int CountRows(IEnumerable<ResultEditChange> changes) => GroupRows(changes).Count();

    public static IReadOnlyList<SqlServerResultUpdate> BuildUpdates(IEnumerable<ResultEditChange> changes) =>
        GroupRows(changes).Select(group => new SqlServerResultUpdate(group.Key, group.ToArray())).ToArray();

    private static IEnumerable<IGrouping<SqlServerResultEdit, ResultEditChange>> GroupRows(IEnumerable<ResultEditChange> changes) =>
        changes.GroupBy(change => (SqlServerResultEdit)change.Edit, RowComparer.Instance);

    internal static bool IsSupported(SqlServerColumn column) => !column.UserDefined && !column.Encrypted &&
        column.Type is "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or
            "smallmoney" or "char" or "varchar" or "nchar" or "nvarchar" or "date" or "datetime" or "datetime2" or
            "smalldatetime" or "datetimeoffset" or "time" or "uniqueidentifier" or "binary" or "varbinary" or "timestamp" or "rowversion";

    private sealed class RowComparer : IEqualityComparer<SqlServerResultEdit>
    {
        internal static readonly RowComparer Instance = new();

        public bool Equals(SqlServerResultEdit? x, SqlServerResultEdit? y) => ReferenceEquals(x, y) ||
            x is not null && y is not null && x.Target.Database == y.Target.Database && x.Column.ObjectId == y.Column.ObjectId &&
            x.Keys.SequenceEqual(y.Keys);

        public int GetHashCode(SqlServerResultEdit edit)
        {
            var hash = new HashCode();
            hash.Add(edit.Target.Database, StringComparer.Ordinal);
            hash.Add(edit.Column.ObjectId);
            foreach (var key in edit.Keys)
            {
                hash.Add(key);
            }
            return hash.ToHashCode();
        }
    }
}

public sealed class SqlServerResultUpdate : IResultUpdate
{
    internal SqlServerResultUpdate(SqlServerResultEdit first, IReadOnlyList<ResultEditChange> changes)
    {
        First = first;
        Changes = changes;
        Table = new DatabaseObject(first.Target.Schema, first.Target.Table, DatabaseObjectKind.Table, first.Target.Database);
        string target = QualifiedName(Table);
        var parameters = new List<EditParameter>();
        var checks = new List<string>();
        var readback = new List<string>();
        var assignments = new List<string>();
        foreach (var (column, value) in first.Keys)
        {
            string predicate = Predicate(column, value);
            checks.Add(predicate);
            if (column.KeyOrdinal > 0)
            {
                readback.Add(predicate);
            }
        }
        var seen = new HashSet<int>();
        foreach (var change in changes)
        {
            var edit = (SqlServerResultEdit)change.Edit;
            if (!seen.Add(edit.Column.Ordinal))
            {
                throw new InvalidOperationException($"Column {edit.Column.Name} is edited more than once for the same row.");
            }
            if (change.Value is null && !edit.AllowsNull)
            {
                throw new InvalidOperationException($"Column {edit.Column.Name} requires a value.");
            }
            checks.Add(Predicate(edit.Column, edit.OriginalValue));
            assignments.Add($"{QuoteIdentifier(edit.Column.Name)} = {Parameter(edit.Column, change.Value)}");
        }

        Parameters = parameters;
        if (first.Keys.FirstOrDefault(key => key.Column.Type is "timestamp" or "rowversion").Column is { } revision)
        {
            RowVersion = first.Target with { Column = revision.Name };
        }
        UpdateSql = $"UPDATE {target} SET {string.Join(", ", assignments)}\r\n" +
            $"OUTPUT CONVERT(bit, 1) INTO @SqlWorkbayAffected\r\nWHERE {string.Join("\r\n  AND ", checks)};";
        var storedColumns = changes.Select(change => QuoteIdentifier(change.Edit.Target.Column));
        if (RowVersion is { } rowVersion)
        {
            storedColumns = storedColumns.Append(QuoteIdentifier(rowVersion.Column));
        }
        ReadbackSql = $"SELECT {string.Join(", ", storedColumns)} " +
            $"FROM {target} WHERE {string.Join(" AND ", readback)};";
        Sql = string.Join("\r\n", parameters.Select(parameter => parameter.Declaration)) + "\r\n" +
            "DECLARE @SqlWorkbayAffected table (value bit NOT NULL);\r\n" + UpdateSql +
            "\r\nIF (SELECT COUNT_BIG(*) FROM @SqlWorkbayAffected) <> 1 THROW 51000, 'The original row or values changed.', 1;";

        string Parameter(SqlServerColumn column, string? value)
        {
            var parameter = EditParameter.Create($"@p{parameters.Count}", column, value);
            parameters.Add(parameter);
            return parameter.Name;
        }

        string Predicate(SqlServerColumn column, string? value)
        {
            string name = QuoteIdentifier(column.Name);
            if (value is null)
            {
                return $"{name} IS NULL";
            }
            string parameter = Parameter(column, value);
            return column.Type is "char" or "varchar" or "nchar" or "nvarchar"
                ? $"DATALENGTH(CONVERT(nvarchar(max), {name})) = DATALENGTH({parameter}) AND " +
                  $"CONVERT(varbinary(max), CONVERT(nvarchar(max), {name})) = CONVERT(varbinary(max), {parameter})"
                : $"{name} = {parameter}";
        }
    }

    public string Sql { get; }
    public IReadOnlyList<ResultEditChange> Changes { get; }
    public ResultColumnOrigin? RowVersion { get; }
    internal SqlServerResultEdit First { get; }
    internal DatabaseObject Table { get; }
    internal string UpdateSql { get; }
    internal string ReadbackSql { get; }
    internal IReadOnlyList<EditParameter> Parameters { get; }
}

internal sealed record EditParameter(string Name, SqlDbType Type, string DeclarationType, object Value, string Literal, int Size, byte Precision, byte Scale)
{
    internal string Declaration => $"DECLARE {Name} {DeclarationType} = {Literal};";

    internal SqlParameter MakeParameter() => new(Name, Type)
    {
        Value = Value,
        Size = Size,
        Precision = Precision,
        Scale = Scale
    };

    internal static EditParameter Create(string name, SqlServerColumn column, string? text)
    {
        try
        {
            var type = column.Type switch
            {
                "char" or "varchar" or "nchar" or "nvarchar" => SqlDbType.NVarChar,
                "timestamp" or "rowversion" or "binary" or "varbinary" => SqlDbType.VarBinary,
                "numeric" => SqlDbType.Decimal,
                _ => Enum.Parse<SqlDbType>(column.Type, ignoreCase: true)
            };
            string declaration = type switch
            {
                SqlDbType.NVarChar => "nvarchar(max)",
                SqlDbType.VarBinary => "varbinary(max)",
                _ => column.TypeDeclaration
            };
            int size = type is SqlDbType.NVarChar or SqlDbType.VarBinary ? -1 : 0;
            if (text is null)
            {
                return new EditParameter(name, type, declaration, DBNull.Value, "NULL", size, column.Precision, column.Scale);
            }
            var culture = CultureInfo.InvariantCulture;
            object value = type switch
            {
                SqlDbType.NVarChar => text,
                SqlDbType.VarBinary when text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) => Convert.FromHexString(text.AsSpan(2)),
                SqlDbType.Bit when text is "0" or "1" => text == "1",
                SqlDbType.TinyInt => byte.Parse(text, NumberStyles.Integer, culture),
                SqlDbType.SmallInt => short.Parse(text, NumberStyles.Integer, culture),
                SqlDbType.Int => int.Parse(text, NumberStyles.Integer, culture),
                SqlDbType.BigInt => long.Parse(text, NumberStyles.Integer, culture),
                SqlDbType.Decimal => ExactDecimal(text, column),
                SqlDbType.Money or SqlDbType.SmallMoney => decimal.Parse(text, NumberStyles.Number, culture),
                SqlDbType.Date => DateTime.ParseExact(text, "yyyy-MM-dd", culture),
                SqlDbType.Time => TimeSpan.Parse(text, culture),
                SqlDbType.DateTimeOffset => DateTimeOffset.Parse(text, culture, DateTimeStyles.None),
                SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime =>
                    DateTime.Parse(text, culture, DateTimeStyles.None),
                SqlDbType.UniqueIdentifier => Guid.Parse(text),
                _ => throw new FormatException()
            };
            string literal = value switch
            {
                byte[] bytes => "0x" + Convert.ToHexString(bytes),
                DateTime date when type == SqlDbType.Date => UnicodeLiteral(date.ToString("yyyy-MM-dd", culture)),
                DateTime date => UnicodeLiteral(date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", culture)),
                DateTimeOffset date => UnicodeLiteral(date.ToString("O", culture)),
                TimeSpan time => UnicodeLiteral(time.ToString("c", culture)),
                Guid guid => UnicodeLiteral(guid.ToString()),
                string textValue => UnicodeLiteral(textValue),
                bool boolean => boolean ? "1" : "0",
                IFormattable formattable => formattable.ToString(null, culture),
                _ => value.ToString()!
            };
            return new EditParameter(name, type, declaration, value, literal, size, column.Precision, column.Scale);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or SqlTypeException or ArgumentException)
        {
            throw new InvalidOperationException($"Enter a valid {column.TypeDeclaration} value for {column.Name}.", exception);
        }
    }

    private static SqlDecimal ExactDecimal(string text, SqlServerColumn column)
    {
        var value = SqlDecimal.Parse(text);
        var converted = SqlDecimal.ConvertToPrecScale(value, column.Precision, column.Scale);
        return value.CompareTo(converted) == 0 ? converted : throw new FormatException();
    }
}
