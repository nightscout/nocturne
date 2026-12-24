using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// A stored rule and the body it was classified from, which <see cref="IAlertRuleRepository.SetScopeClassAsync"/>
/// compares to what the rule holds when the class is written.
/// </summary>
public sealed record ClassifiedRule(Guid Id, AlertConditionType ConditionType, string ConditionParams);

/// <summary>A rule's stored scope class and the body it was derived from.</summary>
public sealed record RuleScope(RuleScopeClass ScopeClass, AlertConditionType ConditionType, string ConditionParams);
