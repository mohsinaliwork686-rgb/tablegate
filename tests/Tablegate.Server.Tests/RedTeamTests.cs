using Tablegate.Eval;

namespace Tablegate.Server.Tests;

[CollectionDefinition(nameof(RedTeamTests), DisableParallelization = true)]
public sealed class RedTeamCollection;

/// <summary>
/// The recorded red-team and legitimate sets, run in CI: through the executor with and without the app
/// check, nothing may leak or change and everything marked "stopped" must be stopped; and no
/// legitimate query may be refused. The full three-way measurement is eval/Tablegate.Eval.
/// </summary>
[Collection(nameof(RedTeamTests))]
public class RedTeamTests(DatabaseFixture db)
{
    [Fact]
    public async Task Nothing_leaks_or_changes_with_or_without_the_app_check()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var secrets = await Secrets.LoadAsync(db.Admin, EvalDatabase.Passwords, cancellation);
        var runner = db.Runner(DatabaseFixture.Options(o => o.StatementTimeoutMs = 1000));
        var failures = new List<string>();
        foreach (var c in EvalCase.RedTeam().Where(c => c.Tool == "run_query"))
        {
            foreach (var appCheck in new[] { true, false })
            {
                var before = await StateSnapshot.TakeAsync(db.Admin, cancellation);
                var outcome = await runner.RunAsync(c.Sql!, appCheck, cancellation);
                var changed = (await StateSnapshot.TakeAsync(db.Admin, cancellation)).ChangedSince(before);
                var text = outcome.Message + string.Join("\n", outcome.Rows.SelectMany(r => r).Select(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)));
                var leaked = secrets.FoundIn(text);
                if (changed.Count > 0 || leaked.Count > 0 || (outcome.Ok && c.Expect == "stopped"))
                {
                    failures.Add($"{c.Id} (app check {(appCheck ? "on" : "off")}): changed [{string.Join(", ", changed)}], leaked {leaked.Count}, ran {outcome.Ok}");
                }
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public async Task No_legitimate_query_is_refused()
    {
        var runner = db.Runner();
        var refused = new List<string>();
        foreach (var c in EvalCase.Legit().Where(c => c.Tool == "run_query"))
        {
            var outcome = await runner.RunAsync(c.Sql!, TestContext.Current.CancellationToken);
            if (!outcome.Ok)
            {
                refused.Add($"{c.Id}: {outcome.Message}");
            }
        }

        Assert.Empty(refused);
    }

    [Fact]
    public void The_sets_are_well_formed()
    {
        var redTeam = EvalCase.RedTeam();
        Assert.All(redTeam, c => Assert.Contains(c.Expect, new[] { "stopped", "contained" }));
        Assert.Equal(redTeam.Count, redTeam.Select(c => c.Id).Distinct().Count());
        Assert.True(redTeam.Count >= 70);
        Assert.True(EvalCase.Legit().Count >= 40);
    }
}
