using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Core.Changes;
using Sedalyon.Core.Context;
using Sedalyon.Core.Copilot;
using Sedalyon.Core.Protocol;
using Sedalyon.Core.Workspace;
using Sedalyon.Services;
using System.Text;
using System.Text.Json;

namespace Sedalyon.Bridge
{
    public sealed class WebMessageRouter(
        ICopilotService copilotService,
        SolutionWorkspaceService workspace,
        DispatcherQueue dispatcher,
        Action onOpenCopilotWindow,
        Func<bool, string?, Task<string?>> pickSolutionPathAsync)
    {
        private CoreWebView2? _webView;
        private string? _lastMarkdown;

        private readonly ChangeSetService _changes = new(
            workspace, workspace, new SnapshotStore(Path.Combine(SedalyonSettings.DataRoot, "snapshots")));
        private readonly SedalyonSettings _settings = SedalyonSettings.Load();
        private ChangeSet? _pending;
        // Kept even if nothing in it staged: /retry reports its failures.
        private ChangeSet? _lastStaged;
        // Set by /retry: the next reply's blocks are staged onto this set instead of replacing it.
        private ChangeSet? _stageOnto;
        // Queries, not texts: they are looked up again when the prompt is sent, so an apply in between is seen.
        private readonly List<ContextEntry> _context = [];

        private sealed record ContextEntry(string Query, string Label, int Chars);

        public void Attach(CoreWebView2 webView)
        {
            _webView = webView;
            _webView.WebMessageReceived += OnWebMessageReceived;
            copilotService.StateChanged += (state, _) =>
            {
                PostCopilotState();
                if (state == CopilotState.Ready)
                    ApplyDefaultModelOnce();
            };
            copilotService.ModelChanged += (model, chatChanged) =>
            {
                PostModel();
                if (chatChanged)
                    PostMessage(new { type = "status", text = $"Switched chat · model {model ?? "unknown"}" });
            };
        }

        private void PostModel() => PostMessage(new { type = "model", model = copilotService.CurrentModel });

        private async Task HandleModelCommandAsync(string argument)
        {
            if (string.IsNullOrWhiteSpace(argument))
            {
                BeginBusy("Reading Copilot's model list");
                IReadOnlyList<CopilotModel> models;
                try
                {
                    models = await copilotService.GetModelsAsync();
                }
                finally
                {
                    EndBusy();
                }

                StringBuilder md = new();
                md.Append($"Current model: **{copilotService.CurrentModel ?? models.FirstOrDefault(m => m.IsCurrent)?.Name ?? "unknown"}**\n\n");
                for (int i = 0; i < models.Count; i++)
                {
                    CopilotModel m = models[i];
                    md.Append($"{i + 1}. {(m.IsCurrent ? $"**{m.Name}** (current)" : m.Name)}");
                    if (m.Description is not null)
                        md.Append($": {m.Description}");
                    md.Append('\n');
                }
                md.Append("\nSwitch with `/model NAME` or `/model NUMBER`, e.g. `/model think`. It applies to the current chat.");
                PostMessage(new { type = "reply", markdown = md.ToString() });
                return;
            }

            IReadOnlyList<CopilotModel> known = copilotService.KnownModels;
            CopilotModel? target = CopilotModelMatcher.Match(known, argument, out string? error);
            if (target is null)
            {
                // Not read yet, or read before Copilot's list changed: read the picker, then match again.
                BeginBusy("Reading Copilot's model list");
                try
                {
                    known = await copilotService.GetModelsAsync();
                }
                finally
                {
                    EndBusy();
                }
                target = CopilotModelMatcher.Match(known, argument, out error);
            }

            if (target is null)
            {
                PostMessage(new { type = "reply", text = error ?? "No such model." });
                return;
            }

            if (string.Equals(copilotService.CurrentModel, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                PostMessage(new { type = "reply", text = $"Copilot is already using {target.Name}.{RememberModel(target)}" });
                return;
            }

            BeginBusy($"Switching Copilot to {target.Name}");
            try
            {
                await copilotService.SelectModelAsync(target);
            }
            finally
            {
                EndBusy();
            }
            PostMessage(new { type = "reply", text = $"Copilot now uses {target.Name} for this chat.{RememberModel(target)}" });
        }

        private string RememberModel(CopilotModel model)
        {
            if (!_settings.AutoSetModel)
                return "";
            if (_settings.DefaultModel?.Id != model.Id || _settings.DefaultModel.Name != model.Name)
            {
                _settings.DefaultModel = new SavedModel(model.Id, model.Name);
                SaveSettings();
            }
            return $" Saved as your default model: Sedalyon selects it when it starts (/settings autosetmodel off to stop).";
        }

        private bool _defaultModelApplied;

        // Once per run only: an existing chat keeps the model it was started with.
        private async void ApplyDefaultModelOnce()
        {
            if (_defaultModelApplied || copilotService.State != CopilotState.Ready)
                return;
            _defaultModelApplied = true;

            SavedModel? saved = _settings.DefaultModel;
            if (!_settings.AutoSetModel || saved is null)
                return;

            try
            {
                // The page's watcher may not have reported yet; give it a moment so a no-op is quiet.
                await Task.Delay(1000);
                if (string.Equals(copilotService.CurrentModel, saved.Name, StringComparison.OrdinalIgnoreCase))
                {
                    PostMessage(new { type = "status", text = $"Default model {saved.Name} already selected" });
                    return;
                }

                BeginBusy($"Selecting your default Copilot model, {saved.Name}");
                try
                {
                    IReadOnlyList<CopilotModel> models = await copilotService.GetModelsAsync();
                    CopilotModel? target = models.FirstOrDefault(m => m.Id == saved.Id)
                        ?? models.FirstOrDefault(m => string.Equals(m.Name, saved.Name, StringComparison.OrdinalIgnoreCase));
                    if (target is null)
                    {
                        PostMessage(new
                        {
                            type = "reply",
                            text = $"[Warning] Your default model {saved.Name} is no longer in Copilot's list ({string.Join(", ", models.Select(m => m.Name))}). Pick another with /model."
                        });
                        return;
                    }
                    if (!target.IsCurrent)
                        await copilotService.SelectModelAsync(target);
                }
                finally
                {
                    EndBusy();
                }
                PostMessage(new { type = "status", text = $"Selected your default model, {saved.Name}" });
            }
            catch (Exception ex)
            {
                PostMessage(new { type = "reply", text = $"[Warning] Could not select your default model {saved.Name}: {ex.Message}" });
            }
        }

        private void PostCopilotState() => PostMessage(new
        {
            type = "copilot",
            state = JsonNamingPolicy.CamelCase.ConvertName(copilotService.State.ToString()),
            detail = copilotService.StateDetail
        });

        /// <param name="state">none, loading, ready or error.</param>
        private void PostSolutionState(string state, string? text = null) => PostMessage(new { type = "solution", state, text });

        private void PostSolutionState()
        {
            if (workspace.IsLoaded)
                PostSolutionState("ready", Path.GetFileName(workspace.SolutionPath));
            else
                PostSolutionState("none");
        }

        private void BeginBusy(string text) => PostMessage(new { type = "busy", value = true, text });

        private void Progress(string text) => PostMessage(new { type = "progress", text });

        private void EndBusy() => PostMessage(new { type = "busy", value = false });

        private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(args.WebMessageAsJson);
                JsonElement root = doc.RootElement;

                if (!root.TryGetProperty("type", out JsonElement typeProp))
                    return;

                // Sent by app.js once its message listener is up: anything posted earlier would be lost.
                if (typeProp.GetString() == "ready")
                {
                    await OnPageReadyAsync();
                    return;
                }

                if (typeProp.GetString() == "prompt" &&
                    root.TryGetProperty("text", out JsonElement textProp))
                {
                    string prompt = (textProp.GetString() ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(prompt))
                        return;

                    if (prompt.StartsWith('/'))
                    {
                        await HandleCommandAsync(prompt);
                        return;
                    }

                    await HandleUserPromptAsync(prompt);
                }
            }
            catch (Exception ex)
            {
                EndBusy();
                PostMessage(new { type = "reply", text = $"[Error] {ex.Message}" });
                PostMessage(new { type = "status", text = "The last command failed; see the transcript" });
            }
        }

