using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Migration;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;

namespace Nocturne.API.Services.SetupHub;

/// <summary>
/// The setup hub's Alerts item: four starter alert rules sent to one place, and a test alert whose
/// arrival the owner confirms. The rules are ordinary alert rules, evaluated and edited like any
/// other; their <see cref="StarterAlertKind"/> only lets this find them again.
/// </summary>
/// <remarks>
/// "This device" is an <c>in_app</c> channel addressed to the caller: it is the one channel routed
/// to a person, and an open, signed-in Nocturne page raises it as a system notification. It shows
/// nothing while Nocturne is closed, so a caregiver needs a channel that delivers without it, and a
/// patient who keeps only this device confirms they understand that
/// (<see cref="ConfirmReceivedAsync"/>). A test confirmed received is what makes the item done
/// (<see cref="AlertDeliveryCheck"/>).
/// </remarks>
public class AlertSetupService(
    INocturneDbContextFactory contexts,
    ITenantRepository tenants,
    ITenantGlucoseUnits tenantUnits,
    ITenantMembershipRepository members,
    ISubjectRepository subjects,
    IAlertRuleRepository rules,
    IRuleScopeClassifier scopeClassifier,
    ISecretEncryptionService encryption,
    IAlertDeliveryService delivery,
    AlertRuleRearm rearm,
    AlertRuleRetirement retirement,
    TimeProvider time,
    IRelayChannelGate relay,
    AlertDeliveryCheck check)
{
    private const decimal MinThresholdMgdl = 40;
    private const decimal MaxThresholdMgdl = 400;

    /// <summary>What can be chosen instead of this device.</summary>
    private static readonly IReadOnlyList<ChannelType> ChannelTypesOffered = ChannelDestinations.Offered
        .Where(AlertDeliveryCheck.DeliversWhileClosed)
        .ToList();

    private readonly AlertRuleChannelWriter _channels = new(encryption);

    /// <summary>
    /// The item as it stands. Each channel carries the state the rule editor shows and names the people
    /// behind it, so only a caller who may edit alert rules may be given the answer.
    /// </summary>
    public async Task<AlertSetupStatus> GetAsync(Guid callerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var routing = await RoutingAsync(db, ct);
        var units = await UnitsAsync(callerId, ct);
        var starters = await rules.GetStarterRulesAsync(ct);

        var primary = starters.OrderBy(s => s.Key)
            .Select(s => PrimaryChannels(s.Value, callerId).ToList())
            .FirstOrDefault(channels => channels.Count > 0) ?? [];

        var startingPoints = StartingPoints(starters.Count == 0 ? await MigratedAlarmSettingsAsync(db, ct) : null);
        var starterRules = Enum.GetValues<StarterAlertKind>().Select(kind =>
        {
            var rule = starters.GetValueOrDefault(kind);
            var start = startingPoints[kind];
            var mgdl = rule is null ? start.Mgdl : StoredMgdl(kind, rule);
            var threshold = StarterAlertRules.Of(kind).Operator is not null;
            return new StarterAlertRule(
                kind, rule?.Rule.Id, rule?.IsEnabled ?? (starters.Count == 0 && start.IsEnabled),
                threshold && mgdl is { } shown ? Display(shown, units) : null,
                SetInRuleEditor: threshold && mgdl is null,
                HasOwnChannels: rule is { Channels.Count: > 0 } && !SameChannels(PrimaryChannels(rule, callerId), primary),
                OnlyToMembers: rule is { Channels.Count: > 0 } && !PrimaryChannels(rule, callerId).Any(),
                HasNoChannel: rule is { Channels.Count: 0 });
        }).ToList();
        var thresholdsFrom = startingPoints.Values.Any(p => p.FromNightscout)
            ? AlertThresholdSource.Nightscout
            : AlertThresholdSource.Defaults;

        var toThisDevice = starters.Count == 0
            ? routing != AlertRouting.ToYouAsCaregiver
            : primary is [{ ChannelType: ChannelType.InApp } only] && only.Destination == callerId.ToString();

        var channels = toThisDevice
            ? []
            : await DescribedAsync(primary, starters.Values, db.TenantId, ct);

        var people = routing == AlertRouting.ToYou
            ? await MembersAsync(db, callerId, starters.GetValueOrDefault(StarterAlertKind.UrgentLow), ct)
            : [];

        var problem = await check.ProblemAsync(wasDone: false, ct);
        return new AlertSetupStatus(
            routing, units, starters.Count > 0, starterRules, thresholdsFrom, toThisDevice,
            channels.Select(c => c.Response).ToList(),
            ChannelTypesOffered,
            channels.Any(c => c.Verdict.IsActive && AlertDeliveryCheck.DeliversWhileClosed(c.Channel.ChannelType)),
            routing == AlertRouting.ToYouAsCaregiver,
            problem is null,
            problem,
            people,
            starterRules.Where(r => r.IsEnabled).Select(r => RelayRequirementOf(r.Kind, starters.GetValueOrDefault(r.Kind))).DefaultIfEmpty().Max());
    }

    /// <summary>
    /// The channels the item shows, each with its state (<see cref="AlertChannelStates"/>).
    /// </summary>
    /// <remarks>
    /// Each rule holds its own copy of a channel, and only a copy whose destination was typed in can
    /// differ, by when it stops: keeping one on a rule's own page leaves the others stopped. The copy
    /// that does not deliver, or stops first, speaks for all, so the item never shows a channel as
    /// working while one of the rules sends nothing there. A rule that is off counts too: it sends
    /// nothing there once it is on again, and <see cref="KeepChannelAsync"/> repairs its copy with the
    /// others.
    /// </remarks>
    private async Task<IReadOnlyList<JudgedChannel>> DescribedAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> shown,
        IEnumerable<AlertRuleRecord> starters,
        Guid tenantId,
        CancellationToken ct)
    {
        var copies = starters.SelectMany(r => r.Channels).ToLookup(c => ChannelDestinations.Key(c.ChannelType, c.Destination));
        IEnumerable<AlertRuleChannelSnapshot> CopiesOf(AlertRuleChannelSnapshot channel) =>
            copies[ChannelDestinations.Key(channel.ChannelType, channel.Destination)]
                .Where(c => c.AlertRuleId != channel.AlertRuleId)
                .Prepend(channel);

        var now = time.GetUtcNow().UtcDateTime;
        var states = await AlertChannelStates.LoadAsync(
            shown.SelectMany(CopiesOf), tenantId, now, members, contexts, relay, ct);
        var judged = shown.Select(channel =>
        {
            var (copy, verdict) = CopiesOf(channel)
                .Select(c => (Copy: c, Verdict: states.Of(c)))
                .OrderBy(c => c.Verdict.IsActive)
                .ThenBy(c => c.Copy.StopsAt ?? DateTime.MaxValue)
                .First();
            var response = AlertRuleResponses.Channel(channel);
            response.State = verdict.State;
            return new JudgedChannel(copy, response, verdict);
        }).ToList();
        await AlertChannelDescriptions.DescribeAsync(judged, tenantId, now, members, subjects, ct);
        return judged;
    }

    /// <summary>
    /// Keeps a stopped channel on every starter rule where it has stopped: <paramref name="caller"/> becomes
    /// the member who added it, so it stops when their access ends, or never when it has no end.
    /// A copy that has not stopped keeps the member who added it. A channel that no longer stops
    /// anywhere is left as it is.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No starter rule has a channel with this id.</exception>
    /// <exception cref="InputRefusedException">The channel goes to a member, so there is nothing to keep.</exception>
    /// <exception cref="ConflictRefusedException">The onboarder is a helper.</exception>
    public async Task<AlertSetupStatus> KeepChannelAsync(CredentialMaker caller, Guid channelId, CancellationToken ct)
    {
        await using (var unit = await DbUnitOfWork.OpenAsync(contexts, ct))
            await unit.CommitAsync(token => RestampStoppedAsync(unit, caller, channelId, token), ct);

        return await GetAsync(caller.SubjectId, ct);
    }

    private async Task RestampStoppedAsync(DbUnitOfWork unit, CredentialMaker caller, Guid channelId, CancellationToken ct)
    {
        var db = unit.Context;
        var saver = await MemberCreations.LockMakerAsync(unit, caller, ct);
        if (await RoutingAsync(db, ct) == AlertRouting.LeftForRecipient)
            throw new ConflictRefusedException("The person this is handed over to chooses where alerts go.");

        var writer = new AlertRuleRepository(unit, time);
        await writer.LockRelationsAsync(ct);
        var stored = (await writer.GetStarterRulesAsync(ct)).Values.SelectMany(r => r.Channels).ToList();
        var named = stored.FirstOrDefault(c => c.Id == channelId) ?? throw new KeyNotFoundException();
        var key = ChannelDestinations.Key(named.ChannelType, named.Destination);
        var copies = stored.Where(c => ChannelDestinations.Key(c.ChannelType, c.Destination) == key).ToList();

        var states = await AlertChannelStates.LoadAsync(
            copies, db.TenantId, time.GetUtcNow().UtcDateTime, members, contexts, relay, ct);
        if (!copies.Any(c => states.Of(c).TypedIn))
            throw new InputRefusedException(AlertRuleChannelWriter.KeepMemberChannelDetail);

        foreach (var copy in copies.Where(c => states.Of(c).State == AlertChannelState.Stopped))
            await writer.RestampChannelAsync(copy.AlertRuleId, copy.Id, saver.SubjectId, saver.AccessEndsAt, ct);

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Creates the starter rules, or updates the ones already made, with the thresholds, switches
    /// and destination given. With <see cref="SaveAlertSetupRequest.KeepChannels"/> a rule already made
    /// keeps its channels. A threshold is read in the caller's units and stored in mg/dL; one
    /// that reads the same as the stored value keeps the stored value, so a round trip through
    /// mmol/L never moves it. A changed threshold changes only the stored <c>value</c>, so a clear
    /// margin stays. A rule the rule editor made into more than a numeric threshold keeps its
    /// conditions and resolve condition as they are, and a threshold sent for it is ignored. A channel with a typed-in destination
    /// stops when the access of <paramref name="caller"/> ends. A save starts
    /// no channel that has stopped (<see cref="StoppedAsStored"/>); only <see cref="KeepChannelAsync"/> does.
    /// </summary>
    /// <remarks>
    /// Urgent low always sounds through Do Not Disturb, and every rule does for a caregiver. Two
    /// saves racing to create the rules meet at the one-per-kind index; the loser saves again over
    /// the winner's rules.
    /// </remarks>
    /// <exception cref="InputRefusedException">
    /// A threshold is missing or out of range, a channel cannot deliver, or a rule left on would have
    /// only channels on Nocturne Relay where <see cref="RelayChannelRequirements"/> refuses that, or
    /// a rule turned on reads one that is gone (<see cref="RuleReferenceResolver.MissingTargets"/>).
    /// </exception>
    /// <exception cref="ConflictRefusedException">The onboarder is a helper, who leaves alerts to the recipient.</exception>
    /// <exception cref="MemberAccessChangedException"><paramref name="caller"/> was read as a member and is one no longer.</exception>
    public async Task<AlertSetupStatus> SaveAsync(CredentialMaker caller, SaveAlertSetupRequest request, CancellationToken ct)
    {
        try
        {
            return await SaveOnceAsync(caller, request, ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return await SaveOnceAsync(caller, request, ct);
        }
    }

    private async Task<AlertSetupStatus> SaveOnceAsync(
        CredentialMaker caller, SaveAlertSetupRequest request, CancellationToken ct)
    {
        await using (var unit = await DbUnitOfWork.OpenAsync(contexts, ct))
        {
            var retired = await unit.CommitAsync(
                token => SaveStartersAsync(unit, caller, request, token), ct: ct);
            rearm.Committed();
            if (retired.Count > 0)
                await retirement.CloseDisabledAsync(retired, unit.Context.TenantId, CancellationToken.None);
        }

        return await GetAsync(caller.SubjectId, ct);
    }

    /// <returns>The rules the save turned off, which the caller closes once it has committed.</returns>
    private async Task<IReadOnlyList<Guid>> SaveStartersAsync(
        DbUnitOfWork unit, CredentialMaker caller, SaveAlertSetupRequest request, CancellationToken ct)
    {
        var db = unit.Context;
        var callerId = caller.SubjectId;
        var saver = await MemberCreations.LockMakerAsync(unit, caller, ct);
        var routing = await RoutingAsync(db, ct);
        if (routing == AlertRouting.LeftForRecipient)
            throw new ConflictRefusedException("The person this is handed over to chooses where alerts go.");
        if (request.Rules.GroupBy(r => r.Kind).Any(g => g.Count() > 1))
            throw new InputRefusedException("Each starter rule may be given once.");

        var units = await UnitsAsync(callerId, ct);
        var writer = new AlertRuleRepository(unit, time);
        await writer.LockRelationsAsync(ct);
        var starters = await writer.GetStarterRulesAsync(ct);

        var writesChannels = !request.KeepChannels || Enum.GetValues<StarterAlertKind>().Any(kind => !starters.ContainsKey(kind));
        var channelRequests = writesChannels ? ChannelsFor(callerId, request.Channels) : [];
        if (await _channels.ResolveAndValidateAsync(
            channelRequests, AlertRuleChannelWriter.NoStoredRecipients, db, members, callerId, time.GetUtcNow().UtcDateTime, ct) is { } badChannel)
            throw new InputRefusedException(badChannel);

        var channelWrites = await _channels.ToWritesAsync(channelRequests, saver.SubjectId, saver.AccessEndsAt, db, ct);
        var stopped = await StoppedChannelsAsync(starters.Values, db.TenantId, ct);
        var rearmed = new List<Guid>();
        var retired = new List<Guid>();
        var relayHealth = await relay.HealthAsync(ct);
        void RefuseRelayOnly(AlertRuleSeverity severity, bool alertsOnLow, IEnumerable<(ChannelType, string, int)> channels)
        {
            if (RelayChannelRequirements.Refuses(RelayChannelRequirements.Of(severity, alertsOnLow), channels, relayHealth.IsRelayed))
                throw new InputRefusedException(RelayChannelRequirements.NonRelayFirstDetail);
        }

        var tenantRules = await writer.GetRuleIdsAsync(ct);
        foreach (var kind in Enum.GetValues<StarterAlertKind>())
        {
            var (_, _, @operator, defaultMgdl) = StarterAlertRules.Of(kind);
            var asked = request.Rules.FirstOrDefault(r => r.Kind == kind);
            var rule = starters.GetValueOrDefault(kind);

            var enabled = asked?.IsEnabled ?? rule?.IsEnabled ?? true;
            decimal Starting(decimal level) =>
                @operator is null || asked is null || (asked.Threshold is null && !enabled)
                    ? level
                    : ToMgdl(kind, asked.Threshold, level, units);

            if (rule is null)
            {
                var created = StarterAlertRules.Build(kind, Starting(defaultMgdl), routing, scopeClassifier, enabled, StoppedAsStored(channelWrites, null, stopped));
                if (enabled)
                    RefuseRelayOnly(created.Rule.Severity, AlertsOnLow(created.Rule), channelWrites.Select(c => (c.ChannelType, c.Destination, c.FromLevel)));
                rearmed.Add(await writer.CreateAsync(created, ct));
                continue;
            }

            var stored = StoredMgdl(kind, rule);
            var mgdl = stored is { } storedMgdl ? Starting(storedMgdl) : stored;

            string conditionParams;
            string? autoResolve;
            if (@operator is null || stored is not { } storedLevel || mgdl is not { } level)
            {
                conditionParams = rule.Rule.ConditionParams;
                autoResolve = null;
            }
            else
            {
                conditionParams = WithValue(rule.Rule.ConditionParams, storedLevel, level);
                autoResolve = StarterAlertRules.AutoResolveFor(kind, level);
            }

            var scope = scopeClassifier.Classify(rule.Rule.ConditionType, conditionParams);
            var alertsOnLow = scopeClassifier.AlertsOnLow(scope, rule.Rule.ConditionType, conditionParams);
            // A rule already on that keeps its channels sends as it did before the save.
            if (enabled && request.KeepChannels && !rule.IsEnabled)
                RefuseRelayOnly(rule.Rule.Severity, alertsOnLow, rule.Channels.Select(c => (c.ChannelType, c.Destination, c.FromLevel)));
            else if (enabled && !request.KeepChannels)
                RefuseRelayOnly(rule.Rule.Severity, alertsOnLow, channelWrites
                    .Select(c => (c.ChannelType, c.Destination, c.FromLevel))
                    .Concat(rule.Channels.Where(c => IsMemberChannel(c, callerId)).Select(c => (c.ChannelType, c.Destination, c.FromLevel))));

            var throughDnd = StarterAlertRules.ThroughDnd(kind, routing);
            var ruleId = rule.Rule.Id;
            // One already on is left on, and its owner is told by its notice: refusing it would keep
            // the other rules' channels from being saved.
            if (enabled && !rule.IsEnabled
                && RuleReferenceResolver.MissingTargets(ruleId, rule.Rule.ConditionType, conditionParams, tenantRules).Count > 0)
                throw new InputRefusedException(
                    $"The alert \"{rule.Rule.Name}\" uses an alert rule that does not exist. Edit its conditions before you turn it on.");
            if (rule.IsEnabled != enabled || !ConditionTreeEquality.Same(rule.Rule.ConditionParams, conditionParams))
                rearmed.Add(ruleId);
            if (rule.IsEnabled && !enabled)
                retired.Add(ruleId);
            // A resolve condition that is still the opposite of the stored threshold follows the new
            // one. One the owner edited or switched off in the rule editor stays as they left it.
            var resolveFollows = @operator is not null
                && autoResolve is not null
                && stored is { } before
                && rule.Rule.AutoResolveEnabled
                && ConditionTreeEquality.Same(rule.Rule.AutoResolveParams, StarterAlertRules.AutoResolveFor(kind, before));
            await writer.SetManagedFieldsAsync(ruleId, AlertRuleManagedFields.StandInsOf(rule) with
            {
                ConditionParams = conditionParams,
                AutoResolveParams = resolveFollows ? autoResolve : null,
                ScopeClass = scope,
                IsEnabled = enabled,
                AllowThroughDnd = throughDnd ? true : null,
            }, ct);
            if (!request.KeepChannels)
                await writer.ReplaceChannelsAsync(ruleId, StoppedAsStored(channelWrites, rule, stopped), kept: c => IsMemberChannel(c, callerId), ct);
        }

        if (rearmed.Count > 0)
            await rearm.SaveAndClearAsync(unit, rearmed, ct);
        else
            await db.SaveChangesAsync(ct);
        return retired;
    }

    /// <summary>The channels of <paramref name="starters"/> that have stopped, by type and destination.</summary>
    private async Task<ILookup<(ChannelType, string), AlertRuleChannelSnapshot>> StoppedChannelsAsync(
        IEnumerable<AlertRuleRecord> starters, Guid tenantId, CancellationToken ct)
    {
        var ending = starters.SelectMany(r => r.Channels).Where(c => c.StopsAt is not null).ToList();
        var states = await AlertChannelStates.LoadAsync(
            ending, tenantId, time.GetUtcNow().UtcDateTime, members, contexts, relay, ct);
        return ending
            .Where(c => states.Of(c).State == AlertChannelState.Stopped)
            .ToLookup(c => ChannelDestinations.Key(c.ChannelType, c.Destination));
    }

    /// <summary>
    /// <paramref name="writes"/> as <paramref name="rule"/> takes them, null for a rule the save creates:
    /// a channel in <paramref name="stopped"/> keeps the stamps it stopped with, where the caller's would
    /// start it again unasked. A channel that has not stopped on <paramref name="rule"/> is not stopped there by
    /// a copy that stopped on another rule.
    /// </summary>
    private static List<AlertRuleChannelWrite> StoppedAsStored(
        IEnumerable<AlertRuleChannelWrite> writes,
        AlertRuleRecord? rule,
        ILookup<(ChannelType, string), AlertRuleChannelSnapshot> stopped) =>
        writes.Select(w =>
        {
            var key = ChannelDestinations.Key(w.ChannelType, w.Destination);
            var hasNotStopped = rule?.Channels.Any(c =>
                ChannelDestinations.Key(c.ChannelType, c.Destination) == key && stopped[key].All(s => s.Id != c.Id)) == true;
            return !hasNotStopped && stopped[key].FirstOrDefault() is { } was
                ? w with { AddedBySubjectId = was.AddedBySubjectId, StopsAt = was.StopsAt }
                : w;
        }).ToList();

    /// <summary>
    /// Sends one test alert, the same way a real alert is sent, to every place the enabled starter
    /// rules send, so one test can vouch for rules that send to different places. It does not go to
    /// anyone added for urgent lows only. It is recorded under the first enabled starter rule.
    /// </summary>
    /// <exception cref="ConflictRefusedException">No starter rule is enabled, or the onboarder is a helper.</exception>
    public async Task<AlertSetupTest> SendTestAsync(Guid callerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await RoutingAsync(db, ct) == AlertRouting.LeftForRecipient)
            throw new ConflictRefusedException("The person this is handed over to chooses where alerts go.");

        var starters = await rules.GetStarterRulesAsync(ct);
        var enabled = starters.Values.Where(r => r.IsEnabled).ToList();
        var rule = enabled.FirstOrDefault()
            ?? throw new ConflictRefusedException("No starter alert is switched on.");

        // Of the copies of one channel, the one that stops last: another can have stopped already.
        var channels = enabled
            .SelectMany(r => PrimaryChannels(r, callerId))
            .GroupBy(c => ChannelDestinations.Key(c.ChannelType, c.Destination))
            .Select(copies => copies.MaxBy(c => c.StopsAt ?? DateTime.MaxValue)!)
            .ToList();
        if (channels.Count == 0)
            throw new ConflictRefusedException("The alerts that are on have no channel that sends to you. Choose where alerts go.");
        var fired = await delivery.TestFireAsync(
            rule.Rule.Id, channels, AlertPayloads.Test(rule.Rule.ConditionType, rule.Rule.Name, rule.Rule.Severity, db.TenantId, time.GetUtcNow().UtcDateTime), ct);

        return await GetTestAsync(fired.InstanceId, ct);
    }

    /// <exception cref="KeyNotFoundException">No test of a starter rule has this id.</exception>
    public async Task<AlertSetupTest> GetTestAsync(Guid instanceId, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var name = await StarterTests(db)
            .Where(i => i.Id == instanceId)
            .Select(i => i.AlertExcursion!.AlertRule!.Name)
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException();

        var deliveries = await db.AlertDeliveries.AsNoTracking()
            .Where(d => d.AlertInstanceId == instanceId)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Select(d => new { d.Id, d.ChannelType, d.Status, d.Destination, Label = d.AlertRuleChannel!.DestinationLabel })
            .ToListAsync(ct);

        return new AlertSetupTest(instanceId, name, deliveries.Select(d => new AlertSetupDelivery(
            d.Id, d.ChannelType, d.Status, string.IsNullOrEmpty(d.Label) ? d.Destination : d.Label,
            AlertDeliveryCheck.DeliversWhileClosed(d.ChannelType))).ToList());
    }

    /// <summary>
    /// Records that the test alert arrived, on the deliveries <paramref name="arrived"/> names, or on every
    /// one when it is null. It must have arrived on a channel that an enabled starter rule has now. A
    /// caregiver's must have reached a channel that delivers while Nocturne is closed; anyone else's that
    /// reached none needs <paramref name="acknowledgedOpenPageOnly"/>.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No test of a starter rule has this id.</exception>
    /// <exception cref="ConflictRefusedException">The test cannot show that alerts reach the caller, or the onboarder is a helper.</exception>
    public async Task<AlertSetupStatus> ConfirmReceivedAsync(
        Guid callerId, Guid instanceId, IReadOnlyCollection<Guid>? arrived, bool acknowledgedOpenPageOnly, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var routing = await RoutingAsync(db, ct);
        if (routing == AlertRouting.LeftForRecipient)
            throw new ConflictRefusedException("The person this is handed over to chooses where alerts go.");

        var instance = await db.AlertInstances
            .Where(i => i.IsTest && i.AlertExcursion!.AlertRule!.StarterKind != null)
            .FirstOrDefaultAsync(i => i.Id == instanceId, ct)
            ?? throw new KeyNotFoundException();

        var sent = await db.AlertDeliveries.Where(d => d.AlertInstanceId == instanceId && d.Status != "failed").ToListAsync(ct);
        if (arrived?.Except(sent.Select(d => d.Id)).Any() == true)
            throw new ConflictRefusedException("Nocturne did not send this test to every channel you chose. Send another.");
        var reached = sent
            .Where(d => (arrived?.Contains(d.Id) ?? true) && !ChannelDestinations.IsAlertScreen(d.ChannelType, d.Destination))
            .ToList();
        var destinations = reached.Select(d => ChannelDestinations.Key(d.ChannelType, d.Destination)).ToHashSet();
        var enabled = (await rules.GetStarterRulesAsync(ct)).Values.Where(r => r.IsEnabled).ToList();
        if (!enabled.SelectMany(r => r.Channels).Any(c => destinations.Contains(ChannelDestinations.Key(c.ChannelType, c.Destination))))
            throw new ConflictRefusedException(await NotReachedDetailAsync([.. enabled.SelectMany(r => PrimaryChannels(r, callerId))], db.TenantId, ct));

        var whileClosed = reached.Exists(d => AlertDeliveryCheck.DeliversWhileClosed(d.ChannelType));
        if (!whileClosed && routing == AlertRouting.ToYouAsCaregiver)
            throw new ConflictRefusedException("A caregiver's alerts need a destination that works while Nocturne is closed.");
        if (!whileClosed && !acknowledgedOpenPageOnly)
            throw new ConflictRefusedException("Alerts on this device show only while Nocturne is open, which needs acknowledging.");

        instance.ReceiptConfirmedAt ??= time.GetUtcNow().UtcDateTime;
        if (arrived is not null)
            foreach (var delivery in sent)
                delivery.ReceiptConfirmed = arrived.Contains(delivery.Id);
        await db.SaveChangesAsync(ct);
        return await GetAsync(callerId, ct);
    }

    /// <summary>
    /// Why a test that reached none of <paramref name="channels"/> confirms nothing. It names each one that
    /// does not send, since another test does not reach it either. The address stays out: a webhook's can
    /// hold a secret, and a refusal can be logged.
    /// </summary>
    private async Task<string> NotReachedDetailAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels, Guid tenantId, CancellationToken ct)
    {
        const string notReached = "This test did not reach a place where alerts now go.";
        var states = await AlertChannelStates.LoadAsync(
            channels, tenantId, time.GetUtcNow().UtcDateTime, members, contexts, relay, ct);
        var notSending = channels
            .Where(c => !states.Of(c).IsActive)
            .Select(c => (Name: ChannelName(c), states.Of(c).State))
            .Distinct()
            .Select(c => c.State switch
            {
                AlertChannelState.Stopped => $"{c.Name} has stopped: keep it or remove it.",
                AlertChannelState.NoRecipient => $"{c.Name} has no recipient: replace it or remove it.",
                AlertChannelState.RelayUnavailable => $"Nocturne Relay does not send to {c.Name} now: wait until it does, or remove the channel.",
                _ => $"{c.Name} does not send: replace it or remove it.",
            })
            .ToList();
        return notSending.Count == 0
            ? $"{notReached} Send another."
            : $"{notReached} {string.Join(" ", notSending)} Then send another.";
    }

    private static string ChannelName(AlertRuleChannelSnapshot channel)
    {
        var kind = ChannelDestinations.PlatformOf(channel.ChannelType) is { } platform
            ? AlertRuleChannelWriter.PlatformDisplayName(platform)
            : channel.ChannelType switch
            {
                ChannelType.InApp => "In-app",
                ChannelType.ResendEmail => "Email",
                ChannelType.Webhook => "Webhook",
                _ => EnumWireNames<ChannelType>.Of(channel.ChannelType),
            };
        return string.IsNullOrWhiteSpace(channel.DestinationLabel) ? kind : $"{kind} ({channel.DestinationLabel})";
    }

    /// <summary>Adds a member to, or takes them off, the urgent low rule, on their own account.</summary>
    /// <exception cref="KeyNotFoundException">The subject is not another member of this tenant.</exception>
    /// <exception cref="ConflictRefusedException">
    /// The starter rules are not saved yet, the onboarder is not the patient, or taking the member off
    /// would leave urgent lows only on Nocturne Relay.
    /// </exception>
    public async Task<AlertSetupStatus> SetUrgentLowRecipientAsync(
        Guid callerId, Guid memberId, bool alerted, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await RoutingAsync(db, ct) != AlertRouting.ToYou)
            throw new ConflictRefusedException("Only a patient setting up their own alerts adds someone to urgent lows.");
        if (!(await MembersAsync(db, callerId, null, ct)).Any(m => m.SubjectId == memberId))
            throw new KeyNotFoundException();

        Func<ChannelType, bool>? relayed = alerted ? null : (await relay.HealthAsync(ct)).IsRelayed;
        await using (var unit = await DbUnitOfWork.OpenAsync(contexts, ct))
        {
            await unit.CommitAsync(async token =>
            {
                // The lock the rule editor holds from its check of the channels to their replacement.
                var writer = new AlertRuleRepository(unit, time);
                await writer.LockRelationsAsync(token);
                await SetRecipientAsync(writer, memberId, relayed, token);
                await unit.Context.SaveChangesAsync(token);
            }, ct);
        }

        return await GetAsync(callerId, ct);
    }

    /// <param name="writer">Writes in the unit that holds the relation lock.</param>
    /// <param name="memberId">The member to add or take off.</param>
    /// <param name="relayed">The channel types Nocturne Relay carries, to take the member off; null to add them.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SetRecipientAsync(
        AlertRuleRepository writer, Guid memberId, Func<ChannelType, bool>? relayed, CancellationToken ct)
    {
        var urgentLow = (await writer.GetStarterRulesAsync(ct)).GetValueOrDefault(StarterAlertKind.UrgentLow)
            ?? throw new ConflictRefusedException("The starter rules are not saved yet.");

        var destination = memberId.ToString();
        var existing = urgentLow.Channels.FirstOrDefault(c => c.ChannelType == ChannelType.InApp && c.Destination == destination);
        if (relayed is null && existing is null)
            await writer.AddChannelAsync(urgentLow.Rule.Id, new AlertRuleChannelWrite(ChannelType.InApp, destination, AddedBySubjectId: null, StopsAt: null, RecipientSubjectId: null), ct);
        else if (relayed is not null && existing is not null)
        {
            var left = urgentLow.Channels.Where(c => c.Id != existing.Id).Select(c => (c.ChannelType, c.Destination, c.FromLevel)).ToList();
            if (urgentLow.IsEnabled
                && RelayChannelRequirements.Refuses(
                    RelayChannelRequirements.Of(urgentLow.Rule.Severity, scopeClassifier.AlertsOnLow(urgentLow.Rule)), left, relayed))
                throw new ConflictRefusedException(RelayChannelRequirements.NonRelayFirstDetail);
            await writer.RemoveChannelAsync(urgentLow.Rule.Id, existing.Id, ct);
        }
    }

    /// <summary>
    /// The channels a save asks for. None asks for this device. <c>web_push</c> reaches no browser,
    /// and an <c>in_app</c> channel reaches the caller or no one.
    /// </summary>
    private static List<CreateAlertRuleChannelRequest> ChannelsFor(Guid callerId, List<CreateAlertRuleChannelRequest>? requested)
    {
        if (requested is null)
            return [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp, Destination = callerId.ToString() }];
        if (requested.Count == 0)
            throw new InputRefusedException("Choose where alerts go.");

        foreach (var channel in requested)
        {
            if (channel.ChannelType == ChannelType.WebPush)
                throw new InputRefusedException("Browser push reaches no browser yet. Choose another destination.");
            if (channel.ChannelType == ChannelType.DeviceAction)
                throw new InputRefusedException("A device alert is set up in the rule builder. Choose another destination.");
            if (channel.ChannelType != ChannelType.InApp)
                continue;
            if (string.IsNullOrWhiteSpace(channel.Destination))
                channel.Destination = callerId.ToString();
            else if (channel.Destination != callerId.ToString())
                throw new InputRefusedException("An in-app alert set up here goes to you.");
        }

        return requested;
    }

    private RelayChannelRequirement RelayRequirementOf(StarterAlertKind kind, AlertRuleRecord? rule)
    {
        if (rule is not null)
            return RelayChannelRequirements.Of(rule.Rule.Severity, scopeClassifier.AlertsOnLow(rule.Rule));
        var built = StarterAlertRules.Build(
            kind, StarterAlertRules.Of(kind).DefaultMgdl, AlertRouting.ToYou, scopeClassifier, isEnabled: true, []);
        return RelayChannelRequirements.Of(built.Rule.Severity, AlertsOnLow(built.Rule));
    }

    private bool AlertsOnLow(AlertRuleWrite rule) =>
        scopeClassifier.AlertsOnLow(rule.ScopeClass, rule.ConditionType, rule.ConditionParams);

    private static IQueryable<AlertInstanceEntity> StarterTests(NocturneDbContext db) =>
        db.AlertInstances.AsNoTracking().Where(i => i.IsTest && i.AlertExcursion!.AlertRule!.StarterKind != null);

    /// <summary>
    /// The alarm settings of the tenant's newest completed migration that read any. Only the run
    /// reads the source, so a setup page never waits on the site it came from.
    /// </summary>
    private static async Task<NightscoutAlarmSettings?> MigratedAlarmSettingsAsync(NocturneDbContext db, CancellationToken ct)
    {
        var json = await db.MigrationRuns.AsNoTracking()
            .Where(r => r.TenantId == db.TenantId
                        && r.State == nameof(MigrationJobState.Completed)
                        && r.SourceAlarmSettings != null)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => r.SourceAlarmSettings)
            .FirstOrDefaultAsync(ct);
        return json is null ? null : NightscoutAlarmSettings.FromJson(json);
    }

    /// <param name="Mgdl">The threshold; 0 for a kind with none.</param>
    /// <param name="IsEnabled">The switch; on when the settings do not state it.</param>
    /// <param name="FromNightscout">Whether the threshold or the switch was read from the settings.</param>
    internal record StartingPoint(decimal Mgdl, bool IsEnabled, bool FromNightscout);

    /// <summary>
    /// What each starter rule shows before it is saved: the settings' threshold and switch when it
    /// states them, else the rule's default. A threshold outside what a rule accepts is not used.
    /// </summary>
    internal static IReadOnlyDictionary<StarterAlertKind, StartingPoint> StartingPoints(NightscoutAlarmSettings? settings)
    {
        StartingPoint Of(StarterAlertKind kind, decimal? threshold, bool? enabled)
        {
            var inRange = threshold is >= MinThresholdMgdl and <= MaxThresholdMgdl;
            return new StartingPoint(
                inRange ? threshold!.Value : StarterAlertRules.Of(kind).DefaultMgdl,
                enabled ?? true,
                inRange || enabled is not null);
        }

        return new Dictionary<StarterAlertKind, StartingPoint>
        {
            [StarterAlertKind.UrgentLow] = Of(StarterAlertKind.UrgentLow, settings?.BgLow, settings?.AlarmUrgentLow),
            [StarterAlertKind.Low] = Of(StarterAlertKind.Low, settings?.BgTargetBottom, settings?.AlarmLow),
            [StarterAlertKind.High] = Of(StarterAlertKind.High, settings?.BgTargetTop, settings?.AlarmHigh),
            [StarterAlertKind.NoReadings] = Of(StarterAlertKind.NoReadings, null, settings?.AlarmTimeagoWarn),
        };
    }

    private async Task<AlertRouting> RoutingAsync(NocturneDbContext db, CancellationToken ct) =>
        (await tenants.GetAsync(db.TenantId, ct))?.PatientRelationship switch
        {
            PatientRelationship.Helper => AlertRouting.LeftForRecipient,
            PatientRelationship.Caregiver => AlertRouting.ToYouAsCaregiver,
            _ => AlertRouting.ToYou,
        };

    private Task<string> UnitsAsync(Guid callerId, CancellationToken ct) =>
        new SubjectGlucoseUnits(subjects, tenantUnits).ResolveAsync(callerId, ct);

    private async Task<List<AlertSetupMember>> MembersAsync(
        NocturneDbContext db, Guid callerId, AlertRuleRecord? urgentLow, CancellationToken ct)
    {
        var alerted = urgentLow?.Channels
            .Where(c => c.ChannelType == ChannelType.InApp)
            .Select(c => c.Destination)
            .ToHashSet() ?? [];

        var people = await members.ListLivePeopleAsync(db.TenantId, time.GetUtcNow().UtcDateTime, ct);

        return people
            .Where(m => m.SubjectId != callerId)
            .Select(m => new AlertSetupMember(m.SubjectId, m.Label ?? m.SubjectName ?? string.Empty, alerted.Contains(m.SubjectId.ToString())))
            .ToList();
    }

    /// <summary>
    /// The rule's channels other than a member added for urgent lows: every channel but an
    /// <c>in_app</c> one addressed to someone other than the caller.
    /// </summary>
    private static IEnumerable<AlertRuleChannelSnapshot> PrimaryChannels(AlertRuleRecord rule, Guid callerId) =>
        rule.Channels
            .Where(c => !IsMemberChannel(c, callerId))
            .OrderBy(c => c.SortOrder);

    private static bool SameChannels(
        IEnumerable<AlertRuleChannelSnapshot> channels, IEnumerable<AlertRuleChannelSnapshot> others)
    {
        static HashSet<((ChannelType, string), int, bool)> Of(IEnumerable<AlertRuleChannelSnapshot> channels) =>
            [.. channels.Select(c => (ChannelDestinations.Key(c.ChannelType, c.Destination), c.FromLevel, c.SendsFollowUps))];
        return Of(channels).SetEquals(Of(others));
    }

    private static bool IsMemberChannel(AlertRuleChannelSnapshot channel, Guid callerId) =>
        channel.ChannelType == ChannelType.InApp
        && Guid.TryParse(channel.Destination, out var subjectId)
        && subjectId != callerId;

    /// <summary>
    /// A threshold starter's stored level in mg/dL, or null when the rule editor made it into something the
    /// setup step cannot write a number back into: another root kind, a limit read from a fact (known to
    /// this build or not), or a value that is not a number.
    /// </summary>
    private static decimal? StoredMgdl(StarterAlertKind kind, AlertRuleRecord rule)
    {
        if (rule.Rule.ConditionType != StarterAlertRules.Of(kind).Preset.ConditionType)
            return null;
        using var json = JsonDocument.Parse(rule.Rule.ConditionParams);
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object
               && !root.TryGetProperty("value_from", out _)
               && root.TryGetProperty("value", out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetDecimal(out var mgdl)
            ? mgdl
            : null;
    }

    /// <summary>
    /// <paramref name="conditionParams"/> with only <c>value</c> set to <paramref name="mgdl"/>; the
    /// params unchanged, byte for byte, when the number did not change.
    /// </summary>
    private static string WithValue(string conditionParams, decimal stored, decimal mgdl)
    {
        if (mgdl == stored)
            return conditionParams;
        var node = JsonNode.Parse(conditionParams) as JsonObject ?? new JsonObject();
        node["value"] = mgdl;
        return node.ToJsonString();
    }

    private static decimal Display(decimal mgdl, string units) =>
        units == GlucoseUnitDefaults.Mmol
            ? Math.Round(mgdl / GlucoseConstants.MgdlPerMmolDecimal, 1, MidpointRounding.AwayFromZero)
            : Math.Round(mgdl, 0, MidpointRounding.AwayFromZero);

    private static decimal ToMgdl(StarterAlertKind kind, decimal? threshold, decimal stored, string units)
    {
        if (threshold is not { } value)
            throw new InputRefusedException($"The {StarterAlertRules.Of(kind).Name} alert needs a threshold.");
        if (value == Display(stored, units))
            return stored;

        var mgdl = units == GlucoseUnitDefaults.Mmol
            ? Math.Round(value * GlucoseConstants.MgdlPerMmolDecimal, 0, MidpointRounding.AwayFromZero)
            : Math.Round(value, 0, MidpointRounding.AwayFromZero);
        return mgdl is >= MinThresholdMgdl and <= MaxThresholdMgdl
            ? mgdl
            : throw new InputRefusedException(
                $"The {StarterAlertRules.Of(kind).Name} alert's threshold must be between "
                + $"{Display(MinThresholdMgdl, units)} and {Display(MaxThresholdMgdl, units)}.");
    }
}
