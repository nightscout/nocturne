using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Platform;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Platform;

public class DatabaseDiskTests
{
    private readonly ListLogger<DatabaseDisk> _log = new();

    private DatabaseDisk Disk(string? path) => new(Options.Create(new DbSizeOptions { DataPath = path }), _log);

    [Fact]
    public void The_room_of_the_disk_that_holds_the_named_directory_is_read()
    {
        var directory = Directory.CreateTempSubdirectory("disk-probe");
        try
        {
            var disk = Disk($" {directory.FullName} ");

            var space = disk.Read();

            disk.IsNamed.Should().BeTrue();
            space.Should().NotBeNull();
            space!.TotalBytes.Should().BePositive();
            space.FreeBytes.Should().BeInRange(0, space.TotalBytes);
            space.UsedBytes.Should().BeInRange(0, space.TotalBytes);
            (space.UsedBytes + space.FreeBytes).Should().BeLessThanOrEqualTo(space.TotalBytes);
            _log.Warnings.Should().BeEmpty();
        }
        finally
        {
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_a_directory_no_disk_is_named_and_nothing_is_logged(string? path)
    {
        var disk = Disk(path);

        disk.IsNamed.Should().BeFalse();
        disk.Read().Should().BeNull();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void A_named_directory_that_is_missing_has_no_room_to_report_and_is_logged_once()
    {
        var disk = Disk(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));

        disk.Read().Should().BeNull();
        disk.Read().Should().BeNull();

        disk.IsNamed.Should().BeTrue();
        _log.Warnings.Should().ContainSingle();
    }
}
