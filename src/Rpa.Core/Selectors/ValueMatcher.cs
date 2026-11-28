using System.Text.RegularExpressions;

namespace Rpa.Core.Selectors;

/// <summary>
/// Pattern syntax for selector values:
/// <list type="bullet">
/// <item><c>Save</c>: exact, case-insensitive</item>
/// <item><c>Cust*</c>: wildcard with <c>*</c> and <c>?</c></item>
/// <item><c>re:^Inv\d+$</c>: .NET regular expression, case-insensitive</item>
/// </list>
/// </summary>
public static class ValueMatcher
{
    private const string RegexPrefix = "re:";

    public static bool IsMatch(string pattern, string? value)
    {
        value ??= string.Empty;
        if (pattern.StartsWith(RegexPrefix, StringComparison.Ordinal))
            return Regex.IsMatch(value, pattern[RegexPrefix.Length..],
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        if (pattern.Contains('*') || pattern.Contains('?'))
        {
            var re = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            return Regex.IsMatch(value, re, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        }

        return string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase);
    }
}
