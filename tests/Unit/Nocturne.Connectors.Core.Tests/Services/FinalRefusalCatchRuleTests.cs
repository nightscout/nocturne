using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector catch that takes <see cref="HttpRequestException"/> also takes a final
/// <c>OutboundRefusedException</c>, its subtype, and would turn a request Nocturne did not send into
/// a generic failure, or send it again. Each such catch leaves it out with
/// <c>!ConnectorFaults.IsFinalRefusal(...)</c> in its filter, or follows a catch in the same
/// <c>try</c> that takes every final refusal: one of <c>OutboundRefusedException</c> with no filter or
/// with <c>when (ex.IsFinal)</c>.
/// </summary>
/// <remarks>
/// A source scan: the offence is the text of a catch clause, which reflection cannot see. It reads a
/// catch whose type is <see cref="HttpRequestException"/> or whose filter tests for it; a catch of
/// <see cref="Exception"/> that does not name it is not seen.
/// </remarks>
public partial class FinalRefusalCatchRuleTests
{
    private sealed record Allowed(string File, int Count, string Reason);

    private static readonly Allowed[] TakesTheRefusalOnPurpose =
    [
        new("AuthTokenProviderBase.cs", 1,
            "SendSignInRequestAsync rethrows it to the sign-in loop, whose final-refusal catch records it"),
        new("GoogleHealthSessionStore.cs", 1,
            "a revocation is best effort and answers that it failed; no run carries its message"),
        new("NightscoutWriteBackSink.cs", 1,
            "a write-back is not a run: the refusal is logged with its message and counts against the breaker"),
        new("NocturneRemoteConnectorService.cs", 1,
            "the catch is around ExecuteWithRetryAsync, which records a final refusal and does not rethrow it"),
    ];

    [GeneratedRegex(
        @"catch\s*\(\s*(?<type>[\w.]+)(?:\s+\w+)?\s*\)"
        + @"(?:\s*when\s*(?<filter>\((?>[^()]+|\((?<depth>)|\)(?<-depth>))*(?(depth)(?!))\)))?")]
    private static partial Regex CatchClause();

    [GeneratedRegex(@"\btry\s*\{")]
    private static partial Regex TryBlock();

    [GeneratedRegex(@"\bis\s+(?!not\b)[^&|;]*\bHttpRequestException\b")]
    private static partial Regex FilterTakesHttpRequestException();

    [GeneratedRegex(@"!\s*ConnectorFaults\.IsFinalRefusal\(")]
    private static partial Regex FilterLeavesOutAFinalRefusal();

    [GeneratedRegex(@"^\(\s*\w+\.IsFinal\s*\)$")]
    private static partial Regex FilterTakesEveryFinalRefusal();

    [Fact]
    public void NoConnectorCatchOfHttpRequestExceptionTakesAFinalRefusalOutsideTheAllowlist()
    {
        var found = RepositoryTree.ConnectorSources()
            .GroupBy(file => Path.GetFileName(file))
            .Select(group => (File: group.Key!, Count: group.Sum(file => Offences(File.ReadAllText(file)))))
            .Where(c => c.Count > 0)
            .ToDictionary(c => c.File, c => c.Count);

        found.Where(f => TakesTheRefusalOnPurpose.All(a => a.File != f.Key))
            .Select(f => $"{f.Key}: {f.Value}")
            .Should().BeEmpty(
                "a catch that takes HttpRequestException leaves out a final refusal with " +
                "ConnectorFaults.IsFinalRefusal, or follows a catch of OutboundRefusedException");

        foreach (var allowed in TakesTheRefusalOnPurpose)
        {
            found.GetValueOrDefault(allowed.File).Should().Be(allowed.Count,
                $"the allowlist entry for {allowed.File} ({allowed.Reason}) names its count");
        }
    }

    [Fact]
    public void TheScanSeesEachCatchThatTakesTheRefusal()
    {
        const string source = """
            class C
            {
                async Task Plain()
                {
                    try { }
                    catch (HttpRequestException ex)
                    {
                    }
                }

                async Task ByFilter(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is JsonException or HttpRequestException
                                               or TaskCanceledException)
                    {
                    }
                }

                async Task AfterARefusalCatchOfAnotherTry()
                {
                    try { }
                    catch (OutboundRefusedException ex) when (ex.IsFinal)
                    {
                    }

                    try { }
                    catch (HttpRequestException)
                    {
                    }
                }

                async Task LeftOut(CancellationToken ct)
                {
                    try { }
                    catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex))
                    {
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TimeoutException
                                               && !ConnectorFaults.IsFinalRefusal(ex))
                    {
                    }
                }

                async Task AfterARefusalCatchOfTheSameTry()
                {
                    try { }
                    catch (OutboundRefusedException ex) when (ex.IsFinal)
                    {
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                    {
                    }
                    catch (HttpRequestException ex)
                    {
                    }
                }

                async Task AfterARefusalCatchThatLetsAFinalOneThrough()
                {
                    try { }
                    catch (OutboundRefusedException ex) when (!ex.IsFinal)
                    {
                    }
                    catch (HttpRequestException)
                    {
                    }
                }

                async Task NamingTheFilterWithoutLeavingTheRefusalOut()
                {
                    try { }
                    catch (Exception ex) when (ex is HttpRequestException || ConnectorFaults.IsFinalRefusal(ex))
                    {
                    }
                }

                async Task OtherCatches(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is not HttpRequestException)
                    {
                    }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                    }
                }
            }
            """;

        Offences(source).Should().Be(5);
    }

    private static int Offences(string source)
    {
        var offences = 0;
        var refusalCaught = false;
        var previousEnd = 0;

        foreach (Match clause in CatchClause().Matches(source))
        {
            if (TryBlock().IsMatch(source[previousEnd..clause.Index]))
                refusalCaught = false;
            previousEnd = clause.Index + clause.Length;

            var type = clause.Groups["type"].Value;
            var filter = clause.Groups["filter"].Value;

            if (type.EndsWith("OutboundRefusedException", StringComparison.Ordinal))
            {
                refusalCaught |= filter.Length == 0 || FilterTakesEveryFinalRefusal().IsMatch(filter);
                continue;
            }

            var takes = type.EndsWith("HttpRequestException", StringComparison.Ordinal)
                        || FilterTakesHttpRequestException().IsMatch(filter);

            if (takes && !refusalCaught && !FilterLeavesOutAFinalRefusal().IsMatch(filter))
                offences++;
        }

        return offences;
    }
}
