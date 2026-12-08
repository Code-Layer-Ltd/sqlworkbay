using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlWorkbay.Core;
using static SqlWorkbay.SqlServer.SqlServerLanguage;

namespace SqlWorkbay.SqlServer;

public sealed class SqlServerResultEdit : IResultEdit
{
    internal SqlServerResultEdit(ResultColumnOrigin TargetArgument, SqlServerColumn ColumnArgument, string? Original,
        IReadOnlyList<(SqlServerColumn Column, string Value)> KeysArgument)
    {
        Target = TargetArgument;
        Column = ColumnArgument;
        OriginalValue = Original;
        Keys = KeysArgument;
    }

    public ResultColumnOrigin Target { get; }
    public string? OriginalValue { get; }
    public bool AllowsNull => Column.Nullable;
    public bool AllowsLineBreaks => Column.IsText;
    internal SqlServerColumn Column { get; }
    internal IReadOnlyList<(SqlServerColumn Column, string Value)> Keys { get; }

    public static int CountRows(IEnumerable<ResultEditChange> Changes) => GroupRows(Changes).Count();

    public static IReadOnlyList<SqlServerResultUpdate> BuildUpdates(IEnumerable<ResultEditChange> Changes) =>
        GroupRows(Changes).Select(Group => new SqlServerResultUpdate(Group.Key, Group.ToArray())).ToArray();

    private static IEnumerable<IGrouping<SqlServerResultEdit, ResultEditChange>> GroupRows(IEnumerable<ResultEditChange> Changes) =>
        Changes.GroupBy(Change => (SqlServerResultEdit)Change.Edit, RowComparer.Instance);

    internal static bool IsSupported(SqlServerColumn Column, bool AllowLegacyText = false) => !Column.UserDefined && !Column.Encrypted &&
        (Column.Type is "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or
            "smallmoney" or "char" or "varchar" or "nchar" or "nvarchar" or "date" or "datetime" or "datetime2" or
            "smalldatetime" or "datetimeoffset" or "time" or "uniqueidentifier" or "binary" or "varbinary" or "timestamp" or "rowversion" ||
            (AllowLegacyText && Column.Type is "text" or "ntext"));

    private sealed class RowComparer : IEqualityComparer<SqlServerResultEdit>
    {
        internal static readonly RowComparer Instance = new();

        public bool Equals(SqlServerResultEdit? X, SqlServerResultEdit? Y) => ReferenceEquals(X, Y) ||
            (X is not null && Y is not null && X.Target.Database == Y.Target.Database && X.Column.ObjectId == Y.Column.ObjectId &&
            X.Keys.SequenceEqual(Y.Keys));

        public int GetHashCode(SqlServerResultEdit Edit)
        {
            var Hash = new HashCode();
            Hash.Add(Edit.Target.Database, StringComparer.Ordinal);
            Hash.Add(Edit.Column.ObjectId);
            foreach (var Key in Edit.Keys)
            {
                Hash.Add(Key);
            }
            return Hash.ToHashCode();
        }
    }
}

public sealed class SqlServerResultUpdate : IResultUpdate
{
    internal SqlServerResultUpdate(SqlServerResultEdit FirstArgument, IReadOnlyList<ResultEditChange> ChangesArgument)
    {
        First = FirstArgument;
        Changes = ChangesArgument;
        Table = new DatabaseObject(FirstArgument.Target.Schema, FirstArgument.Target.Table, DatabaseObjectKind.Table, FirstArgument.Target.Database);
        string Target = QualifiedName(Table);
        var ParametersValue = new List<EditParameter>();
        var Checks = new List<string>();
        var Readback = new List<string>();
        var Assignments = new List<string>();
        foreach (var (ColumnValue, Value) in FirstArgument.Keys)
        {
            string PredicateValue = Predicate(ColumnValue, Value);
            Checks.Add(PredicateValue);
            if (ColumnValue.KeyOrdinal > 0)
            {
                Readback.Add(PredicateValue);
            }
        }
        var Seen = new HashSet<int>();
        foreach (var Change in ChangesArgument)
        {
            var Edit = (SqlServerResultEdit)Change.Edit;
            if (!Seen.Add(Edit.Column.Ordinal))
            {
                throw new InvalidOperationException($"Column {Edit.Column.Name} is edited more than once for the same row.");
            }
            if (Change.Value is null && !Edit.AllowsNull)
            {
                throw new InvalidOperationException($"Column {Edit.Column.Name} requires a value.");
            }
            Checks.Add(Predicate(Edit.Column, Edit.OriginalValue));
            Assignments.Add($"{QuoteIdentifier(Edit.Column.Name)} = {Parameter(Edit.Column, Change.Value)}");
        }

        Parameters = ParametersValue;
        if (FirstArgument.Keys.FirstOrDefault(Key => Key.Column.Type is "timestamp" or "rowversion").Column is { } Revision)
        {
            RowVersion = FirstArgument.Target with { Column = Revision.Name };
        }
        UpdateSql = $"UPDATE {Target} SET {string.Join(", ", Assignments)}\r\n" +
            $"OUTPUT CONVERT(bit, 1) INTO @SqlWorkbayAffected\r\nWHERE {string.Join("\r\n  AND ", Checks)};";
        var StoredColumns = ChangesArgument.Select(Change => QuoteIdentifier(Change.Edit.Target.Column));
        if (RowVersion is { } RowVersionValue)
        {
            StoredColumns = StoredColumns.Append(QuoteIdentifier(RowVersionValue.Column));
        }
        ReadbackSql = $"SELECT {string.Join(", ", StoredColumns)} " +
            $"FROM {Target} WHERE {string.Join(" AND ", Readback)};";
        Sql = string.Join("\r\n", ParametersValue.Select(ParameterArgument => ParameterArgument.Declaration)) + "\r\n" +
            "DECLARE @SqlWorkbayAffected table (value bit NOT NULL);\r\n" + UpdateSql +
            "\r\nIF (SELECT COUNT_BIG(*) FROM @SqlWorkbayAffected) <> 1 THROW 51000, 'The original row or values changed.', 1;";

        string Parameter(SqlServerColumn ColumnArgument, string? Value)
        {
            var ParameterValue = EditParameter.Create($"@p{ParametersValue.Count}", ColumnArgument, Value);
            ParametersValue.Add(ParameterValue);
            return ParameterValue.Name;
        }

        string Predicate(SqlServerColumn ColumnArgument, string? Value)
        {
            string Name = QuoteIdentifier(ColumnArgument.Name);
            if (Value is null)
            {
                return $"{Name} IS NULL";
            }
            string ParameterValue = Parameter(ColumnArgument, Value);
            return ColumnArgument.IsText
                ? $"DATALENGTH(CONVERT(nvarchar(max), {Name})) = DATALENGTH({ParameterValue}) AND " +
                  $"CONVERT(varbinary(max), CONVERT(nvarchar(max), {Name})) = CONVERT(varbinary(max), {ParameterValue})"
                : $"{Name} = {ParameterValue}";
        }
    }

