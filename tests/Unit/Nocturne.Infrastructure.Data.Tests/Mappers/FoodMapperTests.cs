using System.Text.Json;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

public class FoodMapperTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ToDomainModel_MalformedFoodsJson_YieldsNoFoods()
    {
        var entity = new FoodEntity
        {
            Id = Guid.CreateVersion7(),
            Name = "Quick pick",
            Foods = """[{"name":""",
        };

        var model = FoodMapper.ToDomainModel(entity);

        model.Foods.Should().BeNull(
            "one unparseable jsonb row must not fail the read of every record around it");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DataSource_RoundTripsThroughTheExternalSourceColumn()
    {
        var food = new Core.Models.Food { Name = "Oats", DataSource = "nightscout-connector" };

        var entity = FoodMapper.ToEntity(food);

        entity.ExternalSource.Should().Be("nightscout-connector");
        FoodMapper.ToDomainModel(entity).DataSource.Should().Be("nightscout-connector");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AFoodCreatedInNocturne_HasNoDataSource()
    {
        var entity = FoodMapper.ToEntity(new Core.Models.Food { Name = "Oats" });

        entity.ExternalSource.Should().BeNull();
        FoodMapper.ToDomainModel(entity).DataSource.Should().BeNull();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null, "nightscout-connector")]
    [InlineData("myfitnesspal-connector", null)]
    [InlineData("myfitnesspal-connector", "nightscout-connector")]
    [InlineData("myfitnesspal-connector", "")]
    public void UpdateEntity_KeepsTheSourceARowWasStoredUnder(string? stored, string? edited)
    {
        var existing = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats", ExternalSource = stored };

        FoodMapper.UpdateEntity(existing, new Core.Models.Food { Name = "Porridge oats", DataSource = edited });

        existing.ExternalSource.Should().Be(stored);
        existing.Name.Should().Be("Porridge oats");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ClientServerStampsAndIsValid_AreNotWrittenToTheRow()
    {
        var created = new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        var updated = created.AddHours(1);
        var inbound = new Core.Models.Food
        {
            Name = "Oats",
            Type = "food",
            Carbs = 30,
            SrvCreated = 1,
            SrvModified = 2,
            IsValid = false,
        };

        var inserted = FoodMapper.ToEntity(inbound);
        var existing = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats", SysCreatedAt = created, SysUpdatedAt = updated };
        FoodMapper.UpdateEntity(existing, inbound);

        inserted.DeletedAt.Should().BeNull();
        existing.DeletedAt.Should().BeNull();
        var served = FoodMapper.ToDomainModel(existing);
        served.SrvCreated.Should().Be(new DateTimeOffset(created).ToUnixTimeMilliseconds());
        served.SrvModified.Should().Be(new DateTimeOffset(updated).ToUnixTimeMilliseconds());
        served.IsValid.Should().BeNull();
    }

    private static Dictionary<string, JsonElement> Fields(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static string? ServedFields(FoodEntity entity) =>
        FoodMapper.ToDomainModel(entity).ExtensionData is { } fields ? JsonSerializer.Serialize(fields) : null;

    [Fact]
    [Trait("Category", "Unit")]
    public void AnUnknownFieldIsStoredAndServedAsSent()
    {
        var entity = FoodMapper.ToEntity(new Core.Models.Food
        {
            Name = "Oats",
            Date = 1_766_000_000_000,
            ExtensionData = Fields("""{"app":"AAPS","tags":["a",1.50,null],"none":null}"""),
        });

        ServedFields(entity).Should().Be("""{"app":"AAPS","tags":["a",1.50,null],"none":null}""");
        FoodMapper.ToDomainModel(entity).Date.Should().Be(1_766_000_000_000);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ACredentialAndAnIdentifierAreNotStored()
    {
        var entity = FoodMapper.ToEntity(new Core.Models.Food
        {
            Name = "Oats",
            ExtensionData = Fields("""{"secret":"s","token":"t","identifier":"i"}"""),
        });

        entity.AdditionalPropertiesJson.Should().BeNull();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null, """{"app":"AAPS"}""")]
    [InlineData("{}", null)]
    [InlineData("""{"note":1}""", """{"note":1}""")]
    public void AnUpdateReplacesTheUnknownFieldsOnlyWhenItStatesThem(string? sent, string? expected)
    {
        var entity = FoodMapper.ToEntity(new Core.Models.Food
        {
            Name = "Oats",
            Date = 1_766_000_000_000,
            ExtensionData = Fields("""{"app":"AAPS"}"""),
        });

        FoodMapper.UpdateEntity(entity, new Core.Models.Food { Name = "Oats", ExtensionData = sent is null ? null : Fields(sent) });

        ServedFields(entity).Should().Be(expected);
        FoodMapper.ToDomainModel(entity).Date.Should().Be(1_766_000_000_000);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AKeyAnotherWriterPutBesideTheUploadedFieldsIsNotServed()
    {
        var entity = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats", AdditionalPropertiesJson = """{"source_url":"x"}""" };

        ServedFields(entity).Should().BeNull();
    }
}
