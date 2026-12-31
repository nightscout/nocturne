using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.TestDoubles;

internal static class AidConfigurationDoubles
{
    public static AidConfigurationRecorder Recorder(IAidConfigurationRepository? history = null, TimeProvider? time = null) =>
        new(history ?? Mock.Of<IAidConfigurationRepository>(), time ?? TimeProvider.System, NullLogger<AidConfigurationRecorder>.Instance);
}
