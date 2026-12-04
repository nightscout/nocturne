using Moq;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Subject = Nocturne.Core.Models.Authorization.Subject;

namespace Nocturne.API.Tests.TestDoubles;

internal static class SubjectServiceMockExtensions
{
    /// <summary>
    /// Answers every subject id with an account of this server, which
    /// <see cref="Nocturne.API.Services.Auth.SignInCompletion"/> reads before it admits a sign-in: a subject
    /// with no row is refused there. A setup for a particular id made afterwards wins.
    /// </summary>
    public static Mock<ISubjectService> FindsLocalAccounts(this Mock<ISubjectService> subjects)
    {
        subjects.Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Subject { Id = id, Name = "Local account", Kind = SubjectKind.Local });
        return subjects;
    }
}
