using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Sedalyon.Core.Changes;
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
        /// <summary>The latest reply's staged edits; a new reply with edits replaces it.</summary>
        private ChangeSet? _pending;
        /// <summary>The latest staged set, even if nothing in it staged: /retry reports its failures.</summary>
        private ChangeSet? _lastStaged;
        /// <summary>Set by /retry: the next reply's blocks are staged onto this set instead of replacing it.</summary>
        private ChangeSet? _stageOnto;

        public void Attach(CoreWebView2 webView)
        {
            _webView = webView;
            _webView.WebMessageReceived += OnWebMessageReceived;
        }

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

                    await HandlePromptAsync(prompt);
                }
            }
            catch (Exception ex)
            {
                PostMessage(new { type = "reply", text = $"[Error] {ex.Message}" });
                PostMessage(new { type = "status", text = "Error occurred · Copilot ready" });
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

                default:
                    PostMessage(new { type = "reply", text = $"{command} is not implemented yet." });
                    break;
            }
        }

        private async Task SendContractAsync()
        {
            string markdown = await SendToCopilotAsync(SedalyonContract.Text);
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            // The handshake sample targets a demo file: report it, never stage it.
            await PostEditSummaryAsync(parsed, stage: false);
            PostMessage(new
            {
                type = "status",
                text = SedalyonContract.IsHandshakeValid(parsed)
                    ? $"Contract v{SedalyonContract.Version} accepted · Copilot ready"
                    : $"Contract handshake failed: expected a v{SedalyonContract.Version} merge sample for a .cs file and a replace sample for a .xaml file. Try /contract again or /contract show."
            });
        }

        private async Task HandlePromptAsync(string prompt)
        {
            string markdown = await SendToCopilotAsync(prompt);
            EditBlockParseResult parsed = EditBlockParser.Parse(markdown);

            PostMessage(new { type = "reply", markdown });
            await PostEditSummaryAsync(parsed, stage: true);
        }

        private bool _startupDone;

        /// <summary>
        /// First page load: reports a broken settings file and reopens the saved solution. On a page reload
        /// (the transcript is gone, the app state is not) only the status bar is refreshed.
        /// </summary>
        private async Task OnPageReadyAsync()
        {
            if (_startupDone)
            {
                if (workspace.IsLoaded)
                    PostMessage(new { type = "status", text = $"Solution: {Path.GetFileName(workspace.SolutionPath)} · Copilot ready" });
                return;
            }
            _startupDone = true;

            if (_settings.LoadError is not null)
                PostMessage(new { type = "reply", text = $"[Warning] {_settings.LoadError}" });

            string? saved = _settings.SolutionPath;
            if (string.IsNullOrWhiteSpace(saved))
            {
                PostMessage(new { type = "status", text = "No solution loaded · /sln to pick one" });
                return;
            }

            if (!File.Exists(saved) && !Directory.Exists(saved))
            {
                PostMessage(new { type = "reply", text = $"The saved solution {saved} no longer exists. Use /sln to pick another." });
                PostMessage(new { type = "status", text = "No solution loaded · /sln to pick one" });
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
                    PostMessage(new { type = "status", text = "No solution selected · Copilot ready" });
                    return;
                }
                argument = picked;
            }

            PostMessage(new { type = "busy", value = true });
            PostMessage(new { type = "status", text = "Loading solution…" });
            SolutionLoadResult result;
            try
            {
                Progress<string> progress = new(step => PostMessage(new { type = "status", text = step }));
                // Off the UI thread: evaluation is out of process, but parsing the results is not.
                result = await Task.Run(() => workspace.OpenAsync(argument, progress));
            }
            finally
            {
                PostMessage(new { type = "busy", value = false });
            }

            if (!result.Success)
            {
                PostMessage(new { type = "reply", text = $"[Error] Could not load solution: {result.Error}" });
                PostMessage(new { type = "status", text = "Solution not loaded · Copilot ready" });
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
            PostMessage(new { type = "status", text = $"Solution: {Path.GetFileName(result.SolutionPath)} · Copilot ready" });

            // Remember it, so the next start reopens it.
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

        private async Task<string> SendToCopilotAsync(string prompt)
        {
            PostMessage(new { type = "busy", value = true });
            try
            {
                _lastMarkdown = await copilotService.SendPromptAsync(
                    prompt,
                    onStatus: status => PostMessage(new { type = "status", text = status }));
                return _lastMarkdown;
            }
            finally
            {
                PostMessage(new { type = "busy", value = false });
            }
        }

        /// <summary>Shows the last reply's raw markdown exactly as received, so tag formatting can be inspected.</summary>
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

        /// <summary>
        /// Lists the reply's tagged blocks. With <paramref name="stage"/> and a loaded solution, stages them:
        /// each block shows [ok] or [failed], the diff follows, and auto-apply runs if enabled and clean.
        /// </summary>
        private async Task PostEditSummaryAsync(EditBlockParseResult parsed, bool stage)
        {
            bool hasApplicable = parsed.Blocks.Any(b => b.Op != EditOp.Context);
            ChangeSet? set = null;

            if (stage && hasApplicable && workspace.IsLoaded)
            {
                PostMessage(new { type = "status", text = "Staging edits and compile-checking…" });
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

        // ---------------------------------------------------------------- change set commands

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

        /// <summary>
        /// Sends Copilot the failed blocks' errors plus their files' current text, and stages the answer onto
        /// the existing change set, so blocks that already staged are kept.
        /// </summary>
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
                await HandlePromptAsync(prompt);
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
            else if (argument.Length > 0)
            {
                PostMessage(new { type = "reply", text = "Usage: /settings autoapply on|off · /settings solution clear (use /sln to change it)" });
                return;
            }

            PostMessage(new
            {
                type = "reply",
                text = $"solution: {_settings.SolutionPath ?? "(none)"}"
                    + (_settings.SolutionPath is null ? " (nothing loads at startup; /sln picks one)" : " (loaded at startup; /sln changes it)")
                    + $"\nautoapply: {(_settings.AutoApply ? "on" : "off")}"
                    + (_settings.AutoApply
                        ? " (edits that stage cleanly with no new compile errors are written right away; /undo still works)"
                        : " (edits are staged; review the diff, then /apply)")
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
