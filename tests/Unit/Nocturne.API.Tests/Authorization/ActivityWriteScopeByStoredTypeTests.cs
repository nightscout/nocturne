using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// An activity is stored with its markup removed, and stored where its type then says, so the scope a
/// write needs follows from that type.
/// </summary>
[Trait("Category", "Unit")]
public class ActivityWriteScopeByStoredTypeTests
{
    [Theory]
    [InlineData("<x>sleep", null, Scope.SleepReadWrite)]
    [InlineData("nap<!-- -->", null, Scope.SleepReadWrite)]
    [InlineData("<x>steps-total</x>", "steps", Scope.StepCountReadWrite)]
    [InlineData("sleep", null, Scope.SleepReadWrite)]
    [InlineData("exercise", null, Scope.TreatmentsReadWrite)]
    [InlineData("heart rate < 60", null, Scope.TreatmentsReadWrite)]
    [InlineData(null, null, Scope.TreatmentsReadWrite)]
    public void TheScopeOfAWrite_IsThatOfTheTypeItIsStoredUnder(string? type, string? property, string scope)
    {
        var decomposer = ActivityDecomposerDoubles.Build();
        var activity = new Activity
        {
            Type = type,
            Mills = 1_780_000_000_000,
            AdditionalProperties = property is null ? null : new Dictionary<string, object> { [property] = 1 },
        };
        var others = new[]
            {
                Scope.TreatmentsReadWrite, Scope.HeartRateReadWrite, Scope.StepCountReadWrite, Scope.SleepReadWrite,
            }
            .Where(s => s != scope)
            .ToHashSet();

        ActivityWriteScopeGuard.FindMissingScope([activity], decomposer, others).Should().Be(scope);
        activity.Type.Should().Be(type, "the check leaves the record as it was sent");

        new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)
            .PurifyDocument(activity);
        decomposer.RequiredWriteScope(activity).Should().Be(scope);
        decomposer.RequiredReadScope(activity).Should().Be(Scope.ImpliedReadScope(scope));
    }
}
