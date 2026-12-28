using System.Text.RegularExpressions;

namespace Nocturne.Infrastructure.Cache.Abstractions;

/// <summary>
/// The keys <see cref="ICacheService.RemoveByPatternAsync"/> removes for a pattern: <c>*</c> is any run of
/// characters, separators included, <c>?</c> is one, and case is ignored.
/// </summary>
public static class CacheKeyPattern
{
    public static Regex ToRegex(string pattern) =>
        new($"^{Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".")}\\z",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);
}
