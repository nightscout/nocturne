using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

/// <summary>
/// A settings document reads <c>isValid</c> from the row alone: <c>false</c> once deleted and absent
/// while live, whatever a client sent before the field was bound.
/// </summary>
[Trait("Category", "Unit")]
public class SettingsMapperTests
{
    [Fact]
    public void A_live_row_reads_without_isValid_and_a_deleted_one_reads_isValid_false()
    {
        var row = new SettingsEntity { Key = "aaps" };

        SettingsMapper.ToDomainModel(row).IsValid.Should().BeNull();

        row.DeletedAt = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        SettingsMapper.ToDomainModel(row).IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_stored_isValid_is_dropped_on_read()
    {
        var onlyIsValid = new SettingsEntity { Key = "a", AdditionalPropertiesJson = """{"isValid":false}""" };
        var withOthers = new SettingsEntity
        {
            Key = "b",
            AdditionalPropertiesJson = """{"isValid":false,"runningConfig":{"pump":"Dana-i"}}""",
        };

        var alone = SettingsMapper.ToDomainModel(onlyIsValid);
        alone.AdditionalProperties.Should().BeNull();
        alone.IsValid.Should().BeNull();

        SettingsMapper.ToDomainModel(withOthers).AdditionalProperties.Should().ContainSingle()
            .Which.Key.Should().Be("runningConfig");
    }
}
