using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public class NoteAuthorsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Removed = Guid.NewGuid();

    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Mock<ISubjectRepository> _subjects = new();

    private async Task<string?> NameAsync(Note note)
    {
        _members.Setup(m => m.ListPeopleAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _subjects.Setup(s => s.GetManyAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => [.. ids.Where(id => id == Removed).Select(Anna)]);
        await new NoteAuthors(_members.Object, _subjects.Object, SettableTenantAccessor.Resolved(Tenant)).NameAsync([note], default);
        return note.Author;
    }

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
