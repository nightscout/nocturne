using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A profile table converts its key by the document rule and every other table by the record rule.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class ModelConventionsDocumentCaseTests : ProfileDocumentCaseFixture
{
    [Theory]
    [InlineData(typeof(TherapySettingsEntity), "ABCDEF12-3456-4789-8ABC-DEF012345678:Night-ABC", "abcdef12-3456-4789-8abc-def012345678:Night-ABC")]
    [InlineData(typeof(BGCheckEntity), "ABCDEF12-3456-4789-8ABC-DEF012345678:Night-ABC", "ABCDEF12-3456-4789-8ABC-DEF012345678:Night-ABC")]
    [InlineData(typeof(BGCheckEntity), "ABCDEF12-3456-4789-8ABC-DEF012345678", "abcdef12-3456-4789-8abc-def012345678")]
    public void AKeyIsConvertedByTheRuleOfItsTable(Type entity, string sent, string stored)
    {
        var builder = new ModelBuilder();
        builder.Entity(entity).HasKey(nameof(TherapySettingsEntity.Id));
        ModelConventions.ConfigureLegacyIdCase(builder);
        var converter = builder.Model.FindEntityType(entity)!.FindProperty(nameof(ILegacyIdentified.LegacyId))!.GetValueConverter()!;

        converter.ConvertFromProvider(sent).Should().Be(stored);
    }
}
