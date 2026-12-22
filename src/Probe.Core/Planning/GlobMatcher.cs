using System.Text.RegularExpressions;

namespace Probe.Core.Planning;

public static class GlobMatcher
{
    public static bool IsMatch(string input, string pattern, bool ignoreCase = true)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return false;
        }

        var normalizedInput = input.Replace('\\', '/');
        var normalizedPattern = pattern.Replace('\\', '/');

        var regexPattern = "^" + Regex.Escape(normalizedPattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", ".") + "$";

        var options = ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
        return Regex.IsMatch(normalizedInput, regexPattern, options);
    }

    public static bool IsAnyMatch(string input, IEnumerable<string> patterns, bool ignoreCase = true)
    {
        foreach (var pattern in patterns)
        {
            if (IsMatch(input, pattern, ignoreCase))
            {
                return true;
            }

            // Also match filename or segment suffix when pattern has no slash (e.g. "*.Designer.cs", "*.Tests")
            if (!pattern.Contains('/') && !pattern.Contains('\\'))
            {
                var fileName = Path.GetFileName(input);
                if (!string.IsNullOrEmpty(fileName) && IsMatch(fileName, pattern, ignoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
