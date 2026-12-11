namespace Nocturne.Core.Models.V4;

/// <summary>A record that carries the <see cref="TreatmentInsulinContext"/> of the insulin it delivered.</summary>
public interface IInsulinContextHolder
{
    TreatmentInsulinContext? InsulinContext { get; set; }
}
