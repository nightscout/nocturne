using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>A stored record of a correlation group.</summary>
/// <param name="Record">The record.</param>
/// <param name="IsCopy">Whether reads show another source's copy in its place.</param>
public sealed record CorrelatedRecord<TRecord>(TRecord Record, bool IsCopy) where TRecord : IV4Record;
