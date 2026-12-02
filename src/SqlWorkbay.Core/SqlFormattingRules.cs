namespace SqlWorkbay.Core;

public sealed record SqlFormattingRules(
    IReadOnlySet<string>? PreserveKeywordCase = null,
    HashSet<string>? SelectModifiers = null,
    bool TreatIdentifiersAsKeywords = false,
    bool SquareBracketExpressions = false,
    Func<string, SqlToken[], string?[], int, int>? ReadDistinctSuffix = null,
    bool Top = false,
    Func<string, SqlToken[], bool>? CanFormat = null);
