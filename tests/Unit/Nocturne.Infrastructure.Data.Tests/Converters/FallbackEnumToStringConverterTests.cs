using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Converters;

namespace Nocturne.Infrastructure.Data.Tests.Converters;

public class FallbackEnumToStringConverterTests
{
    private static readonly FallbackEnumToStringConverter<ConnectorSyncReason> Converter =
        new(ConnectorSyncReason.Failed);

    private static ConnectorSyncReason FromProvider(string value) =>
        Converter.ConvertFromProviderExpression.Compile()(value);

    private static string ToProvider(ConnectorSyncReason value) =>
        Converter.ConvertToProviderExpression.Compile()(value);

    [Theory]
    [InlineData(ConnectorSyncReason.Failed, "Failed")]
    [InlineData(ConnectorSyncReason.SignInFailed, "SignInFailed")]
    [InlineData(ConnectorSyncReason.GoogleHealthRateLimited, "GoogleHealthRateLimited")]
    public void ToProvider_WritesTheMemberName(ConnectorSyncReason value, string expected)
    {
        ToProvider(value).Should().Be(expected);
    }

    [Theory]
    [InlineData("Failed", ConnectorSyncReason.Failed)]
    [InlineData("SignInFailed", ConnectorSyncReason.SignInFailed)]
    [InlineData("signinfailed", ConnectorSyncReason.SignInFailed)]
    [InlineData("GOOGLEHEALTHRATELIMITED", ConnectorSyncReason.GoogleHealthRateLimited)]
    public void FromProvider_ResolvesAKnownName(string dbValue, ConnectorSyncReason expected)
    {
        FromProvider(dbValue).Should().Be(expected);
    }

    [Theory]
    [InlineData("SignInAccountLocked")]
    [InlineData("")]
    [InlineData("99")]
    public void FromProvider_ReadsAnUnknownNameAsTheFallback(string dbValue)
    {
        FromProvider(dbValue).Should().Be(ConnectorSyncReason.Failed);
    }

    [Fact]
    public void FromProvider_ResolvesADefinedNumericString()
    {
        FromProvider("0").Should().Be(ConnectorSyncReason.Failed);
        FromProvider(((int)ConnectorSyncReason.SignInFailed).ToString()).Should().Be(ConnectorSyncReason.SignInFailed);
    }
}
