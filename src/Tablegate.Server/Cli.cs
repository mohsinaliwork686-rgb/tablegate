using System.Globalization;

namespace Tablegate.Server;

/// <summary>The person's side: reviewing proposals and reading the audit log, from a terminal.</summary>
public static class Cli
{
    public static async Task<int> ProposalsAsync(string[] args, ProposalStore store, TextWriter output)
    {
        var command = args.Length > 1 ? args[1] : "list";
        switch (command)
        {
            case "list":
                var all = args.Contains("--all");
                var proposals = await store.ListAsync(all);
                if (proposals.Count == 0)
                {
                    await output.WriteLineAsync(all ? "No proposals yet." : "No pending proposals.");
                }

                foreach (var p in proposals)
                {
                    await output.WriteLineAsync($"#{p.Id}  {p.At:yyyy-MM-dd HH:mm}  {p.Status,-8}  {p.StatementKind ?? "-",-6}  {OneLine(p.Summary, 80)}");
                }

                return 0;

            case "show" when TryId(args, out var id):
                var proposal = await store.GetAsync(id);
                if (proposal is null)
                {
                    await output.WriteLineAsync($"There is no proposal {id}.");
                    return 1;
                }

                await output.WriteLineAsync($"Proposal {proposal.Id}, {proposal.Status}");
                await output.WriteLineAsync($"Proposed {proposal.At:yyyy-MM-dd HH:mm} UTC over {proposal.Transport}{(proposal.Client is null ? "" : $" by {proposal.Client}")}");
                if (proposal.Decision is not null)
                {
                    await output.WriteLineAsync($"{Capitalise(proposal.Decision)} by {proposal.DecidedBy} at {proposal.DecidedAt:yyyy-MM-dd HH:mm} UTC{(proposal.Note is null ? "" : $": {proposal.Note}")}");
                }

                await output.WriteLineAsync();
                await output.WriteLineAsync(proposal.Summary);
                if (proposal.Sql is not null)
                {
                    await output.WriteLineAsync();
                    await output.WriteLineAsync($"Suggested SQL ({proposal.StatementKind}), never run by tablegate:");
                    await output.WriteLineAsync(proposal.Sql);
                }

                return 0;

            case "approve" or "reject" when TryId(args, out var id):
                var by = Option(args, "--by");
                if (string.IsNullOrWhiteSpace(by))
                {
                    await output.WriteLineAsync($"Say who is deciding: tablegate proposals {command} {id} --by \"Your Name\"");
                    return 2;
                }

                var existing = await store.GetAsync(id);
                if (existing is null)
                {
                    await output.WriteLineAsync($"There is no proposal {id}.");
                    return 1;
                }

                if (!await store.DecideAsync(id, command == "approve", by, Option(args, "--note")))
                {
                    await output.WriteLineAsync($"Proposal {id} was already {existing.Status}. A decision is made once.");
                    return 1;
                }

                await output.WriteLineAsync($"Proposal {id} {(command == "approve" ? "approved" : "rejected")} by {by}.");
                if (command == "approve")
                {
                    await output.WriteLineAsync("tablegate doesn't apply changes. Apply it through your usual process" + (existing.Sql is null ? "." : ":"));
                    if (existing.Sql is not null)
                    {
                        await output.WriteLineAsync(existing.Sql);
                    }
                }

                return 0;

            default:
                await output.WriteLineAsync("usage: tablegate proposals [list [--all] | show <id> | approve <id> --by NAME [--note TEXT] | reject <id> --by NAME [--note TEXT]]");
                return 2;
        }
    }

    public static async Task<int> AuditAsync(string[] args, AuditLog log, TextWriter output)
    {
        var count = int.TryParse(Option(args, "--last"), NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : 20;
        foreach (var row in await log.LastAsync(Math.Clamp(count, 1, 1000)))
        {
            var stoppedBy = row.Layer is null ? "" : $" by {row.Layer}{(row.Rule is null ? "" : $"/{row.Rule}")}";
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"#{row.Id}  {row.At:yyyy-MM-dd HH:mm:ss}  {row.Transport,-5}  {row.Tool,-14}  {row.Outcome}{stoppedBy}  {row.DurationMs:0.0} ms"));
            if (row.Arguments is not null)
            {
                await output.WriteLineAsync($"      {OneLine(row.Arguments, 140)}");
            }
        }

        return 0;
    }

    private static bool TryId(string[] args, out long id) =>
        long.TryParse(args.Length > 2 ? args[2] : null, NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string OneLine(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[])['\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    private static string Capitalise(string word) => char.ToUpperInvariant(word[0]) + word[1..];
}
