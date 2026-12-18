namespace Nocturne.Core.Contracts.SetupHub;

/// <summary>
/// A setup request the tenant's state refuses, such as a test with no starter alert on. Its message
/// is written for the person setting up, and a setup controller answers it as a 409 by the
/// API's setup refusal filter.
/// </summary>
public sealed class SetupConflictException(string message) : Exception(message);

/// <summary>
/// A setup request whose values the service refuses, such as a missing threshold. Its message is
/// written for the person setting up, and a setup controller answers it as a 400 by the
/// API's setup refusal filter.
/// </summary>
public sealed class SetupInputException(string message) : Exception(message);