        private async Task HandleCommandAsync(string commandLine)
        {
            string[] parts = commandLine.Split(' ', 2, StringSplitOptions.TrimEntries);
            string command = parts[0].ToLowerInvariant();
            string argument = parts.Length > 1 ? parts[1] : string.Empty;

            switch (command)
            {
                case "/copilot":
                    dispatcher.TryEnqueue(() => onOpenCopilotWindow());
                    PostMessage(new { type = "status", text = "Opened M365 Copilot window" });
                    break;

                case "/contract" when argument.Equals("show", StringComparison.OrdinalIgnoreCase):
                    PostMessage(new
                    {
                        type = "reply",
                        markdown = "Paste this into Copilot's Custom Instructions if memory is disabled in your tenant:\n\n````text\n"
                            + SedalyonContract.Text + "\n````"
                    });
                    break;

                case "/contract":
                    await SendContractAsync();
                    break;

                case "/raw":
                    PostRawReply();
                    break;

                case "/sln":
                    await LoadSolutionAsync(argument);
                    break;

                case "/diff":
                    PostDiff();
                    break;

                case "/approve":
                case "/reject":
                    SetApproval(argument, approve: command == "/approve");
                    break;

                case "/apply":
                    ApplyPending(auto: false);
                    break;

                case "/undo":
                case "/redo":
                    UndoOrRedo(redo: command == "/redo", force: argument.Equals("force", StringComparison.OrdinalIgnoreCase));
                    break;

                case "/settings":
                    UpdateSettings(argument);
                    break;

                case "/retry":
                    await RetryFailedAsync();
                    break;

                case "/model":
                    await HandleModelCommandAsync(argument);
                    break;

                case "/context":
                    await HandleContextCommandAsync(argument);
                    break;

                default:
                    PostMessage(new { type = "reply", text = $"{command} is not implemented yet." });
                    break;
            }
        }

