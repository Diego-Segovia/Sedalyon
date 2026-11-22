namespace Sedalyon.Services
{
    public interface ICopilotService : IAsyncDisposable
    {
        Task<string> SendPromptAsync(
        string prompt,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default);
    }
}
