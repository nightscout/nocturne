namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A member the request read lost, while the write waited on their lock, the access it relied on: a
/// credential's maker was removed, or a keeper's direct reason was removed or given an end. The write's
/// unit is not committed, so nothing is stored, and the endpoint answers it as it answers a caller who
/// may not make the write.
/// </summary>
public sealed class MemberAccessChangedException : Exception;
