using FluentValidation;
using Nocturne.API.Models.DevOnly;

namespace Nocturne.API.Validators.Admin;

/// <summary>Validates <see cref="DevSnapshotDto"/>: no null tenant, and each tenant through <see cref="TenantSnapshotDtoValidator"/>.</summary>
public class DevSnapshotDtoValidator : AbstractValidator<DevSnapshotDto>
{
    public DevSnapshotDtoValidator()
    {
        RuleForEach(x => x.Tenants).NotNull().SetValidator(new TenantSnapshotDtoValidator());
    }
}

/// <summary>Validates <see cref="TenantSnapshotDto"/>: no null row, permission or passkey transport.</summary>
public class TenantSnapshotDtoValidator : AbstractValidator<TenantSnapshotDto>
{
    public TenantSnapshotDtoValidator()
    {
        RuleForEach(x => x.Subjects).NotNull();
        RuleForEach(x => x.PasskeyCredentials).NotNull().ChildRules(passkey =>
            passkey.RuleForEach(p => p.Transports).NotNull());
        RuleForEach(x => x.Roles).NotNull().ChildRules(role =>
            role.RuleForEach(r => r.Permissions).NotNull());
        RuleForEach(x => x.Members).NotNull().ChildRules(member =>
            member.RuleForEach(m => m.DirectPermissions).NotNull());
        RuleForEach(x => x.MemberRoles).NotNull();
        RuleForEach(x => x.OAuthClients).NotNull();
        RuleForEach(x => x.ConnectorConfigurations).NotNull();
    }
}
