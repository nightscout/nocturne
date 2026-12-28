using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A food a Nightscout pull re-publishes is announced inside the pull, so the write-back sink does not
/// post it back to its own Nightscout, while the food's stored owner stays the one it was created under.
/// </summary>
[Trait("Category", "Unit")]
public class FoodServiceWriteBackEchoTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FoodRepository _repository;
    private readonly FakeHttpHandler _upstream = new(_ => new HttpResponseMessage(HttpStatusCode.OK));
    private readonly FoodService _service;

    public FoodServiceWriteBackEchoTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor());
        _context = _db.CreateContext();
        _repository = new FoodRepository(_context.AsFactory(), NullLogger<FoodRepository>.Instance);

        var documents = new Mock<IDocumentProcessingService>();
        documents.Setup(d => d.SanitizeHtml(It.IsAny<string?>())).Returns((string? value) => value ?? string.Empty);
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader
            .Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightscoutConnectorConfiguration
            {
                Url = "https://nightscout.example.com",
                ApiSecret = "test-secret-12345",
                WriteBackEnabled = true,
                WriteBackBatchSize = 50,
            });
        var sink = new NightscoutFoodWriteBackSink(
            new HttpClient(_upstream),
            loader.Object,
            new NightscoutCircuitBreaker(new FakeTimeProvider()),
            Mock.Of<ITenantAccessor>(),
            Mock.Of<IWriteBackSentIds<Food>>(),
            NullLogger<NightscoutFoodWriteBackSink>.Instance);

        _service = new FoodService(
            _repository, documents.Object, sink, new AuditContext(), NullLogger<FoodService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AFoodCreatedInNocturne_IsPostedToNightscout()
    {
        await _service.CreateNativeFoodAsync(new Food { Name = "Oats", Carbs = 30 });

        _upstream.CallsTo("/api/v1/food").Should().Be(1);
    }

    [Fact]
    public async Task ARePulledFoodCreatedInNocturne_KeepsItsNullSourceAndIsNotPostedBack()
    {
        var created = await _service.CreateNativeFoodAsync(new Food { Name = "Oats", Carbs = 30 });

        await PullAsync(new Food { Id = created.Id, Name = "Oats", Carbs = 30, DataSource = DataSources.NightscoutConnector });

        _upstream.CallsTo("/api/v1/food").Should().Be(1);
        (await _repository.GetFoodByIdAsync(created.Id!))!.DataSource.Should().BeNull();
    }

    [Fact]
    public async Task AUserEditOfAFoodCreatedInNocturne_IsPostedAfterItWasRePulled()
    {
        var created = await _service.CreateNativeFoodAsync(new Food { Name = "Oats", Carbs = 30 });
        await PullAsync(new Food { Id = created.Id, Name = "Oats", Carbs = 30, DataSource = DataSources.NightscoutConnector });

        await _service.UpdateFoodAsync(created.Id!, new Food { Name = "Porridge oats", Carbs = 28 }, FoodWriteMode.Native);

        _upstream.CallsTo("/api/v1/food").Should().Be(2);
    }

    [Fact]
    public async Task AFoodTheNightscoutConnectorPulled_IsNotPostedBack()
    {
        await PullAsync(new Food { Name = "Pulled", Carbs = 10, DataSource = DataSources.NightscoutConnector });

        _upstream.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AUserEditOfAPulledFood_IsSentOnce_AndThePullOfItSendsNothing()
    {
        const string id = "65f0a1b2c3d4e5f601234567";
        await PullAsync(new Food { Id = id, Name = "Oats", Carbs = 30, DataSource = DataSources.NightscoutConnector });

        await _service.UpdateFoodAsync(id, new Food { Name = "Porridge oats", Carbs = 28 }, FoodWriteMode.Native);
        await PullAsync(new Food { Id = id, Name = "Porridge oats", Carbs = 28, DataSource = DataSources.NightscoutConnector });

        var sent = _upstream.Requests.Should().ContainSingle().Subject;
        sent.Method.Should().Be(HttpMethod.Put);
        sent.Body.Should().Contain(id).And.Contain("Porridge oats");
        (await _repository.GetFoodByIdAsync(id))!.DataSource.Should().Be(DataSources.NightscoutConnector);
    }

    private async Task PullAsync(Food food)
    {
        using var pull = NightscoutPull.Begin();
        await _service.CreateFoodAsync([food], FoodWriteMode.Native);
    }
}
