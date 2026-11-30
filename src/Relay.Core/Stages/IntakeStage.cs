using System.Text;
using Relay.Core.Config;
using Relay.Core.Connectors;
using Relay.Core.Engine;

namespace Relay.Core.Stages;

/// <summary>
/// Reads the work item through its connector (az or gh, no agent needed), stores it in run.json as a markdown brief,
/// and picks the profile. Accepts an ADO work item id, a GitHub issue URL, or a local markdown file.
/// </summary>
public sealed class IntakeStage : IStage
{
    public string Id => "intake";

    public async Task<StageResult> ExecuteAsync(StageContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var item = await FetchAsync(context, cancellationToken).ConfigureAwait(false);
        var brief = new StringBuilder()
            .AppendLine($"# {item.Title}")
            .AppendLine()
            .AppendLine($"Source: {item.Source} · Type: {item.Type} · Tags: {string.Join(", ", item.Tags)}")
            .AppendLine()
            .AppendLine(item.Description.Trim());
        if (!string.IsNullOrWhiteSpace(item.AcceptanceCriteria))
        {
            brief.AppendLine().AppendLine("## Acceptance criteria").AppendLine().AppendLine(item.AcceptanceCriteria.Trim());
        }

        context.State.Title = item.Title;
        context.State.Brief = brief.ToString();
        context.State.Profile ??= SelectProfile(context.Config.Profiles.Values, item);
        context.Save();
        return StageResult.Ok($"'{item.Title}' -> profile '{context.State.Profile}'");
    }

    /// <summary>Best match by tags (3 points each), title keywords (2) and work item type (1); otherwise "default".</summary>
    private static string SelectProfile(IEnumerable<Profile> profiles, WorkItem item)
    {
        var best = profiles
            .Select(p => (p.Name, Score: Score(p.Match, item)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();
        return best.Name ?? "default";
    }

    private static int Score(ProfileMatch match, WorkItem item) =>
        3 * match.Tags.Count(t => item.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))
        + 2 * match.TitleKeywords.Count(k => item.Title.Contains(k, StringComparison.OrdinalIgnoreCase))
        + (match.WorkItemTypes.Contains(item.Type, StringComparer.OrdinalIgnoreCase) ? 1 : 0);

    /// <summary>A local file is read directly; ADO ids and GitHub issue URLs go through their connector.</summary>
    private static async Task<WorkItem> FetchAsync(StageContext context, CancellationToken cancellationToken)
    {
        var input = context.State.WorkItem;
        if (File.Exists(input))
        {
            var text = await File.ReadAllTextAsync(input, cancellationToken).ConfigureAwait(false);
            var title = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.TrimStart('#', ' ').Trim() ?? input;
            return new WorkItem(title, "Task", [], text, null, Path.GetFullPath(input));
        }

        if (!int.TryParse(input, out _) && !input.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unrecognized work item '{input}'. Use an ADO id, a GitHub issue URL, or a file path.");
        }

        return await context.WorkItemConnector().ReadWorkItemAsync(input, cancellationToken).ConfigureAwait(false);
    }
}
