// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Alerts;
using Fbmcp.Api.Core.AutoReports;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Core.Homes;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Work;
using Fbmcp.Auth.Database;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Jobs;

/// <summary>Turns expired leases back into pending work.</summary>
internal sealed partial class LeaseExpiryJob(IServiceScopeFactory scopes, TimeProvider time, IOptions<WorkOptions> options, ILogger<LeaseExpiryJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.ExpiryCheckSeconds)), time);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateWorkerScope();
                foreach ((string workId, string status) in await scope.ServiceProvider.GetRequiredService<WorkService>().ExpireLeasesAsync(stoppingToken))
                {
                    LogExpired(log, workId, status);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(LogLevel.Information, "The lease of work {WorkId} expired; it is now {Status}.")]
    private static partial void LogExpired(ILogger log, string workId, string status);

    [LoggerMessage(LogLevel.Error, "The lease expiry job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Statistics of the segment store and retention. Runs at startup, then every IntervalHours.</summary>
internal sealed partial class MaintenanceJob(IServiceScopeFactory scopes, TimeProvider time, IOptions<RetentionOptions> options, ILogger<MaintenanceJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(Math.Max(1, options.Value.IntervalHours)), time);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateWorkerScope();
                await scope.ServiceProvider.GetRequiredService<PartitionService>().AnalyzeAsync(stoppingToken);
                RetentionReport r = await scope.ServiceProvider.GetRequiredService<RetentionService>().RunAsync(stoppingToken);
                await scope.ServiceProvider.GetRequiredService<Fbmcp.Api.Core.Assistant.AssistantFeedbackService>().TrimAsync(stoppingToken);
                Fbmcp.Api.Core.Portal.ActivityCheck check = await scope.ServiceProvider.GetRequiredService<Fbmcp.Api.Core.Portal.PortalActionLog>().CheckAsync(stoppingToken);
                if (check.Problem is not null)
                {
                    LogActivityChanged(log, check.ProblemAt, check.Problem);
                }
                LogRetention(log, r.RunEvents, r.Runs, r.Summaries, r.AuditEntries, r.Partitions.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(LogLevel.Information, "Retention deleted {Events} run events, {Runs} runs, {Summaries} summaries, {Audit} audit entries, {Partitions} row partitions.")]
    private static partial void LogRetention(ILogger log, long events, long runs, long summaries, long audit, int partitions);

    // scripts/watch.sh looks for the first words.
    [LoggerMessage(LogLevel.Critical, "The record of actions was changed. Entry {Entry}: {Problem}.")]
    private static partial void LogActivityChanged(ILogger log, long? entry, string problem);

    [LoggerMessage(LogLevel.Error, "The maintenance job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>
/// Dedupes the runs of dedupe workflows that ended: rows read before are dropped, replaced
/// versions move to the history, and the totals are computed again.
/// </summary>
internal sealed partial class DedupeJob(IServiceScopeFactory scopes, TimeProvider time, IOptions<DedupeOptions> options, ILogger<DedupeJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.IntervalSeconds)), time);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateWorkerScope();
                int runs = await scope.ServiceProvider.GetRequiredService<DedupeService>().ProcessPendingAsync(stoppingToken);
                if (runs > 0) LogDeduped(log, runs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(LogLevel.Information, "Deduped {Runs} runs.")]
    private static partial void LogDeduped(ILogger log, int runs);

    [LoggerMessage(LogLevel.Error, "The dedupe job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Makes the automatic reports that are due and adds their AI summaries.</summary>
internal sealed partial class AutoReportJob(AutoReportRunner runner, IOptions<AutoReportOptions> options, ILogger<AutoReportJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.RunAsync(options.Value.Enabled, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
            await runner.WaitAsync(TimeSpan.FromSeconds(Math.Max(5, options.Value.IntervalSeconds)), stoppingToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "The automatic reports job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Finds the adverts of one home after an agency was read.</summary>
internal sealed partial class HomesJob(IServiceScopeFactory scopes, TimeProvider time, IOptions<HomesOptions> options, ILogger<HomesJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.IntervalSeconds)), time);
        do
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateWorkerScope();
                foreach (string market in await scope.ServiceProvider.GetRequiredService<HomeService>().RunAsync(stoppingToken))
                {
                    LogUpdated(log, market);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(LogLevel.Information, "Updated the homes of the {Market} market.")]
    private static partial void LogUpdated(ILogger log, string market);

    [LoggerMessage(LogLevel.Error, "The homes job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Periodically evaluates monitoring workflows, rules and agents to maintain server-side alerts.</summary>
internal sealed partial class AlertEvaluatorJob(IServiceScopeFactory scopes, TimeProvider time, IOptions<AlertsOptions> options, ILogger<AlertEvaluatorJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, options.Value.IntervalSeconds)), time);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Returns how many alerts changed state, or null when a license is missing or not usable.</summary>
    internal async Task<int?> RunOnceAsync(CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopes.CreateWorkerScope();
        // There is no request here whose middleware checks the licenses, and the row queries refuse to run without that check.
        if (!LicensedScope.TryOpen(scope.ServiceProvider))
        {
            LogUnlicensed(log);
            return null;
        }
        return await scope.ServiceProvider.GetRequiredService<AlertEvaluator>().EvaluateAsync(ct);
    }

    [LoggerMessage(LogLevel.Warning, "Alerts are not evaluated: the fbmcp-c or daph license is not usable.")]
    private static partial void LogUnlicensed(ILogger log);

    [LoggerMessage(LogLevel.Error, "The alert evaluator job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}
