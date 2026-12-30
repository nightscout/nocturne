using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.WriteBack;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.WriteBack;

/// <summary>What a write of a legacy document sends upstream when another write changes the document meanwhile.</summary>
[Trait("Category", "Unit")]
public sealed class OverlappedWriteBackTests
{
    private const string Id = "5f8d0c1e8a7b4c3d9e5f0001";

    private readonly ServedDocumentsDouble _served = new();
    private readonly Mock<IDataEventSink<Food>> _sends = new();
    private readonly Mock<IUpstreamDeletion<Food>> _deletion = new();
    private readonly List<string> _sent = [];
    private readonly Food _first = Food("first");
    private Action? _duringTheSend;
    private Action? _duringTheRemoval;
    private string[] _taken = [];

    public OverlappedWriteBackTests()
    {
        _sends.Setup(s => s.OnUpdatedAsync(It.IsAny<Food>(), It.IsAny<CancellationToken>()))
            .Callback((Food food, CancellationToken _) => Sent($"edit {food.Name}")).Returns(Task.CompletedTask);
        _sends.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Food>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Food> foods, CancellationToken _) => Sent($"create {string.Join(',', foods.Select(f => f.Name))}"))
            .Returns(Task.CompletedTask);
        _deletion.Setup(d => d.RemoveAcceptedAsync(It.IsAny<Food>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((Food food, bool upstream, CancellationToken _) => _sent.Add($"remove {food.Name}{(upstream ? ", as the delete does" : "")}")).Returns(Task.CompletedTask);
        _deletion.Setup(d => d.DeletingAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<Func<Task<int>>>(), It.IsAny<Func<int, bool>>(), It.IsAny<CancellationToken>(),
                It.IsAny<Action<IReadOnlyCollection<string>>>()))
            .Returns(async (
                IReadOnlyCollection<string> ids, Func<Task<int>> delete, Func<int, bool> deleted, CancellationToken _,
                Action<IReadOnlyCollection<string>> committed) =>
            {
                var result = await delete();
                if (deleted(result))
                {
                    committed([.. ids, .. _taken]);
                    _sent.Add("delete");
                    Interlocked.Exchange(ref _duringTheRemoval, null)?.Invoke();
                }

                return result;
            });
        _served.Served[Id] = _first;
    }

    [Fact]
    public async Task A_write_nothing_overlaps_is_sent_once_and_reads_nothing()
    {
        await OfARequest().OnUpdatedAsync(_first);
        await OfARequest().OnCreatedAsync([_first]);

        _sent.Should().Equal("edit first", "create first");
        _served.Reads.Should().Be(0);
    }

    [Fact]
    public async Task An_edit_another_overtakes_before_its_send_goes_once_as_reads_serve_it()
    {
        var request = OfARequest();
        Overwrite("second");

        await request.OnUpdatedAsync(_first);

        _sent.Should().Equal("edit second");
    }

    [Fact]
    public async Task An_edit_another_overtakes_during_its_send_is_sent_again()
    {
        _duringTheSend = () => Overwrite("second");

        await OfARequest().OnUpdatedAsync(_first);

        _sent.Should().Equal("edit first", "edit second");
    }

    [Fact]
    public async Task An_edit_deleted_before_its_send_sends_nothing()
    {
        var request = OfARequest();
        Delete();

        await request.OnUpdatedAsync(_first);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_edit_deleted_during_its_send_removes_the_copy_it_left()
    {
        _duringTheSend = Delete;

        await OfARequest().OnUpdatedAsync(_first);

        _sent.Should().Equal("edit first", "remove first");
        _deletion.Verify(d => d.RemoveAcceptedAsync(_first, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Only the create tells upstream's sink that the food is new here.</summary>
    [Fact]
    public async Task A_create_another_write_overtakes_goes_as_a_create_first()
    {
        var request = OfARequest();
        Overwrite("second");

        await request.OnCreatedAsync([_first]);

        _sent.Should().Equal("create first", "edit second");
    }

    [Fact]
    public async Task A_create_leaves_out_what_is_deleted_before_its_send()
    {
        var kept = new Food { Id = "5f8d0c1e8a7b4c3d9e5f0002", Name = "kept" };
        var request = OfARequest();
        Delete();

        await request.OnCreatedAsync([_first, kept, new Food { Name = "without id" }]);

        _sent.Should().Equal("create kept,without id");
    }

    [Fact]
    public async Task A_document_that_cannot_be_read_goes_as_it_was_written()
    {
        var request = OfARequest();
        Overwrite("second");
        _served.Fails = new DbUpdateException();

        await request.OnUpdatedAsync(_first);

        _sent.Should().Equal("edit first");
    }

    [Fact]
    public async Task A_send_the_caller_gave_up_is_still_corrected()
    {
        _duringTheSend = () =>
        {
            Overwrite("second");
            throw new OperationCanceledException();
        };

        var edit = () => OfARequest().OnUpdatedAsync(_first);

        await edit.Should().ThrowAsync<OperationCanceledException>();
        _sent.Should().Equal("edit first", "edit second");
    }

    /// <summary>The send arrives after the delete removed the copy, and before the delete tells its clients.</summary>
    [Fact]
    public async Task A_send_that_arrives_after_the_removal_finds_the_delete()
    {
        var editing = OfARequest();
        _duringTheRemoval = () => editing.OnUpdatedAsync(_first).GetAwaiter().GetResult();

        await DeleteAsync(OfARequest());

        _sent.Should().Equal("delete");
    }

    /// <summary>The delete names the row, or another copy of the record, and the send names the food.</summary>
    [Fact]
    public async Task A_send_finds_a_delete_that_took_its_record_under_another_id()
    {
        const string row = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        _taken = [Id];
        _duringTheSend = () =>
        {
            _served.Served.Remove(Id);
            OfARequest().DeletingAsync([row], () => Task.FromResult(1), count => count > 0).GetAwaiter().GetResult();
        };

        await OfARequest().OnUpdatedAsync(_first);

        _sent.Should().Equal("edit first", "delete", "remove first, as the delete does");
    }

    /// <summary>A bulk delete, or one by a source, stays local.</summary>
    [Fact]
    public async Task A_send_a_local_delete_overtakes_does_not_take_an_earlier_upstream_delete_for_it()
    {
        await DeleteAsync(OfARequest());
        _served.Served[Id] = _first;
        _duringTheSend = Delete;

        await OfARequest().OnUpdatedAsync(_first);

        _sent.Should().Equal("delete", "edit first", "remove first");
    }

    [Fact]
    public async Task A_delete_whose_record_is_stored_again_during_the_removal_sends_it_again()
    {
        _duringTheRemoval = () => Overwrite("second");

        await DeleteAsync(OfARequest());

        _sent.Should().Equal("delete", "edit second");
    }

    /// <summary>The second delete removed the copy before the document that the first one sends again arrives.</summary>
    [Fact]
    public async Task A_record_sent_again_after_a_delete_and_deleted_meanwhile_is_removed()
    {
        _duringTheRemoval = () => Overwrite("second");
        _duringTheSend = Delete;

        await DeleteAsync(OfARequest());

        _sent.Should().Equal("delete", "edit second", "remove second");
    }

    /// <summary>The removal runs in a scope of its own, which began after both the delete and the write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_that_took_a_record_stored_again_sends_it_again(bool storedBeforeTheScope)
    {
        _deletion.Setup(d => d.RemoveAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _sent.Add("removal");
                Interlocked.Exchange(ref _duringTheRemoval, null)?.Invoke();
            }).Returns(Task.CompletedTask);
        if (storedBeforeTheScope)
            Overwrite("second");
        else
            _duringTheRemoval = () => Overwrite("second");

        await OfARequest().RemoveAsync([Id]);

        _sent.Should().Equal("removal", "edit second");
    }

    [Fact]
    public async Task A_removal_of_a_record_that_stays_deleted_sends_nothing_after_it()
    {
        Delete();

        await OfARequest().RemoveAsync([Id]);

        _sent.Should().BeEmpty();
        _deletion.Verify(d => d.RemoveAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.Single() == Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_delete_that_deletes_nothing_is_no_change()
    {
        var other = OfARequest();
        await OfARequest().DeletingAsync([Id], () => Task.FromResult(0), count => count > 0);

        await other.OnUpdatedAsync(_first);

        _served.Reads.Should().Be(0);
    }

    [Fact]
    public void Every_collection_with_a_write_back_goes_through_it()
    {
        var services = new ServiceCollection();
        services.AddTransient<NightscoutEntryWriteBackSink>().AddTransient<NightscoutDeviceStatusWriteBackSink>()
            .AddTransient<NightscoutActivityWriteBackSink>().AddTransient<NightscoutProfileWriteBackSink>()
            .AddTransient<NightscoutFoodWriteBackSink>();

        services.AddOverlappedWriteBack();

        Type[] kinds = [typeof(Entry), typeof(DeviceStatus), typeof(Activity), typeof(Profile), typeof(Food)];
        services.Select(s => s.ServiceType).Should().Contain(kinds.Select(kind => typeof(OverlappedWriteBack<>).MakeGenericType(kind)))
            .And.Contain(kinds.Select(kind => typeof(IUpstreamDeletion<>).MakeGenericType(kind)));
        new ServiceCollection().AddOverlappedWriteBack().Should().BeEmpty();
    }

    private static Food Food(string name) => new() { Id = Id, Name = name };

    private OverlappedWriteBack<Food> OfARequest() => new(_sends.Object, _deletion.Object, _served.OfARequest());

    private void Overwrite(string name)
    {
        _served.Served[Id] = Food(name);
        _served.OfARequest().Note([Id]);
    }

    private void Delete()
    {
        _served.Served.Remove(Id);
        _served.OfARequest().Note([Id]);
    }

    private Task<int> DeleteAsync(OverlappedWriteBack<Food> request) => request.DeletingAsync([Id], () =>
    {
        _served.Served.Remove(Id);
        return Task.FromResult(1);
    }, count => count > 0);

    private void Sent(string what)
    {
        _sent.Add(what);
        Interlocked.Exchange(ref _duringTheSend, null)?.Invoke();
    }
}
