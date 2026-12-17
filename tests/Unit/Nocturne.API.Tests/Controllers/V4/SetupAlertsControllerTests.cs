using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

public class SetupAlertsControllerTests
{
    [Theory]
    [InlineData(nameof(SetupAlertsController.GetAlertSetup))]
    [InlineData(nameof(SetupAlertsController.SaveAlertSetup))]
    [InlineData(nameof(SetupAlertsController.SendSetupTestAlert))]
    [InlineData(nameof(SetupAlertsController.GetSetupTestAlert))]
    [InlineData(nameof(SetupAlertsController.ConfirmSetupTestAlertReceived))]
    [InlineData(nameof(SetupAlertsController.SetUrgentLowRecipient))]
    public void EveryEndpoint_RefusesAMemberWhoIsNotAnOwner(string action)
    {
        var refusal = ActionGate.Evaluate(
                typeof(SetupAlertsController),
                action,
                new HashSet<string> { Scope.AlertsReadWrite, Scope.TenantSettings },
                new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() })
            .Should().BeOfType<ScopeForbiddenResult>().Subject;

        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refusal.Scopes.Should().Contain(Scope.FullAccess);
    }

    [Fact]
    public async Task ARefusalTheServiceMeans_LeavesItsTextToTheSetupFilter()
    {
        var send = () => Controller(Service()).SendSetupTestAlert(CancellationToken.None);

        await send.Should().ThrowAsync<SetupConflictException>().WithMessage("No starter alert is switched on.");
    }

    [Fact]
    public async Task SecretEncryptionNotConfigured_IsTheCoded400ThatCarriesNoExceptionText()
    {
        var result = await Controller(Service(new SecretEncryptionNotConfiguredException())).SendSetupTestAlert(CancellationToken.None);

        var problem = result.Result.ShouldBeProblem(
            StatusCodes.Status400BadRequest,
            V4Problems.SecretEncryptionNotConfiguredCode,
            "Secrets cannot be saved until secret encryption is configured.");
        problem.Title.Should().Be("Bad Request");
    }

    [Fact]
    public async Task AnyOtherInvalidOperation_IsNotAnsweredAsAConflict()
    {
        var send = () => Controller(Service(new InvalidOperationException("sequence contains no elements")))
            .SendSetupTestAlert(CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("sequence contains no elements");
    }

    /// <summary>A service with no starter rules, where opening a context throws <paramref name="failure"/> when one is given.</summary>
    private static AlertSetupService Service(Exception? failure = null)
    {
        var contexts = new Mock<INocturneDbContextFactory>();
        var opening = contexts.Setup(c => c.CreateAsync(It.IsAny<CancellationToken>()));
        if (failure is null)
            opening.Returns(() => ValueTask.FromResult(new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)));
        else
            opening.ThrowsAsync(failure);
        var rules = new Mock<IAlertRuleRepository>();
        rules.Setup(r => r.GetStarterRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StarterAlertKind, AlertRuleRecord>());

        return new AlertSetupService(
            contexts.Object, Mock.Of<ITenantRepository>(), Mock.Of<ITenantGlucoseUnits>(), Mock.Of<ITenantMembershipRepository>(),
            Mock.Of<ISubjectRepository>(), rules.Object, Mock.Of<IRuleScopeClassifier>(), Mock.Of<ISecretEncryptionService>(),
            Mock.Of<IAlertDeliveryService>(), null!, null!, TimeProvider.System, TestRelayGate.Off);
    }

    private static SetupAlertsController Controller(AlertSetupService service) => new(service)
    {
        ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Items = { ["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.CreateVersion7() } },
            },
        },
    };
}
