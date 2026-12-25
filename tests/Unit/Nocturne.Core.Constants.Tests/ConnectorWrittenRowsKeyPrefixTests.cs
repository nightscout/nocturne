using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Constants.Tests;

/// <summary>
/// A row keyed under a connector's declared prefix, the Nocturne Remote mirror's state spans included, is a
/// connector's row to the predicate the data passes select those rows by.
/// </summary>
public class ConnectorWrittenRowsKeyPrefixTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("carelink")]
    [InlineData("dexcom")]
    [InlineData("eversense")]
    [InlineData("libre")]
    [InlineData("glooko")]
    [InlineData("glookoxt")]
    [InlineData("mylife")]
    [InlineData("nocturneremote")]
    [InlineData("tandem")]
    [InlineData("tidepool")]
    [InlineData("twiist")]
    public void The_key_predicate_names_each_declared_prefix_whole(string prefix)
    {
        var predicate = ConnectorWrittenRows.SqlKeyPrefixPredicate("original_id");

        (predicate.Contains($"|{prefix}|") || predicate.Contains($"|{prefix})")).Should().BeTrue(predicate);
    }
}
