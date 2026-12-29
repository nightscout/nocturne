using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Nocturne.Core.Models.Queries;

/// <summary>
/// A caller-supplied regular expression, compiled once for the linear-time engine so a match costs
/// time proportional to its input whatever the pattern's shape. Make one per request and reuse it
/// across rows.
/// </summary>
/// <remarks>
/// A pattern that does not compile matches nothing: invalid syntax, longer than
/// <see cref="MaxLength"/>, a backreference or lookaround, or an automaton past the engine's size
/// limit. Matching still slows when the engine falls back from its DFA, so one <see cref="RegexBudget"/>
/// covers compiling and every match, of this pattern and of any other pattern it is shared with; a match
/// that overruns <see cref="MatchTimeout"/>, or a spent budget, abandons the pattern and every later match
/// is false.
/// </remarks>
public sealed class BoundedRegex
{
    /// <summary>
    /// The longest pattern compiled. A v1 times pattern joins up to 1000 brace expansions into one
    /// alternation, so this sits above the roughly ten thousand characters such a pattern can reach.
    /// </summary>
    public const int MaxLength = 16_384;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(1);

    private readonly Regex? _regex;
    private readonly RegexBudget _budget;
    private volatile bool _abandoned;

    private BoundedRegex(Regex? regex, RegexBudget budget)
    {
        _regex = regex;
        _budget = budget;
    }

    /// <summary><c>false</c> when the pattern did not compile, so every match is false.</summary>
    public bool IsCompiled => _regex is not null;

    /// <summary>
    /// <c>true</c> once a timeout or the spent budget has stopped matching, so a scan that read
    /// through this instance may have under-matched.
    /// </summary>
    public bool Abandoned => _abandoned;

    public static BoundedRegex Create(string pattern, RegexOptions options = RegexOptions.None) =>
        Create(pattern, options, new RegexBudget(DefaultBudget));

    public static BoundedRegex Create(string pattern, RegexOptions options, RegexBudget budget)
    {
        if (pattern.Length > MaxLength)
            return new BoundedRegex(null, budget);

        // Once the budget is spent nothing is matched, so nothing is compiled either.
        if (budget.IsSpent)
            return new BoundedRegex(null, budget) { _abandoned = true };

        var started = Stopwatch.GetTimestamp();
        try
        {
            return new BoundedRegex(
                new Regex(pattern, options | RegexOptions.NonBacktracking, MatchTimeout), budget);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new BoundedRegex(null, budget);
        }
        finally
        {
            budget.Spend(started);
        }
    }

    public bool IsMatch(string input)
    {
        if (_regex is null || _abandoned)
            return false;
        if (_budget.IsSpent)
        {
            _abandoned = true;
            return false;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            return _regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            _abandoned = true;
            return false;
        }
        finally
        {
            _budget.Spend(started);
            if (_budget.IsSpent)
                _abandoned = true;
        }
    }
}

/// <summary>The time every <see cref="BoundedRegex"/> made with it may use together.</summary>
public sealed class RegexBudget(TimeSpan total)
{
    /// <summary>
    /// The budget of one query, however many patterns it holds: twice what one pattern alone may use.
    /// </summary>
    public static RegexBudget OfQuery() => new(TimeSpan.FromSeconds(2));

    private readonly long _totalTicks = (long)(total.TotalSeconds * Stopwatch.Frequency);
    private long _spentTicks;

    public bool IsSpent => Interlocked.Read(ref _spentTicks) >= _totalTicks;

    /// <summary>Takes the time since <paramref name="started"/>, a <see cref="Stopwatch"/> timestamp.</summary>
    public void Spend(long started) => Interlocked.Add(ref _spentTicks, Stopwatch.GetTimestamp() - started);
}
