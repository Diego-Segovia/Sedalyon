namespace Sedalyon.Services
{
    /// <summary>Where the embedded Copilot page is, as shown by the status bar's Copilot indicator.</summary>
    public enum CopilotState
    {
        /// <summary>The Copilot window has not started loading yet.</summary>
        Starting,
        /// <summary>The Copilot page is loading, or its chat box has not appeared yet.</summary>
        Loading,
        /// <summary>On a Microsoft sign-in page; /copilot shows it.</summary>
        SigningIn,
        /// <summary>The chat box is on the page and no prompt is running: prompts can be sent.</summary>
        Ready,
        /// <summary>A prompt is being sent or answered.</summary>
        Busy,
        /// <summary>The page failed to load or the chat box never appeared; the detail says why.</summary>
        Unavailable,
    }

    public interface ICopilotService : IAsyncDisposable
    {
        CopilotState State { get; }

        /// <summary>Why the state is what it is, for Unavailable; otherwise usually null.</summary>
        string? StateDetail { get; }

        /// <summary>Raised on the UI thread whenever <see cref="State"/> or <see cref="StateDetail"/> changes.</summary>
        event Action<CopilotState, string?>? StateChanged;

        /// <summary>The current chat's model as its picker shows it ("Auto"), or null until it has been seen.</summary>
        string? CurrentModel { get; }

        /// <summary>
        /// Raised on the UI thread when the model picker's label changes or another chat is opened
        /// (chatChanged), which may come with a different model.
        /// </summary>
        event Action<string?, bool>? ModelChanged;

        /// <summary>The picker's options as last read by <see cref="GetModelsAsync"/>; empty before that.</summary>
        IReadOnlyList<Sedalyon.Core.Copilot.CopilotModel> KnownModels { get; }

        /// <summary>Opens Copilot's model picker, reads its options, and closes it again.</summary>
        Task<IReadOnlyList<Sedalyon.Core.Copilot.CopilotModel>> GetModelsAsync(CancellationToken cancellationToken = default);

        /// <summary>Picks <paramref name="model"/> in Copilot's model picker for the current chat and checks it took.</summary>
        Task SelectModelAsync(Sedalyon.Core.Copilot.CopilotModel model, CancellationToken cancellationToken = default);

        /// <param name="onStatus">Progress for the busy indicator, e.g. "Copilot is writing a reply".</param>
        Task<string> SendPromptAsync(
        string prompt,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default);
    }
}
