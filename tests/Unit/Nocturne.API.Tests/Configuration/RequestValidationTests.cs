using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Configuration;

/// <summary><see cref="RequestValidation"/>: every rule runs, and what has none costs nothing.</summary>
[Trait("Category", "Unit")]
public class RequestValidationTests(ITestOutputHelper output)
{
    private static ServiceProvider Services()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddControllers(options => options.AddNocturneBindingConventions());
        return services.AddRequestValidation().BuildServiceProvider();
    }

    private static ModelStateDictionary Validate(IServiceProvider services, object body, out long allocated)
    {
        var validator = services.GetRequiredService<IObjectModelValidator>();
        var context = new ActionContext(
            new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
        var before = GC.GetAllocatedBytesForCurrentThread();
        validator.Validate(context, validationState: null, prefix: "", body);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return context.ModelState;
    }

    private static T[] Many<T>(int count) where T : new() =>
        Enumerable.Range(0, count).Select(_ => new T()).ToArray();

    private static object Body(string items, int count) => items switch
    {
        "readings" => new TimeInRangeRequest { Entries = Many<SensorGlucose>(count) },
        "boluses" => new TreatmentSummaryRequest { Boluses = Many<Bolus>(count) },
        "carbs" => new TreatmentSummaryRequest { CarbIntakes = Many<CarbIntake>(count) },
        "device events" => new SiteChangeImpactRequest { DeviceEvents = Many<DeviceEvent>(count) },
        "bins" => new GlucoseDistributionRequest { Bins = Many<DistributionBin>(count) },
        "numbers" => new double[count],
        "treatments" => Many<Treatment>(count),
        "entries" => Many<Entry>(count),
        "days" => Many<DayData>(count),
        _ => throw new ArgumentOutOfRangeException(nameof(items)),
    };

    [Theory]
    [InlineData("readings")]
    [InlineData("boluses")]
    [InlineData("carbs")]
    [InlineData("device events")]
    [InlineData("bins")]
    [InlineData("numbers")]
    [InlineData("treatments")]
    [InlineData("entries")]
    [InlineData("days")]
    public void AnItemOfABody_TakesLittleMemoryToValidate(string items)
    {
        const int count = 10_000;
        using var services = Services();
        using var scope = services.CreateScope();
        Validate(scope.ServiceProvider, Body(items, 1), out _);

        Validate(scope.ServiceProvider, Body(items, count), out var allocated).IsValid.Should().BeTrue();

        output.WriteLine($"{items}: {allocated / count} B an item");
        (allocated / count).Should().BeLessThan(1_500);
    }

    private sealed class Nested
    {
        [Range(1, 5)]
        public int Level { get; set; }
    }

    private sealed class Outer
    {
        public List<Nested> Items { get; set; } = [];
    }

    [Fact]
    public void AnAttributeInAListOfABody_IsStillARule()
    {
        using var services = Services();

        Validate(services, new Outer { Items = [new Nested { Level = 1 }] }, out _).IsValid.Should().BeTrue();
        Validate(services, new Outer { Items = [new Nested { Level = 1 }, new Nested { Level = 9 }] }, out _)
            .Keys.Should().Contain("Items[1].Level");
    }

    private sealed record Positional([property: Required] string? Described, [Range(1, 5)] int Level);

    [Fact]
    public void ARecord_IsHeldToTheAttributesOfItsParameters_AndNotRefusedForThoseOfItsProperties()
    {
        using var services = Services();

        Validate(services, new Positional(null, 1), out _).IsValid.Should().BeTrue();
        Validate(services, new Positional("a", 9), out _).Keys.Should().Equal("Level");
    }

    [Fact]
    public void EveryRecordTheApiCanBind_IsValidatedWithoutAnError()
    {
        using var services = Services();
        var records = new[] { typeof(RequestValidation).Assembly, typeof(Treatment).Assembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(t => t is { IsVisible: true, IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
                && t.GetMethod("<Clone>$") is not null)
            .ToList();

        records.Should().Contain(typeof(TeamNameRequest));
        foreach (var record in records)
        {
            var validate = () => Validate(services, RuntimeHelpers.GetUninitializedObject(record), out _);
            validate.Should().NotThrow<InvalidOperationException>(record.FullName);
        }
    }

    [Fact]
    public void TheRegisteredValidatorOfABody_StillRuns()
    {
        using var services = Services();

        Validate(services, new TestFireDryRunRequest(new string('a', 201), default, []), out _)
            .IsValid.Should().BeFalse();
        Validate(services, new TreatmentSummaryRequest { CarbIntakes = [null!] }, out _)
            .IsValid.Should().BeFalse();
    }
}
