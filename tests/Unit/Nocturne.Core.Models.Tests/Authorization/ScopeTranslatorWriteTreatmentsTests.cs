using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

[Trait("Category", "Unit")]
public class ScopeTranslatorWriteTreatmentsTests
{
    [Theory]
    [InlineData(true, Scope.TreatmentsReadWrite)]
    [InlineData(true, Scope.FullAccess)]
    [InlineData(false, Scope.TreatmentsRead)]
    [InlineData(false, Scope.GlucoseReadWrite, Scope.DevicesReadWrite)]
    [InlineData(false)]
    public void Only_a_treatment_write_writes_treatments(bool writes, params string[] granted)
    {
        ScopeTranslator.GrantsWriteTreatments(Scope.Normalize(granted)).Should().Be(writes);
    }
}
