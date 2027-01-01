using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>The profile activation repository and writer over a test context's store.</summary>
public static class ProfileActivationTestDeps
{
    public static ProfileActivationRepository Repository(NocturneDbContext context) =>
        Repository(new TestNocturneDbContextFactory(context));

    public static ProfileActivationRepository Repository(INocturneDbContextFactory contexts) =>
        new(contexts, new TestAuditActor(), NullLogger<ProfileActivationRepository>.Instance);

    public static ProfileActivationWriter Writer(NocturneDbContext context) =>
        Writer(Repository(context));

    public static ProfileActivationWriter Writer(IProfileActivationRepository repository) =>
        Writer(repository, TempBasalTestDeps.NoReresolution());

    /// <summary>A writer whose caller reads the whole history, so it opens no scope of its own.</summary>
    internal static ProfileActivationWriter Writer(
        IProfileActivationRepository repository, ITempBasalRateReresolver tempBasalRates) =>
        new(repository, tempBasalRates, new CategoryReadContext(), Mock.Of<IServiceProvider>());
}
