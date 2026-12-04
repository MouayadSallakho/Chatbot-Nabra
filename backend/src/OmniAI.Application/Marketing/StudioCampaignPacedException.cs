namespace OmniAI.Application.Marketing;

public sealed class StudioCampaignPacedException : Exception
{
    public int RetryAfterSeconds { get; } = 1;
    public StudioCampaignPacedException() { }
    public StudioCampaignPacedException(string message) : base(message) { }
    public StudioCampaignPacedException(string message, Exception innerException) : base(message, innerException) { }
    public StudioCampaignPacedException(int seconds) : base("The next bulk page is waiting for its workspace dispatch interval.")
    {
        RetryAfterSeconds = Math.Max(1, seconds);
    }
}
