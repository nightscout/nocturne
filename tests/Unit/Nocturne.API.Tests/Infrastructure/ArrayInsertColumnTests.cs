using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A store-generated column at its sentinel is sent as its model default, and one with no default in the model is
/// refused, since a save leaves it out for the store to fill.
/// </summary>
[Trait("Category", "Unit")]
public class ArrayInsertColumnTests
{
    [Fact]
    public void A_store_generated_column_with_no_default_in_the_model_is_refused()
    {
        using var ctx = new ProbeContext();
        var entry = ctx.Add(new Probe { Id = Guid.CreateVersion7() });

        var read = () => ColumnOf(entry.Metadata.FindProperty(nameof(Probe.Generated))!).ValueOf(entry);

        read.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_store_generated_column_with_a_default_in_the_model_is_sent_its_default()
    {
        using var ctx = new ProbeContext();
        var entry = ctx.Add(new Probe { Id = Guid.CreateVersion7() });

        ColumnOf(entry.Metadata.FindProperty(nameof(Probe.Defaulted))!).ValueOf(entry).Should().Be(7);
    }

    private static ArrayInsertExtensions.Column ColumnOf(Microsoft.EntityFrameworkCore.Metadata.IProperty property) =>
        new(property, $"\"{property.Name}\"", "integer[]", null, typeof(int?));

    private sealed class Probe
    {
        public Guid Id { get; set; }

        public int Generated { get; set; }

        public int Defaulted { get; set; }
    }

    private sealed class ProbeContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql("Host=unused");

        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Probe>(probe =>
            {
                probe.Property(p => p.Generated).ValueGeneratedOnAdd();
                probe.Property(p => p.Defaulted).HasDefaultValue(7);
            });
    }
}
