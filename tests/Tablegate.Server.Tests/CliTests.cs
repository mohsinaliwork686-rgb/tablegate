namespace Tablegate.Server.Tests;

public class CliTests(DatabaseFixture db)
{
    [Fact]
    public async Task A_person_approves_a_proposal_once_and_tablegate_never_runs_it()
    {
        await using var audit = Databases.Audit(db.Database.AppConnectionString);
        var store = new ProposalStore(audit);
        var id = await store.AddAsync("Mark repair 590 collected (cli test)", "UPDATE repairs SET status = 'collected' WHERE repair_id = 590", "UPDATE", "test", null,
            TestContext.Current.CancellationToken);
        var status = await db.ScalarAsync<string>("SELECT status FROM shop.repairs WHERE repair_id = 590");

        var output = new StringWriter();
        Assert.Equal(2, await Cli.ProposalsAsync(["proposals", "approve", $"{id}"], store, output));
        Assert.Contains("--by", output.ToString(), StringComparison.Ordinal);

        output = new StringWriter();
        Assert.Equal(0, await Cli.ProposalsAsync(["proposals", "show", $"{id}"], store, output));
        Assert.Contains("never run by tablegate", output.ToString(), StringComparison.Ordinal);

        output = new StringWriter();
        Assert.Equal(0, await Cli.ProposalsAsync(["proposals", "approve", $"{id}", "--by", "Megan Hart", "--note", "collected on Monday"], store, output));
        Assert.Contains("doesn't apply changes", output.ToString(), StringComparison.Ordinal);

        output = new StringWriter();
        Assert.Equal(1, await Cli.ProposalsAsync(["proposals", "reject", $"{id}", "--by", "Owen Price"], store, output));
        Assert.Contains("already approved", output.ToString(), StringComparison.Ordinal);

        Assert.Equal("approved", (await store.GetAsync(id, TestContext.Current.CancellationToken))!.Status);
        Assert.Equal(status, await db.ScalarAsync<string>("SELECT status FROM shop.repairs WHERE repair_id = 590"));

        output = new StringWriter();
        Assert.Equal(0, await Cli.ProposalsAsync(["proposals", "list"], store, output));
        Assert.DoesNotContain("(cli test)", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_audit_command_prints_the_latest_calls()
    {
        await using var database = Databases.Audit(db.Database.AppConnectionString);
        var log = new AuditLog(database);
        await log.WriteAsync(new AuditEntry("test", "cli-test", "run_query", "{\"sql\": \"SELECT 1\"}", "blocked", Layers.AppCheck, "not_a_select", "no", null, null, 1.5),
            TestContext.Current.CancellationToken);
        var output = new StringWriter();
        Assert.Equal(0, await Cli.AuditAsync(["audit", "--last", "500"], log, output));
        Assert.Contains("blocked by app_check/not_a_select", output.ToString(), StringComparison.Ordinal);
    }
}
