namespace SqlWorkbay.Core;

public sealed record SqlFormattingRules(
    IReadOnlySet<string>? PreserveKeywordCase = null,
    HashSet<string>? SelectModifiers = null,
    bool TreatIdentifiersAsKeywords = false,
    bool SquareBracketExpressions = false,
    bool DistinctOn = false,
    bool Top = false,
    Func<string, SqlToken[], bool>? CanFormat = null);
