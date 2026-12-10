using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Interfaces;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class ConnectorStoreFailureTests
{
    [Fact]
    public void ARawFailureOfTheDatabaseIsOne() =>
        ConnectorStoreFailure.IsRawOrTranslated(new FailingDbException()).Should().BeTrue();

    [Fact]
    public void AFailedSaveIsOne() =>
        ConnectorStoreFailure.IsRawOrTranslated(new DbUpdateException("save")).Should().BeTrue();

    [Fact]
    public void ATranslatedFailureIsOne() =>
        ConnectorStoreFailure.IsRawOrTranslated(
            new ConnectorStoreUnavailableException("store", new FailingDbException())).Should().BeTrue();

    [Fact]
    public void ACancellationIsNot() =>
        ConnectorStoreFailure.IsRawOrTranslated(new OperationCanceledException()).Should().BeFalse();

    [Fact]
    public void ADefectIsNot() =>
        ConnectorStoreFailure.IsRawOrTranslated(new NullReferenceException()).Should().BeFalse();

    private sealed class FailingDbException : DbException;
}