    public string Sql { get; }
    public IReadOnlyList<ResultEditChange> Changes { get; }
    public ResultColumnOrigin? RowVersion { get; }
    bool IResultUpdate.RequiresReadBack => true;
    ResultColumnOrigin? IResultUpdate.ConcurrencyColumn => RowVersion;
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

    internal static EditParameter Create(string Name, SqlServerColumn Column, string? Text)
    {
        try
        {
            var Type = Column.Type switch
            {
                "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "json" => SqlDbType.NVarChar,
                "timestamp" or "rowversion" or "binary" or "varbinary" => SqlDbType.VarBinary,
                "numeric" => SqlDbType.Decimal,
                _ => Enum.Parse<SqlDbType>(Column.Type, ignoreCase: true)
            };
            string Declaration = Type switch
            {
                SqlDbType.NVarChar => "nvarchar(max)",
                SqlDbType.VarBinary => "varbinary(max)",
                _ => Column.TypeDeclaration
            };
            int Size = Type is SqlDbType.NVarChar or SqlDbType.VarBinary ? -1 : 0;
            if (Text is null)
            {
                return new EditParameter(Name, Type, Declaration, DBNull.Value, "NULL", Size, Column.Precision, Column.Scale);
            }
            var Culture = CultureInfo.InvariantCulture;
            object Value = Type switch
            {
                SqlDbType.NVarChar or SqlDbType.Xml => Text,
                SqlDbType.VarBinary when Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) => Convert.FromHexString(Text.AsSpan(2)),
                SqlDbType.Bit when Text is "0" or "1" => Text == "1",
                SqlDbType.TinyInt => byte.Parse(Text, NumberStyles.Integer, Culture),
                SqlDbType.SmallInt => short.Parse(Text, NumberStyles.Integer, Culture),
                SqlDbType.Int => int.Parse(Text, NumberStyles.Integer, Culture),
                SqlDbType.BigInt => long.Parse(Text, NumberStyles.Integer, Culture),
                SqlDbType.Decimal => ExactDecimal(Text, Column),
                SqlDbType.Money or SqlDbType.SmallMoney => decimal.Parse(Text, NumberStyles.Number, Culture),
                SqlDbType.Date => DateTime.ParseExact(Text, "yyyy-MM-dd", Culture),
                SqlDbType.Time => TimeSpan.Parse(Text, Culture),
                SqlDbType.DateTimeOffset => DateTimeOffset.Parse(Text, Culture, DateTimeStyles.None),
                SqlDbType.DateTime or SqlDbType.DateTime2 or SqlDbType.SmallDateTime =>
                    DateTime.Parse(Text, Culture, DateTimeStyles.None),
                SqlDbType.UniqueIdentifier => Guid.Parse(Text),
                _ => throw new FormatException()
            };
            string Literal = Value switch
            {
                byte[] Bytes => "0x" + Convert.ToHexString(Bytes),
                DateTime Date when Type == SqlDbType.Date => UnicodeLiteral(Date.ToString("yyyy-MM-dd", Culture)),
                DateTime Date => UnicodeLiteral(Date.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", Culture)),
                DateTimeOffset Date => UnicodeLiteral(Date.ToString("O", Culture)),
                TimeSpan Time => UnicodeLiteral(Time.ToString("c", Culture)),
                Guid GuidValue => UnicodeLiteral(GuidValue.ToString()),
                string TextValue => UnicodeLiteral(TextValue),
                bool Boolean => Boolean ? "1" : "0",
                IFormattable Formattable => Formattable.ToString(null, Culture),
                _ => Value.ToString()!
            };
            return new EditParameter(Name, Type, Declaration, Value, Literal, Size, Column.Precision, Column.Scale);
        }
        catch (Exception Error) when (Error is FormatException or OverflowException or SqlTypeException or ArgumentException)
        {
            throw new InvalidOperationException($"Enter a valid {Column.TypeDeclaration} value for {Column.Name}.", Error);
        }
    }

    private static SqlDecimal ExactDecimal(string Text, SqlServerColumn Column)
    {
        var Value = SqlDecimal.Parse(Text);
        var Converted = SqlDecimal.ConvertToPrecScale(Value, Column.Precision, Column.Scale);
        return Value.CompareTo(Converted) == 0 ? Converted : throw new FormatException();
    }
}
