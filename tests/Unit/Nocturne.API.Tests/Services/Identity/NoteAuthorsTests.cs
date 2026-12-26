using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public class NoteAuthorsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Removed = Guid.NewGuid();

    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Mock<ISubjectRepository> _subjects = new();

    private async Task<string?> NameAsync(Note note, AuthType reader = AuthType.SessionCookie)
    {
        _members.Setup(m => m.ListPeopleAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _subjects.Setup(s => s.GetManyAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => [.. ids.Where(id => id == Removed).Select(Anna)]);
        await new NoteAuthors(_members.Object, _subjects.Object, SettableTenantAccessor.Resolved(Tenant), ReadBy(reader))
            .NameAsync([note], default);
        return note.Author;
    }

    private static TestAuditActor ReadBy(AuthType type) => new()
    {
        SubjectId = Guid.NewGuid(),
        AuthType = type.ToString(),
        TokenId = type == AuthType.SessionCookie ? null : Guid.NewGuid(),
    };

    private static SubjectRecord Anna(Guid id) => new(
        id, "Anna", null, null, null, null, IsActive: true, IsSystemSubject: false, IsDemoSubject: false, default,
        IsPlatformAdmin: false, "", null, null, null, null, default, default, null, []);

    private static Note From(string? enteredBy, string? app = null, Guid? member = null) => new()
    {
        App = app,
        CreatedBySubjectId = member,
        AdditionalProperties = enteredBy is null ? null : new() { ["enteredBy"] = enteredBy },
    };

    [Fact]
    public async Task A_member_is_named_before_what_was_sent() =>
        (await NameAsync(From("xDrip", "app", Removed))).Should().Be("Anna");

    [Theory]
    [InlineData(AuthType.Guest)]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.ApiKey)]
    public async Task Only_a_signed_in_person_is_told_of_a_member(AuthType reader)
    {
        (await NameAsync(From(null, null, Removed), reader)).Should().BeNull();
        (await NameAsync(From("Mom", null, Removed), reader)).Should().Be("Mom");
        _members.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Mom", "xdrip", "Mom")]
    [InlineData(" ", "xdrip", "xdrip")]
    [InlineData(null, "xdrip", "xdrip")]
    [InlineData(null, null, null)]
    public async Task An_apps_note_has_the_name_the_app_sent(string? enteredBy, string? app, string? expected)
    {
        (await NameAsync(From(enteredBy, app))).Should().Be(expected);
        _members.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_member_who_is_no_longer_known_leaves_what_was_sent() =>
        (await NameAsync(From(null, "app", Guid.NewGuid()))).Should().Be("app");
}
