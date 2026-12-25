using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.NotificationActionHandlers;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Notifications;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// <see cref="NotificationsController"/> over the real <see cref="InAppNotificationService"/>
/// dispatcher, whose handlers declare the real handlers' scopes and record each run rather than
/// writing anything. <see cref="Service"/> sends every action to the real dispatcher; a test sets up
/// the reads it needs on it.
/// </summary>
internal sealed class NotificationActionHarness
{
    public const string MealMatchType = "meal_matching.suggested_match";

    public static readonly Guid Subject = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public Mock<IInAppNotificationRepository> Repository { get; } = new();

    public Mock<IAlertAcknowledgementService> Acknowledgements { get; } = new();

    public Mock<IInAppNotificationService> Service { get; } = new();

    public RecordingHandler MealMatch { get; }

    public RecordingHandler Alert { get; }

    public NotificationActionHarness()
    {
        MealMatch = new RecordingHandler(new MealMatchActionHandler(
            Mock.Of<IConnectorFoodEntryRepository>(),
            Mock.Of<IMealMatchLinker>(),
            NullLogger<MealMatchActionHandler>.Instance));
        Alert = new RecordingHandler(new AlertActionHandler(
            Acknowledgements.Object,
            Mock.Of<ITenantAccessor>(),
            NullLogger<AlertActionHandler>.Instance));

        var dispatcher = new InAppNotificationService(
            Repository.Object,
            Mock.Of<ISignalRBroadcastService>(),
            Mock.Of<INotificationTemplateRegistry>(),
            Mock.Of<INotificationBell>(),
            DeviceText.New(),
            new NotificationActionHandlerTable(Handlers),
            NullLogger<InAppNotificationService>.Instance);
        Service
            .Setup(s => s.ExecuteActionAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<AlertAcknowledgementAuthority>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, string actionId, string userId, AlertAcknowledgementAuthority caller, CancellationToken ct) =>
                dispatcher.ExecuteActionAsync(id, actionId, userId, caller, ct));
    }

    private INotificationActionHandler[] Handlers => [MealMatch, Alert];

    /// <summary>A notification of <paramref name="type"/> stored for <see cref="Subject"/>, or for <paramref name="owner"/>.</summary>
    public Guid Store(string type, string? owner = null, Guid? id = null, bool archives = true)
    {
        var entity = new InAppNotification
        {
            Id = id ?? Guid.CreateVersion7(),
            UserId = owner ?? Subject.ToString(),
            Type = type,
            Category = NotificationCategory.ActionRequired,
            Urgency = NotificationUrgency.Info,
            Title = type,
        };
        Repository
            .Setup(r => r.GetByIdAsync(entity.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entity);
        Repository
            .Setup(r => r.ArchiveAsync(entity.Id, It.IsAny<NotificationArchiveReason>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(archives ? entity : null);
        return entity.Id;
    }

    public NotificationsController Controller(IReadOnlySet<string> grantedScopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Subject };
        httpContext.Items["GrantedScopes"] = grantedScopes;

        return new NotificationsController(
            Service.Object,
            new NotificationActionAccess(new NotificationActionHandlerTable(Handlers), Acknowledgements.Object, Mock.Of<ITenantAccessor>()),
            Mock.Of<INotificationBell>(),
            Mock.Of<ILogger<NotificationsController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    /// <summary>The handler runs, across both handlers.</summary>
    public IEnumerable<(Guid Id, string ActionId)> Runs => MealMatch.Runs.Concat(Alert.Runs);

    /// <summary>The archives the dispatcher asked the repository for.</summary>
    public IEnumerable<(Guid Id, NotificationArchiveReason Reason)> Archives =>
        Repository.Invocations
            .Where(i => i.Method.Name == nameof(IInAppNotificationRepository.ArchiveAsync))
            .Select(i => (Assert.IsType<Guid>(i.Arguments[0]), Assert.IsType<NotificationArchiveReason>(i.Arguments[1])));

    /// <summary>
    /// Declares <c>declared</c>'s scopes, and records each run with the result a test sets in
    /// <see cref="Result"/> instead of running it.
    /// </summary>
    internal sealed class RecordingHandler(INotificationActionHandler declared) : INotificationActionHandler
    {
        public List<(Guid Id, string ActionId)> Runs { get; } = [];

        public NotificationActionResult Result { get; set; } = NotificationActionResult.Completed;

        public InAppNotificationType NotificationType => declared.NotificationType;

        public string? RequiredScope(string actionId) => declared.RequiredScope(actionId);

        public Task<NotificationActionResult> HandleAsync(
            Guid notificationId,
            string actionId,
            string userId,
            AlertAcknowledgementAuthority caller,
            string? sourceId,
            Dictionary<string, object>? metadata,
            CancellationToken cancellationToken = default)
        {
            Runs.Add((notificationId, actionId));
            return Task.FromResult(Result);
        }
    }
}
