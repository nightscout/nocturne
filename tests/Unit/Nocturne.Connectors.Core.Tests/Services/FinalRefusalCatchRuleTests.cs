using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector catch that takes <see cref="HttpRequestException"/> also takes a final
/// <c>OutboundRefusedException</c>, its subtype, and would turn a request Nocturne did not send into
/// a generic failure, or send it again. So do the two catches of <see cref="Exception"/> a connector
/// writes: one filtered by <c>ConnectorFaults.IsSourceFailure</c> and one by
/// <c>CallerCancellation.IsNot</c>. Each such catch leaves a final refusal out with
/// <c>!ConnectorFaults.IsFinalRefusal(...)</c> in its filter, follows a catch in the same
/// <c>try</c> that takes every final refusal (one of <c>OutboundRefusedException</c> with no filter or
/// with <c>when (ex.IsFinal)</c>), or records it in its body: <c>TrackIfRefused</c>,
/// <c>TrackRefusedRequest</c>, <c>RecordSyncError</c>, <c>RecordStepSyncError</c> or <c>RecordTypeSyncError</c>.
/// </summary>
/// <remarks>
/// A source scan: the offence is the text of a catch clause, which reflection cannot see. It reads a
/// catch whose type is <see cref="HttpRequestException"/>, whose filter tests for it, or whose filter
/// names <c>IsSourceFailure</c> or <c>CallerCancellation.IsNot</c>. It does not see a catch of
/// <see cref="Exception"/> with no filter or another one, which is where a refusal can also go
/// unrecorded. It cannot tell whether a request can reach a catch, so a catch no refusal can reach is
/// listed with its reason, and it cannot tell that a body records the refusal on every path, only that
/// it names a recorder.
/// </remarks>
[Trait("Category", "Guard")]
public partial class FinalRefusalCatchRuleTests
{
    private sealed record Allowed(string File, int Count, string Reason);

    private static readonly Allowed[] TakesTheRefusalOnPurpose =
    [
        new("AuthTokenProviderBase.cs", 2,
            "SendSignInRequestAsync rethrows it to the sign-in loop, whose final-refusal catch records it; "
            + "GetValidTokenAsync rethrows it in the mode that leaves the refusal to its caller"),
        new("CareLinkConnectorService.cs", 2,
            "the catches around the tenant time zone read and the timeline seed send no vendor request"),
        new("GlookoConnectorService.cs", 14,
            "every vendor request is sent by FetchFromGlookoEndpoint, which records a final refusal before it "
            + "throws; the rest of these catches send no vendor request"),
        new("GlookoXtLoginClient.cs", 1,
            "a step of the sign-in is not a run: the refusal is logged, and the person reads that there was no answer"),
        new("GoogleHealthSessionStore.cs", 1,
            "a revocation is best effort and answers that it failed; no run carries its message"),
        new("NightscoutConnectorService.cs", 4,
            "two hold only lookups sent through ExecuteWithRetryAsync, which records a final refusal and returns null; "
            + "CrawlHoldingBackAsync publishes what the crawl held back to the store and rethrows the exception as it came, "
            + "and logs a failure of that publish in place of letting it replace the crawl's"),
        new("NightscoutConnectorService.AapsSettings.cs", 1,
            "the settings are no part of the import, so a refusal of them is logged and fails no run"),
        new("NightscoutConnectorService.ManyMoved.cs", 1,
            "the try holds only finds sent through ExecuteWithRetryAsync, which records a final refusal and returns null"),
        new("NightscoutConnectorService.HeldRecords.cs", 2,
            "each try holds only reads sent through ExecuteWithRetryAsync, which records a final refusal and returns null"),
        new("NightscoutConnectorService.OpenSpans.cs", 3,
            "each try holds only reads sent through ExecuteWithRetryAsync, which records a final refusal and returns null"),
        new("NightscoutConnectorService.ClosedSpans.cs", 1,
            "the try holds only reads sent through ExecuteWithRetryAsync, which records a final refusal and returns null"),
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

    [GeneratedRegex(@"ConnectorFaults\.IsSourceFailure\(|CallerCancellation\.IsNot\(")]
    private static partial Regex FilterTakesEveryFailure();

    [GeneratedRegex(@"\b(?:TrackIfRefused|TrackRefusedRequest|RecordSyncError|RecordStepSyncError|RecordTypeSyncError)\(")]
    private static partial Regex BodyRecordsTheRefusal();

    [GeneratedRegex(@"\bis\s+(?!not\b)[^&|;]*\bHttpRequestException\b")]
    private static partial Regex FilterTakesHttpRequestException();

    [GeneratedRegex(@"!\s*ConnectorFaults\.IsFinalRefusal\(")]
    private static partial Regex FilterLeavesOutAFinalRefusal();

    [GeneratedRegex(@"^\(\s*\w+\.IsFinal\s*\)$")]
    private static partial Regex FilterTakesEveryFinalRefusal();

    [Fact]
    public void NoConnectorCatchTakesAFinalRefusalWithoutRecordingItOutsideTheAllowlist()
    {
        var found = RepositoryTree.ConnectorSources()
            .GroupBy(file => Path.GetFileName(file))
            .Select(group => (File: group.Key!, Count: group.Sum(file => Offences(File.ReadAllText(file)))))
            .Where(c => c.Count > 0)
            .ToDictionary(c => c.File, c => c.Count);

        found.Where(f => TakesTheRefusalOnPurpose.All(a => a.File != f.Key))
            .Select(f => $"{f.Key}: {f.Value}")
            .Should().BeEmpty(
                "a catch of HttpRequestException, of IsSourceFailure or of CallerCancellation.IsNot leaves out a final " +
                "refusal with ConnectorFaults.IsFinalRefusal, follows a catch of OutboundRefusedException, or records it");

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
                }

                async Task SourceFailureThatSwallowsIt(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is GlookoDataForbiddenException || ConnectorFaults.IsSourceFailure(ex, ct))
                    {
                        _logger.LogError(ex, "failed");
                    }
                }

                async Task CancellationFilterThatSwallowsIt(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                        result.Errors.Add(ex.Message);
                    }
                }

                async Task FailuresThatDoNotSwallowIt(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct))
                    {
                        if (x)
                        {
                            _logger.LogError(ex, "failed {Name}", name);
                        }
                        TrackIfRefused(ex, "A lookup");
                    }

                    try { }
                    catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                    {
                    }

                    try { }
                    catch (OutboundRefusedException ex) when (ex.IsFinal)
                    {
                    }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                    }

                    try { }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                        RecordSyncError(result, ex);
                    }

                    try { }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                        RecordTypeSyncError(result, "Glucose", ex);
                    }
                }

                async Task RecorderOutsideTheCatch(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                    }

                    RecordSyncError(result, null);
                }
            }
            """;

        Offences(source).Should().Be(8);
    }

    private static string BodyAfter(string source, int clauseEnd)
    {
        var open = source.IndexOf('{', clauseEnd);
        if (open < 0)
            return string.Empty;

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{')
                depth++;
            else if (source[i] == '}' && --depth == 0)
                return source[open..(i + 1)];
        }

        return source[open..];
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
                        || FilterTakesHttpRequestException().IsMatch(filter)
                        || FilterTakesEveryFailure().IsMatch(filter);

            if (takes
                && !refusalCaught
                && !FilterLeavesOutAFinalRefusal().IsMatch(filter)
                && !BodyRecordsTheRefusal().IsMatch(BodyAfter(source, previousEnd)))
                offences++;
        }

        return offences;
    }
}
