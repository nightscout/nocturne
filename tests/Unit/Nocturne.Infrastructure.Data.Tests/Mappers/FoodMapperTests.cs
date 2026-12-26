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

    private static Core.Models.Food Document(string json)
    {
        var food = JsonSerializer.Deserialize<Core.Models.Food>(json)!;
        food.AsWholeDocument();
        return food;
    }

    private static Core.Models.Food Edit(string json) => JsonSerializer.Deserialize<Core.Models.Food>(json)!;

    /// <summary>The amounts <paramref name="entity"/> states, those of the foods in a quickpick after its own.</summary>
    private static string Stated(FoodEntity entity)
    {
        var food = FoodMapper.ToDomainModel(entity);
        return string.Join(' ', [
            .. Core.Models.Food.Amounts.Where(a => a.Get(food) is not null).Select(a => $"{a.Name}={a.Get(food)}"),
            .. (food.Foods ?? []).SelectMany(item => Core.Models.QuickPickFood.Amounts
                .Where(a => a.Get(item) is not null).Select(a => $"{item.Name}.{a.Name}={a.Get(item)}")),
        ]);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("""{"name":"Water","carbs":0,"fat":0,"protein":0,"energy":0,"portion":0}""", "portion=0 carbs=0 fat=0 protein=0 energy=0")]
    [InlineData("""{"name":"Water","carbs":"0","portion":100}""", "portion=100 carbs=0")]
    [InlineData("""{"name":"Water"}""", "")]
    [InlineData("""{"name":"Pick","type":"quickpick","foods":[{"name":"A","carbs":0},{"name":"B","portion":0,"carbs":5}]}""", "A.carbs=0 B.portion=0 B.carbs=5")]
    public void AWholeDocumentStatesTheZerosItWasSentAndNoOther(string sent, string stated)
    {
        var inserted = FoodMapper.ToEntity(Document(sent));
        var updated = FoodMapper.ToEntity(Document("""{"name":"Before","fat":0,"energy":3}"""));
        FoodMapper.UpdateEntity(updated, Document(sent));

        Stated(inserted).Should().Be(stated);
        Stated(updated).Should().Be(stated);
    }

    /// <summary>A row stored before the zeros were told apart holds 0 for both.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public void ARowThatDoesNotSayWhichZerosWereSentStatesNone()
    {
        var entity = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats", Carbs = 60, Foods = """[{"name":"A","portion":0,"carbs":0}]""" };

        Stated(entity).Should().Be("carbs=60");
    }

    /// <summary>The web editor sends 0 for an amount it was served as 0 because nobody knows it.</summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("""{"name":"Oats","carbs":60,"fat":0,"protein":0}""", "carbs=60 fat=0")]
    [InlineData("""{"name":"Oats","carbs":0,"fat":0,"protein":0}""", "carbs=0 fat=0")]
    [InlineData("""{"name":"Oats","carbs":60,"fat":2,"protein":0}""", "carbs=60 fat=2")]
    public void AnEditInNocturneStatesAZeroOnlyForAnAmountThatWasStated(string edit, string stated)
    {
        var entity = FoodMapper.ToEntity(Document("""{"name":"Oats","carbs":60,"fat":0}"""));

        FoodMapper.UpdateEntity(entity, Edit(edit));

        Stated(entity).Should().Be(stated);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("""[{"name":"A","carbs":0,"portion":0}]""", "A.carbs=0")]
    [InlineData("""[{"name":"B","carbs":0,"portion":0}]""", "")]
    [InlineData("""[{"name":"B","carbs":0},{"name":"A","carbs":0},{"name":"A","carbs":0}]""", "A.carbs=0")]
    public void AnEditOfAQuickpickKeepsTheZerosOfTheFoodsThatStay(string foods, string stated)
    {
        var entity = FoodMapper.ToEntity(Document("""{"name":"Pick","type":"quickpick","foods":[{"name":"A ","carbs":0}]}"""));

        FoodMapper.UpdateEntity(entity, Edit($$"""{"name":"Pick","type":"quickpick","foods":{{foods}}}"""));

        Stated(entity).Should().Be(stated);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AFoodCreatedInNocturneStatesNoZero()
    {
        Stated(FoodMapper.ToEntity(Edit("""{"name":"Oats","carbs":60,"fat":0}"""))).Should().Be("carbs=60");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TheZerosAreKeptBesideTheOtherAdditionalProperties()
    {
        var entity = new FoodEntity { Id = Guid.CreateVersion7(), Name = "Oats", AdditionalPropertiesJson = """{"source_url":"x"}""" };

        FoodMapper.UpdateEntity(entity, Document("""{"name":"Oats","fat":0,"app":"AAPS"}"""));
        Stated(entity).Should().Be("fat=0");
        ServedFields(entity).Should().Be("""{"app":"AAPS"}""");

        FoodMapper.UpdateEntity(entity, Document("""{"name":"Oats"}"""));
        entity.AdditionalPropertiesJson.Should().Be("""{"source_url":"x"}""");
    }
}
