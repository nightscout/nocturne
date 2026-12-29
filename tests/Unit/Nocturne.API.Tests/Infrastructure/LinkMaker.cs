using Moq;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>What the maker of a guest link reads as: a platform admin until a test says otherwise.</summary>
internal sealed class LinkMaker
{
    private SubjectMembershipRead? _read = new(true, true, SubjectKind.Local, null);

    public ITenantMembershipRepository Members { get; }

    public LinkMaker()
    {
        var members = new Mock<ITenantMembershipRepository>();
        members
            .Setup(m => m.ReadSubjectMembershipAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _read);
        Members = members.Object;
    }

    public void Is(SubjectMembershipRead? read) => _read = read;

    public void Holds(string[] permissions, bool limitTo24Hours = false, DateTime? endsAt = null, bool isActive = true)
    {
        var access = new TenantMemberAccess(new HashSet<string>(permissions), limitTo24Hours, endsAt);
        Is(new SubjectMembershipRead(false, isActive, SubjectKind.Local, new TenantMembershipFacts(Guid.NewGuid(), access, access, null)));
    }
}
