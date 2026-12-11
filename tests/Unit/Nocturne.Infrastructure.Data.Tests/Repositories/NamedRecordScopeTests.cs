using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
public class NamedRecordScopeTests
{
    [Fact]
    public void ANestedScope_NamesTheOuterIdsBesideItsOwn_AndDisposingItRestoresTheOuterSet()
    {
        using (NamedRecordScope.Open(new HashSet<string>(["syn-outer"], StringComparer.Ordinal)))
        {
            using (NamedRecordScope.Open(new HashSet<string>(["syn-inner"], StringComparer.Ordinal)))
            {
                NamedRecordScope.Names("syn-outer").Should().BeTrue();
                NamedRecordScope.Names("syn-inner").Should().BeTrue();
            }

            NamedRecordScope.Names("syn-outer").Should().BeTrue();
            NamedRecordScope.Names("syn-inner").Should().BeFalse();
        }

        NamedRecordScope.Names("syn-outer").Should().BeFalse();
    }

    [Fact]
    public void ANestedScopeWithNoIds_StillNamesTheOuterIds()
    {
        using (NamedRecordScope.Open(new HashSet<string>(["syn-outer"], StringComparer.Ordinal)))
        using (NamedRecordScope.Open(new HashSet<string>(StringComparer.Ordinal)))
            NamedRecordScope.Names("syn-outer").Should().BeTrue();
    }
}
