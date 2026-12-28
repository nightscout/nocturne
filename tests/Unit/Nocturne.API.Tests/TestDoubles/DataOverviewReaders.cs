using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>The real <see cref="DataOverviewReader"/>, for the overview tests that seed the tables.</summary>
internal static class DataOverviewReaders
{
    public static IDataOverviewReader Over(INocturneDbContextFactory contexts, ILogger<DataOverviewReader>? logger = null) =>
        new DataOverviewReader(contexts, logger ?? NullLogger<DataOverviewReader>.Instance);
}
