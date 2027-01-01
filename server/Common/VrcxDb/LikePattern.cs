namespace VRCX.Common.VrcxDb;

/// <summary>
/// Text someone typed, as a LIKE pattern that matches it as written. The escape character has to be
/// named beside the pattern: <c>EF.Functions.ILike(column, pattern)</c> is sent as
/// <c>ILIKE @pattern ESCAPE ''</c>, which turns escaping off, so the backslashes written here would
/// be matched as backslashes and a name such as <c>a_b</c> would never be found. Pass
/// <see cref="Escape"/> as the third argument. Raw SQL needs nothing: Postgres escapes with a
/// backslash unless told otherwise.
/// </summary>
public static class LikePattern
{
    /// <summary>The escape character <see cref="Containing"/> writes.</summary>
    public const string Escape = "\\";

    /// <summary>The pattern that matches the text anywhere in a value.</summary>
    public static string Containing(string text) => "%" + Exactly(text) + "%";

    /// <summary>The pattern that matches the whole value, ignoring case.</summary>
    public static string Exactly(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
