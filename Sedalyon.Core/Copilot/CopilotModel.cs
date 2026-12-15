namespace Sedalyon.Core.Copilot;

/// <summary>Id comes from the picker item's data-testid, e.g. "Reasoning" for "Think Deeper".</summary>
public sealed record CopilotModel(string Id, string Name, string? Description, bool IsCurrent);

public static class CopilotModelMatcher
{
    /// <summary>Accepts a 1-based number, a name or id, or the start of a word in the name.</summary>
    public static CopilotModel? Match(IReadOnlyList<CopilotModel> models, string query, out string? error)
    {
        error = null;
        string trimmed = query.Trim();
        if (models.Count == 0)
        {
            error = "Copilot's model list is empty.";
            return null;
        }

        if (int.TryParse(trimmed, out int number))
        {
            if (number >= 1 && number <= models.Count)
                return models[number - 1];
            error = $"There is no model {number}; pick 1–{models.Count}.";
            return null;
        }

        string q = Normalize(trimmed);
        if (q.Length == 0)
        {
            error = "Name a model.";
            return null;
        }

        // Tightest rule first, so "auto" never loses to a name that merely contains it.
        Func<CopilotModel, bool>[] rules =
        [
            m => Normalize(m.Name) == q || Normalize(m.Id) == q,
            m => Normalize(m.Name).StartsWith(q, StringComparison.Ordinal)
                 || Normalize(m.Id).StartsWith(q, StringComparison.Ordinal)
                 || m.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => Normalize(w).StartsWith(q, StringComparison.Ordinal)),
            m => Normalize(m.Name).Contains(q, StringComparison.Ordinal) || Normalize(m.Id).Contains(q, StringComparison.Ordinal),
        ];

        foreach (Func<CopilotModel, bool> rule in rules)
        {
            List<CopilotModel> hits = [.. models.Where(rule)];
            if (hits.Count == 1)
                return hits[0];
            if (hits.Count > 1)
            {
                error = $"\"{trimmed}\" matches {string.Join(", ", hits.Select(h => h.Name))}; be more specific.";
                return null;
            }
        }

        error = $"No model matches \"{trimmed}\". Options: {string.Join(", ", models.Select(m => m.Name))}.";
        return null;
    }

    private static string Normalize(string s) =>
        new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
}
