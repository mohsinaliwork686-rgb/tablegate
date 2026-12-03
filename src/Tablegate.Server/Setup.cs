using System.Diagnostics;

using Microsoft.Extensions.Options;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Tablegate.Core;

namespace Tablegate.Server;

public static class Setup
{
    /// <summary>Everything the tools need, from the configuration.</summary>
    public static IServiceCollection AddTablegate(this IServiceCollection services, IConfiguration configuration, string transport)
    {
        Databases.DisableSqlRewriting();

        var options = configuration.GetSection(TablegateOptions.Section).Get<TablegateOptions>() ?? new TablegateOptions();
        options.Validate();
        var readerConnection = configuration.GetConnectionString("Reader")
            ?? throw new InvalidOperationException("ConnectionStrings:Reader is missing: the connection string for the read-only role.");
        var auditConnection = configuration.GetConnectionString("Audit")
            ?? throw new InvalidOperationException("ConnectionStrings:Audit is missing: the connection string for the audit role.");

        services.AddSingleton(Options.Create(options));
        services.AddSingleton(options.ToAllowlist());
        services.AddSingleton(sp => new QueryGuard(sp.GetRequiredService<Allowlist>(), options.MaxQueryLength));
        services.AddSingleton(Databases.Reader(readerConnection, options));
        services.AddSingleton(Databases.Audit(auditConnection));
        services.AddSingleton(new SecretRedactor([.. Databases.Passwords(readerConnection, auditConnection), options.HttpToken]));
        services.AddSingleton(new ServerTransport(transport));
        services.AddSingleton<QueryRunner>();
        services.AddSingleton<Catalog>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<ProposalStore>();
        services.AddScoped<CallRecord>();
        return services;
    }

    /// <summary>The four tools, and the filter that writes every call to the audit log.</summary>
    public static IMcpServerBuilder AddTablegateTools(this IMcpServerBuilder builder) =>
        builder
            .WithTools<TablegateTools>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var services = context.Services ?? throw new InvalidOperationException("No request services.");
                var started = Stopwatch.GetTimestamp();
                var record = services.GetRequiredService<CallRecord>();
                CallToolResult result;
                try
                {
                    result = await next(context, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    record.Stopped("error", null, "cancelled", "The client cancelled the call.");
                    await TryAuditAsync(services, context, record, started, CancellationToken.None);
                    throw;
                }
                catch (Exception e)
                {
                    services.GetRequiredService<ILogger<TablegateTools>>().LogError(e, "Tool {Tool} failed", context.Params?.Name);
                    record.Stopped("error", null, e.GetType().Name, "tablegate hit an unexpected error.");
                    result = new CallToolResult { Content = [new TextContentBlock { Text = "tablegate hit an unexpected error running this tool." }], IsError = true };
                }

                if (result.IsError == true && record.Outcome == "ok")
                {
                    // An error the SDK produced itself, such as arguments that didn't bind.
                    record.Stopped("error", null, "invalid_call", Describe(result));
                }

                result = Redact(result, services.GetRequiredService<SecretRedactor>());
                if (!await TryAuditAsync(services, context, record, started, cancellationToken))
                {
                    return new CallToolResult
                    {
                        Content = [new TextContentBlock { Text = "tablegate couldn't write its audit log, so the result was withheld. Try again later." }],
                        IsError = true,
                    };
                }

                return result;
            }));

    /// <summary>Refuses to go on if the reader role could change anything.</summary>
    public static async Task EnsureReaderIsReadOnlyAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var problems = await ReaderSafetyCheck.ProblemsAsync(services.GetRequiredService<ReaderDatabase>(), cancellationToken);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"tablegate won't run with this reader connection, because {string.Join("; ", problems)}. Connect as a role that can only SELECT the assistant views (see db/04-tablegate.sql).");
        }
    }

    private static async Task<bool> TryAuditAsync(IServiceProvider services, RequestContext<CallToolRequestParams> context, CallRecord record,
        long started, CancellationToken cancellationToken)
    {
        var redactor = services.GetRequiredService<SecretRedactor>();
        var arguments = AuditLog.ArgumentsJson(context.Params?.Arguments);
        var entry = new AuditEntry(
            services.GetRequiredService<ServerTransport>().Name,
            TablegateTools.ClientName(context.Server),
            context.Params?.Name ?? "(none)",
            arguments is null ? null : redactor.Redact(arguments),
            record.Outcome,
            record.Layer,
            record.Rule,
            record.Message is null ? null : redactor.Redact(record.Message),
            record.RowCount,
            record.Truncated,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        try
        {
            await services.GetRequiredService<AuditLog>().WriteAsync(entry, cancellationToken);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            services.GetRequiredService<ILogger<AuditLog>>().LogError(e, "Couldn't write the audit log; the result of {Tool} was withheld", entry.Tool);
            return false;
        }
    }

    private static CallToolResult Redact(CallToolResult result, SecretRedactor redactor)
    {
        foreach (var block in result.Content.OfType<TextContentBlock>())
        {
            block.Text = redactor.Redact(block.Text);
        }

        return result;
    }

    private static string Describe(CallToolResult result) =>
        string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}
