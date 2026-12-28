using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Mappers.V4;

[Trait("Category", "Unit")]
public class PatientDeviceMapperTests
{
    [Fact]
    public void A_device_with_an_id_keeps_it()
    {
        var id = Guid.CreateVersion7();

        PatientDeviceMapper.ToEntity(new PatientDevice { Id = id }).Id.Should().Be(id);
    }

    [Fact]
    public void Devices_without_an_id_are_given_version_7_ids_in_the_order_they_were_mapped()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => PatientDeviceMapper.ToEntity(new PatientDevice()).Id).ToList();

        ids.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        ids.Should().OnlyContain(id => id.Version == 7);
    }
}
