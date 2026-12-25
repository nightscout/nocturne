namespace Nocturne.Core.Models;

/// <summary>
/// A request whose values the code refuses on purpose, such as a missing threshold or a role name
/// already taken. Its message is written for the person making the request, and the API's refusal
/// filter answers it as a 400. It derives from <see cref="Exception"/> alone, so a catch of a framework
/// exception never takes it by accident, and any other exception is a defect and answers no text.
/// </summary>
public class InputRefusedException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// A request the current state refuses, such as a test with no starter alert on or an install id
/// another member holds. Its message is written for the person making the request, and the API's
/// refusal filter answers it as a 409. It derives from <see cref="Exception"/> alone, as
/// <see cref="InputRefusedException"/> does.
/// </summary>
public class ConflictRefusedException(string message) : Exception(message);
