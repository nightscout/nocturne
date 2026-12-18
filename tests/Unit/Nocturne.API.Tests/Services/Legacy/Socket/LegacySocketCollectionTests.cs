using System.Text.Json.Nodes;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>What a classic socket update does beyond naming fields: settle the time only when it names one.</summary>
[Trait("Category", "Unit")]
public class LegacySocketCollectionTests
{
    public sealed class Document
    {
        public string? Id { get; set; }

        public string? Note { get; set; }
    }

    private sealed class Spy : LegacySocketCollection<Document>
    {
        public int Retimed { get; private set; }

        public List<(IReadOnlyCollection<string> Named, bool Retimed)> Prepared { get; } = [];

        public override string Name => "spy";

        protected override Task<IReadOnlyList<Document>> GetAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Document>>([new Document { Id = id }]);

        protected override Task<IReadOnlyList<Document>> CreateAsync(Document record, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Document>>([record]);

        protected override Task<bool> UpdateAsync(string id, Document record, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        protected override Task DeleteAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;

        protected override void SetId(Document record, string id) => record.Id = id;

        protected override void Retime(Document record) => Retimed++;

        protected override void PrepareChange(Document record, IReadOnlyCollection<string> named, bool retimed) =>
            Prepared.Add((named, retimed));
    }

    [Theory]
    [InlineData("created_at")]
    [InlineData("mills")]
    [InlineData("date")]
    [InlineData("dateString")]
    [InlineData("utcOffset")]
    [InlineData("eventTime")]
    [InlineData("timestamp")]
    public async Task An_update_that_names_a_time_field_settles_the_time_whether_it_sets_or_removes_it(string field)
    {
        var set = new Spy();
        await set.ChangeAsync("a", JsonNode.Parse($$"""{"note":"x","{{field}}":1}""")!.AsObject(), [], CancellationToken.None);
        var removed = new Spy();
        await removed.ChangeAsync("a", new JsonObject(), [field], CancellationToken.None);

        (set.Retimed, set.Prepared.Single().Retimed, removed.Retimed, removed.Prepared.Single().Retimed)
            .Should().Be((1, true, 1, true));
    }

    [Fact]
    public async Task An_update_that_names_no_time_field_leaves_the_time_alone()
    {
        var spy = new Spy();

        await spy.ChangeAsync("a", JsonNode.Parse("""{"note":"x"}""")!.AsObject(), ["other"], CancellationToken.None);

        (spy.Retimed, spy.Prepared.Single().Retimed).Should().Be((0, false));
        spy.Prepared.Single().Named.Should().Equal("note");
    }
}
