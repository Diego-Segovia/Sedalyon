namespace Sedalyon.Services
{
    public enum CopilotState
    {
        Starting,
        Loading,
        SigningIn,
        Ready,
        Busy,
        Unavailable,
    }

    public interface ICopilotService : IAsyncDisposable
    {
        CopilotState State { get; }

        /// <summary>Set for Unavailable.</summary>
        string? StateDetail { get; }

        event Action<CopilotState, string?>? StateChanged;

        /// <summary>Null until the picker has been seen.</summary>
        string? CurrentModel { get; }

        /// <summary>The bool is true when another chat was opened.</summary>
        event Action<string?, bool>? ModelChanged;

        IReadOnlyList<Sedalyon.Core.Copilot.CopilotModel> KnownModels { get; }

        Task<IReadOnlyList<Sedalyon.Core.Copilot.CopilotModel>> GetModelsAsync(CancellationToken cancellationToken = default);

        Task SelectModelAsync(Sedalyon.Core.Copilot.CopilotModel model, CancellationToken cancellationToken = default);

        Task<string> SendPromptAsync(
        string prompt,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default);
    }
}
