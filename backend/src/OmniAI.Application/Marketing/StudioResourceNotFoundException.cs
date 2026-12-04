namespace OmniAI.Application.Marketing;

/// <summary>A tenant-scoped campaign or customer could not be found.</summary>
public sealed class StudioResourceNotFoundException : Exception
{
    public StudioResourceNotFoundException() { }
    public StudioResourceNotFoundException(string message) : base(message) { }
    public StudioResourceNotFoundException(string message, Exception innerException) : base(message, innerException) { }
}
