namespace Nocturne.Connectors.FreeStyle.Models;

/// <summary>The people a LibreLinkUp account follows.</summary>
internal class LibreConnectionsResponse
{
    public required LibreUserConnection?[] Data { get; set; }
}

internal class LibreUserConnection
{
    public required string PatientId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}