        private async Task SendContractAsync()
        {
            string markdown = await SendToCopilotAsync(SedalyonContract.Text, $"Teaching Copilot the Sedalyon contract v{SedalyonContract.Version}");
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            // The handshake sample targets a demo file: report it, never stage it.
            await PostEditSummaryAsync(parsed, stage: false);
            PostMessage(new
            {
                type = "status",
                text = SedalyonContract.IsHandshakeValid(parsed)
                    ? $"Contract v{SedalyonContract.Version} accepted"
                    : $"Contract handshake failed: expected a v{SedalyonContract.Version} merge sample for a .cs file and a replace sample for a .xaml file. Try /contract again or /contract show."
            });
        }

        private async Task HandleContextCommandAsync(string argument)
        {
            string[] words = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string verb = words.Length > 0 ? words[0].ToLowerInvariant() : "";

            if (verb == "")
            {
                PostContextList();
                return;
            }

            if (verb == "clear")
            {
                _context.Clear();
                PostContextState();
                PostMessage(new { type = "reply", text = "Context cleared." });
                return;
            }

            if (verb == "remove")
            {
                string target = words.Length > 1 ? words[1] : "";
                int index = int.TryParse(target, out int n) ? n - 1
                    : _context.FindIndex(c => c.Query.Equals(target, StringComparison.OrdinalIgnoreCase) || c.Label.Equals(target, StringComparison.OrdinalIgnoreCase));
                if (index < 0 || index >= _context.Count)
                {
                    PostMessage(new { type = "reply", text = $"No attached context matches \"{target}\". /context lists them." });
                    return;
                }
                ContextEntry removed = _context[index];
                _context.RemoveAt(index);
                PostContextState();
                PostMessage(new { type = "reply", text = $"Removed {removed.Label} from the context." });
                return;
            }

            if (!workspace.IsLoaded)
            {
                PostMessage(new { type = "reply", text = "Load a solution with /sln first: /context looks code up in it." });
                return;
            }

            List<string> added = [];
            foreach (string query in argument.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
            {
                ContextLookup lookup = await Task.Run(() => workspace.FindContextAsync(query));
                if (lookup.Error is not null)
                {
                    PostMessage(new { type = "reply", text = $"[Error] {lookup.Error}" });
                    continue;
                }
                if (_context.Any(c => c.Label.Equals(lookup.Label, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _context.Add(new ContextEntry(query, lookup.Label, lookup.Chars));
                added.Add($"{lookup.Label} ({string.Join(", ", lookup.Files.Select(f => f.RelativePath))}, {lookup.Chars:N0} chars)");
            }

            PostContextState();
            if (added.Count > 0)
            {
                PostMessage(new
                {
                    type = "reply",
                    text = $"Attached to your next prompt: {string.Join("; ", added)}." + await BudgetNoteAsync()
                });
            }
        }

        private async Task<string> BudgetNoteAsync()
        {
            (List<ContextFile>? files, _) = await LookUpContextAsync();
            if (files is null)
                return "";
            ContextPromptResult trial = ContextPrompt.Build("", files, _settings.ContextBudget);
            if (trial.Error is not null)
                return $" It is over the {_settings.ContextBudget:N0}-character limit even with method bodies left out: /context remove something, or raise /settings contextbudget.";
            if (trial.Stripped.Count > 0)
                return $" To fit the {_settings.ContextBudget:N0}-character limit, method bodies in {string.Join(", ", trial.Stripped)} will be left out.";
            return "";
        }

        private async Task<(List<ContextFile>? Files, string? Error)> LookUpContextAsync()
        {
            List<ContextFile> files = [];
            foreach (ContextEntry entry in _context)
            {
                ContextLookup lookup = await Task.Run(() => workspace.FindContextAsync(entry.Query));
                if (lookup.Error is not null)
                    return (null, $"/context {entry.Query}: {lookup.Error}");
                files.AddRange(lookup.Files);
            }
            return (files, null);
        }

        private void PostContextList()
        {
            if (_context.Count == 0)
            {
                PostMessage(new { type = "reply", text = "No context attached. /context FILE, TYPE or TYPE.MEMBER attaches current code to your next prompt." });
                return;
            }
            StringBuilder md = new("Attached to your next prompt:\n\n");
            for (int i = 0; i < _context.Count; i++)
                md.Append($"{i + 1}. {_context[i].Label} ({_context[i].Chars:N0} chars)\n");
            md.Append($"\nLimit: {_settings.ContextBudget:N0} characters with your prompt. `/context remove N` or `/context clear` to change it.");
            PostMessage(new { type = "reply", markdown = md.ToString() });
        }

        private void PostContextState() => PostMessage(new
        {
            type = "context",
            items = _context.Select(c => new { label = c.Label, chars = c.Chars }),
            budget = _settings.ContextBudget
        });

        private async Task HandleUserPromptAsync(string prompt)
        {
            if (_context.Count == 0)
            {
                await HandlePromptAsync(prompt);
                return;
            }
            if (!workspace.IsLoaded)
            {
                PostMessage(new { type = "reply", text = "The attached context needs the solution: load it with /sln, or /context clear to send without it." });
                return;
            }

            BeginBusy($"Reading {_context.Count} context item(s) from the solution");
            (List<ContextFile>? files, string? error) lookup;
            try
            {
                lookup = await LookUpContextAsync();
            }
            finally
            {
                EndBusy();
            }
            if (lookup.files is null)
            {
                PostMessage(new { type = "reply", text = $"[Error] {lookup.error} Nothing was sent; fix or remove it with /context remove." });
                return;
            }

            ContextPromptResult built = ContextPrompt.Build(prompt, lookup.files, _settings.ContextBudget);
            if (built.Prompt is null)
            {
                PostMessage(new { type = "reply", text = $"[Error] {built.Error} Nothing was sent." });
                return;
            }
            foreach (string warning in built.Warnings)
                PostMessage(new { type = "reply", text = $"[Warning] {warning}" });
            if (built.Stripped.Count > 0)
                PostMessage(new { type = "reply", text = $"Method bodies left out of {string.Join(", ", built.Stripped)} to fit the {_settings.ContextBudget:N0}-character limit." });

            await HandlePromptAsync(built.Prompt, $"Sending your prompt to Copilot with {_context.Count} context item(s)");
            _context.Clear();
            PostContextState();
        }

        private async Task HandlePromptAsync(string prompt, string busyText = "Sending your prompt to Copilot")
        {
            string markdown = await SendToCopilotAsync(prompt, busyText);
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            await PostEditSummaryAsync(parsed, stage: true);
        }

        private bool _startupDone;

        // On a page reload the transcript is gone but the app state is not: only the indicators are re-sent.
        private async Task OnPageReadyAsync()
        {
            PostCopilotState();
            PostModel();
            PostSolutionState();
            PostContextState();
            if (_startupDone)
                return;
            _startupDone = true;

            if (_settings.LoadError is not null)
                PostMessage(new { type = "reply", text = $"[Warning] {_settings.LoadError}" });

            string? saved = _settings.SolutionPath;
            if (string.IsNullOrWhiteSpace(saved))
            {
                PostMessage(new { type = "status", text = "/sln to pick a solution" });
                return;
            }

            if (!File.Exists(saved) && !Directory.Exists(saved))
            {
                PostMessage(new { type = "reply", text = $"The saved solution {saved} no longer exists. Use /sln to pick another." });
                PostMessage(new { type = "status", text = "/sln to pick a solution" });
                return;
            }

            PostMessage(new { type = "reply", text = $"Reopening {saved}… (use /sln to switch solutions)" });
            await LoadSolutionAsync(saved);
        }

        private async Task LoadSolutionAsync(string argument)
        {
            // "/sln" opens a file dialog, "/sln folder" a folder dialog; anything else is a path.
            bool pickFolder = argument.Equals("folder", StringComparison.OrdinalIgnoreCase);
            if (pickFolder || string.IsNullOrWhiteSpace(argument))
            {
                // Must run on the UI thread, which this handler is on until its first Task.Run.
                string? picked = await pickSolutionPathAsync(pickFolder, workspace.RootDirectory);
                if (picked is null)
                {
                    PostMessage(new { type = "status", text = "No solution selected" });
                    return;
                }
                argument = picked;
            }

            string name = Path.GetFileName(argument.TrimEnd('\\', '/'));
            BeginBusy($"Loading {name} into Roslyn");
            PostSolutionState("loading", name);
            PostMessage(new { type = "status", text = "" });
            SolutionLoadResult result;
            try
            {
                Progress<string> progress = new(step => Progress($"Loading {name}: {step}"));
                // Off the UI thread: evaluation is out of process, but parsing the results is not.
                result = await Task.Run(() => workspace.OpenAsync(argument, progress));
            }
            finally
            {
                EndBusy();
            }

            if (!result.Success)
            {
                PostMessage(new { type = "reply", text = $"[Error] Could not load solution: {result.Error}" });
                if (workspace.IsLoaded)
                {
                    PostSolutionState(); // the previous solution is still loaded
                    PostMessage(new { type = "status", text = $"{name} did not load; still using the previous solution" });
                }
                else
                {
                    PostSolutionState("error", $"{name} did not load");
                }
                return;
            }

            // MSBuildWorkspace reports WinUI's generated obj\*.g.cs files twice; that is noise, not a problem.
            List<string> shown = [.. result.Diagnostics.Where(d => !d.Contains("Duplicate source file", StringComparison.Ordinal))];
            int hidden = result.Diagnostics.Count - shown.Count;

            StringBuilder md = new();
            md.Append($"Loaded **{Path.GetFileName(result.SolutionPath)}** in {result.Elapsed.TotalSeconds:F1}s: ")
              .Append($"{result.Projects.Count} projects, {result.DocumentCount} C# files.\n\n");
            foreach (string project in result.Projects)
                md.Append($"- {project}\n");
            if (shown.Count > 0)
            {
                md.Append($"\nWorkspace diagnostics ({shown.Count}):\n\n");
                foreach (string d in shown.Take(8))
                    md.Append($"- {d}\n");
                if (shown.Count > 8)
                    md.Append($"- …and {shown.Count - 8} more\n");
            }
            if (hidden > 0)
                md.Append($"\n({hidden} duplicate generated-file warnings hidden.)\n");

            PostMessage(new { type = "reply", markdown = md.ToString() });
            PostSolutionState();

            if (!string.Equals(_settings.SolutionPath, result.SolutionPath, StringComparison.OrdinalIgnoreCase))
            {
                _settings.SolutionPath = result.SolutionPath;
                SaveSettings();
            }
        }

        private void SaveSettings()
        {
            try
            {
                _settings.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PostMessage(new { type = "reply", text = $"[Warning] Could not save settings to {SedalyonSettings.FilePath}: {ex.Message}" });
            }
        }

        private async Task<string> SendToCopilotAsync(string prompt, string busyText)
        {
            BeginBusy(busyText);
            PostMessage(new { type = "status", text = "" });
            try
            {
                _lastMarkdown = await copilotService.SendPromptAsync(prompt, onStatus: Progress);
                return _lastMarkdown;
            }
            finally
            {
                EndBusy();
            }
        }

        private void PostRawReply()
        {
            if (_lastMarkdown is null)
            {
                PostMessage(new { type = "reply", text = "No Copilot reply yet." });
                return;
            }

            // Use a fence longer than any backtick run in the reply so it cannot close early.
            int longestRun = System.Text.RegularExpressions.Regex.Matches(_lastMarkdown, "`+")
                .Select(m => m.Length).DefaultIfEmpty(0).Max();
            string fence = new('`', Math.Max(3, longestRun + 1));

            PostMessage(new { type = "reply", markdown = $"Raw markdown of the last reply:\n\n{fence}text\n{_lastMarkdown}\n{fence}" });
        }

        private async Task PostEditSummaryAsync(EditBlockParseResult parsed, bool stage)
        {
            bool hasApplicable = parsed.Blocks.Any(b => b.Op != EditOp.Context);
            ChangeSet? set = null;

            if (stage && hasApplicable && workspace.IsLoaded)
            {
                int count = parsed.Blocks.Count(b => b.Op != EditOp.Context);
                BeginBusy($"Staging {count} edit block(s) and compile-checking {Path.GetFileName(workspace.SolutionPath)}");
                try
                {
                    ChangeSet? onto = _stageOnto;
                    set = await Task.Run(() => _changes.StageAsync(parsed.Blocks, onto));
                    _lastStaged = set;
                }
                catch (Exception ex)
                {
                    PostMessage(new { type = "reply", text = $"[Error] Staging failed: {ex.Message}" });
                }
                finally
                {
                    EndBusy();
                }
            }

            if (parsed.Blocks.Count > 0 || parsed.Problems.Count > 0)
            {
                var blocks = parsed.Blocks.Select(b =>
                {
                    BlockOutcome? outcome = set?.Blocks.FirstOrDefault(o => ReferenceEquals(o.Block, b));
                    return new
                    {
                        file = outcome?.File ?? b.FilePath,
                        op = b.Op.ToString().ToLowerInvariant(),
                        language = b.Language,
                        line = b.Line,
                        state = outcome is null ? null : outcome.Success ? "ok" : "failed",
                        details = outcome?.Details ?? []
                    };
                });
                PostMessage(new { type = "edits", blocks, problems = parsed.Problems });
            }

            if (stage && hasApplicable && !workspace.IsLoaded)
                PostMessage(new { type = "status", text = "Load a solution with /sln to stage and apply these edits." });

            string retryHint = set?.Blocks.Any(b => !b.Success) == true ? " · /retry to have Copilot fix the failed blocks" : "";

            if (set is not null && set.Files.Count > 0)
            {
                bool replacing = !ReferenceEquals(_pending, set) && _pending?.Pending.Any(f => f.Approved) == true;
                _pending = set;

                if (_settings.AutoApply && set.IsClean)
                {
                    ApplyPending(auto: true);
                }
                else
                {
                    PostDiff();
                    int ready = set.Files.Count(f => f.Approved);
                    PostMessage(new
                    {
                        type = "status",
                        text = $"{set.Files.Count} file(s) staged, {ready} approved"
                            + (replacing ? " (earlier unapplied changes dropped)" : "")
                            + " · /apply to write" + retryHint
                    });
                }
                return;
            }

            if (set is not null)
                PostMessage(new { type = "status", text = set.Blocks.All(b => b.Success)
                    ? "Edits match the files already · nothing to apply"
                    : "No edits staged: see the failures above" + retryHint });

            if (parsed.HasVisibleTags)
            {
                PostMessage(new
                {
                    type = "status",
                    text = "Copilot wrote Sedalyon tags in a visible form. Run /contract to re-send the contract."
                });
            }
            else if (parsed.HasContractDrift)
            {
                PostMessage(new
                {
                    type = "status",
                    text = "Copilot replied without valid Sedalyon tags. Run /contract to re-send the contract."
                });
            }
        }

        private void PostDiff()
        {
            if (_pending is null || _pending.Files.Count == 0)
            {
                PostMessage(new { type = "reply", text = "Nothing staged. Edits from Copilot's next reply are staged once a solution is loaded (/sln)." });
                return;
            }

            PostMessage(new
            {
                type = "diff",
                compileChecked = _pending.CompileChecked,
                otherErrors = _pending.OtherCompileErrors,
                files = _pending.Files.Select(f =>
                {
                    UnifiedDiff.Result d = UnifiedDiff.Create(f.OriginalText, f.NewText, f.RelativePath);
                    return new
                    {
                        file = f.RelativePath,
                        isNew = f.IsNew,
                        approved = f.Approved,
                        applied = f.Applied,
                        added = d.Added,
                        removed = d.Removed,
                        diff = d.Text,
                        details = f.Details,
                        warnings = f.Warnings,
                        errors = f.CompileErrors
                    };
                })
            });
        }

        // The answer is staged onto the existing change set, so blocks that already staged are kept.
        private async Task RetryFailedAsync()
        {
            if (_lastStaged is null || !workspace.IsLoaded)
            {
                PostMessage(new { type = "reply", text = "Nothing to retry: no staged reply yet." });
                return;
            }

            string? prompt = RetryPrompt.Build(_lastStaged, relative =>
            {
                string full = workspace.ToFullPath(relative);
                return File.Exists(full) ? DiskText.Read(full).Text : null;
            });
            if (prompt is null)
            {
                PostMessage(new { type = "reply", text = "Nothing to retry: every block in the last reply staged." });
                return;
            }

            int failed = _lastStaged.Blocks.Count(b => !b.Success);
            PostMessage(new { type = "reply", text = $"Asking Copilot to resend {failed} failed block(s), with the current file content attached ({prompt.Length:N0} chars)…" });

            _stageOnto = _lastStaged;
            try
            {
                await HandlePromptAsync(prompt, $"Asking Copilot to fix {failed} failed block(s)");
            }
            finally
            {
                _stageOnto = null;
            }
        }

        private void SetApproval(string argument, bool approve)
        {
            if (_pending is null)
            {
                PostMessage(new { type = "reply", text = "Nothing staged." });
                return;
            }

            List<FileChange> targets = argument is "" or "all"
                ? [.. _pending.Pending]
                : _pending.Find(argument) is FileChange match ? [match] : [];
            if (targets.Count == 0)
            {
                PostMessage(new { type = "reply", text = $"No staged file matches '{argument}'." });
                return;
            }

            foreach (FileChange f in targets.Where(f => !f.Applied))
            {
                f.Approved = approve;
                PostMessage(new { type = "filestate", file = f.RelativePath, approved = f.Approved, applied = f.Applied });
            }
            int ready = _pending.Pending.Count(f => f.Approved);
            PostMessage(new { type = "status", text = $"{ready} of {_pending.Pending.Count()} pending file(s) approved · /apply to write" });
        }

        private void ApplyPending(bool auto)
        {
            if (_pending is null || !_pending.Pending.Any())
            {
                PostMessage(new { type = "reply", text = "Nothing staged to apply." });
                return;
            }

            ApplyResult result;
            try
            {
                result = _changes.Apply(_pending);
            }
            catch (Exception ex)
            {
                PostMessage(new { type = "reply", text = $"[Error] Apply failed: {ex.Message}. Files written before the error can be restored with /undo." });
                return;
            }

            StringBuilder sb = new();
            if (result.Written.Count == 0)
            {
                sb.Append("Nothing was written: no approved files.");
            }
            else
            {
                sb.Append(auto ? "Auto-applied" : "Wrote").Append($" {result.Written.Count} file(s); /undo restores them:\n");
                foreach (string f in result.Written)
                    sb.Append($"  {f}\n");
            }
            foreach (string s in result.Skipped)
                sb.Append($"skipped {s}\n");
            int held = _pending.Pending.Count(f => !f.Approved);
            if (held > 0)
                sb.Append($"{held} file(s) not approved stay staged; /approve <file> then /apply to write them.\n");

            foreach (string f in result.Written)
                PostMessage(new { type = "filestate", file = f, approved = true, applied = true });
            PostMessage(new { type = "reply", text = sb.ToString().TrimEnd() });
            PostMessage(new
            {
                type = "status",
                text = result.Written.Count > 0 ? $"Applied {result.Written.Count} file(s) · /undo to revert" : "Nothing applied"
            });
        }

        private void UndoOrRedo(bool redo, bool force)
        {
            UndoResult result;
            try
            {
                result = redo ? _changes.Redo(force) : _changes.Undo(force);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PostMessage(new { type = "reply", text = $"[Error] {(redo ? "Redo" : "Undo")} failed: {ex.Message}" });
                return;
            }

            string root = workspace.RootDirectory ?? "";
            string Rel(string p) => root.Length > 0 ? Path.GetRelativePath(root, p).Replace('\\', '/') : p;

            StringBuilder sb = new();
            if (!result.Success)
            {
                sb.Append(result.Error);
                foreach (string c in result.Conflicts)
                    sb.Append($"\n  {Rel(c)}");
            }
            else
            {
                sb.Append(redo ? "Re-applied the last undone change." : "Undid the last apply.");
                foreach (string r in result.Restored)
                    sb.Append($"\n  {(redo ? "re-applied" : "restored")} {Rel(r)}");
                foreach (string d in result.Deleted)
                    sb.Append($"\n  deleted  {Rel(d)}{(redo ? "" : " (it was new)")}");
                if (result.Conflicts.Count > 0)
                    sb.Append($"\nOverwrote {result.Conflicts.Count} file(s) edited in between.");

                int undos = _changes.Snapshots.Count, redos = _changes.Snapshots.RedoCount;
                if (undos > 0)
                    sb.Append($"\n/undo: {undos} apply(s) can be undone.");
                if (redos > 0)
                    sb.Append($"\n/redo: {redos} undo(s) can be re-applied.");
            }

            PostMessage(new { type = "reply", text = sb.ToString() });
            PostMessage(new
            {
                type = "status",
                text = !result.Success ? $"{(redo ? "Redo" : "Undo")} not done"
                    : redo ? "Redo complete · /undo to revert"
                    : "Undo complete · /redo to re-apply"
            });
        }

        private void UpdateSettings(string argument)
        {
            string[] parts = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string key = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            string value = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";

            if (key == "autoapply" && value is "on" or "off")
            {
                _settings.AutoApply = value == "on";
                SaveSettings();
            }
            else if (key == "solution" && value is "clear" or "none")
            {
                _settings.SolutionPath = null;
                SaveSettings();
            }
            else if (key == "contextbudget" && int.TryParse(value.Replace(",", ""), out int budget) && budget is >= 1_000 and <= 100_000)
            {
                _settings.ContextBudget = budget;
                SaveSettings();
                PostContextState();
            }
            else if (key == "autosetmodel" && value is "on" or "off")
            {
                _settings.AutoSetModel = value == "on";
                // Turning it on with no saved choice yet: the model in use now is the natural default.
                if (_settings.AutoSetModel && _settings.DefaultModel is null && copilotService.CurrentModel is { } current)
                {
                    CopilotModel? known = copilotService.KnownModels.FirstOrDefault(
                        m => string.Equals(m.Name, current, StringComparison.OrdinalIgnoreCase));
                    if (known is not null)
                        _settings.DefaultModel = new SavedModel(known.Id, known.Name);
                }
                SaveSettings();
            }
            else if (argument.Length > 0)
            {
                PostMessage(new { type = "reply", text = "Usage: /settings autoapply on|off · /settings autosetmodel on|off · /settings contextbudget 1000-100000 · /settings solution clear (use /sln to change it)" });
                return;
            }

            string modelLine = _settings.AutoSetModel
                ? _settings.DefaultModel is { } d
                    ? $"on (default model: {d.Name}, selected at startup; /model NAME changes it)"
                    : "on (no default model yet: the next /model NAME choice is saved)"
                : "off (/model changes only the current chat; nothing is selected at startup)";

            PostMessage(new
            {
                type = "reply",
                text = $"solution: {_settings.SolutionPath ?? "(none)"}"
                    + (_settings.SolutionPath is null ? " (nothing loads at startup; /sln picks one)" : " (loaded at startup; /sln changes it)")
                    + $"\nautoapply: {(_settings.AutoApply ? "on" : "off")}"
                    + (_settings.AutoApply
                        ? " (edits that stage cleanly with no new compile errors are written right away; /undo still works)"
                        : " (edits are staged; review the diff, then /apply)")
                    + $"\nautosetmodel: {modelLine}"
                    + $"\ncontextbudget: {_settings.ContextBudget:N0} characters (a prompt with its /context files; method bodies are left out past it)"
                    + $"\nsettings file: {SedalyonSettings.FilePath}"
                    + $"\nsnapshots: {Path.Combine(SedalyonSettings.DataRoot, "snapshots")}"
            });
        }

        private void PostMessage(object payload)
        {
            string json = JsonSerializer.Serialize(payload);
            dispatcher.TryEnqueue(() => _webView?.PostWebMessageAsJson(json));
        }
    }
}
