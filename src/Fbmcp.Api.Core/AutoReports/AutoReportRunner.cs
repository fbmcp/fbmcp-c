// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Fbmcp.Api.Data;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>
/// One round of the automatic reports: the due ones, then the marks for newer data, the clean-up and the AI summaries.
/// Several fbmcp-c instances may share the database: one of them does a round at a time.
/// </summary>
internal sealed partial class AutoReportRunner(IServiceScopeFactory scopes, TimeProvider time, ILogger<AutoReportRunner> log) : IDisposable
{
    private const string LockName = "auto-reports";
    private readonly ConcurrentDictionary<string, DateTimeOffset> _waiting = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Dispose() => _wake.Dispose();

    /// <summary>Starts the next round now, for a report made by hand that waits for its AI summary.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A round is asked for already.
        }
    }

    /// <summary>Waits until <paramref name="interval"/> is over or <see cref="Wake"/> is called.</summary>
    public Task WaitAsync(TimeSpan interval, CancellationToken ct) => _wake.WaitAsync(interval, ct);

    /// <summary>Returns how many reports were made, or null when another round is running.</summary>
    /// <param name="makeDue">False: only finish what was made by hand.</param>
    public async Task<int?> RunAsync(bool makeDue, CancellationToken ct)
    {
        await using AsyncServiceScope outer = scopes.CreateWorkerScope();
        if (!LicensedScope.TryOpen(outer.ServiceProvider))
        {
            LogUnlicensed(log);
            return 0;
        }
        // The lock belongs to this connection, so it goes away with the process that holds it.
        FbmcpDbContext locks = outer.ServiceProvider.GetRequiredService<FbmcpDbContext>();
        await locks.Database.OpenConnectionAsync(ct);
        // Not cancelled half-way: the lock could then stay on a pooled connection with nobody to release it.
        if (!await locks.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({LockName}, 0)) AS \"Value\"").SingleAsync(CancellationToken.None)) return null;
        try
        {
            int made = makeDue ? await MakeDueAsync(ct) : 0;
            await With(s => s.MarkNewerDataAsync(ct));
            await With(s => s.TrimAsync(ct));
            await AddAiAsync(ct);
            return made;
        }
        finally
        {
            await locks.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({LockName}, 0))", CancellationToken.None);
            await locks.Database.CloseConnectionAsync();
        }
    }

    private async Task<int> MakeDueAsync(CancellationToken ct)
    {
        int made = 0;
        foreach (ReportWorkspace w in await With(s => s.WorkspacesAsync(ct)))
        {
            DateTimeOffset? newest;
            await using (AsyncServiceScope scope = scopes.CreateWorkerScope())
            {
                newest = await scope.ServiceProvider.GetRequiredService<ReportBuilder>().NewestAsync(w.Ids, time.GetUtcNow(), ct);
            }
            foreach (string cadence in Cadences.All)
            {
                string key = $"{w.Preset}/{w.Title}/{cadence}";
                try
                {
                    DateTimeOffset? since = _waiting.TryGetValue(key, out DateTimeOffset t) ? t : null;
                    (ReportDocument? doc, DateTimeOffset? waiting) = await With(s => s.RunDueAsync(w, cadence, newest, since, ct));
                    if (waiting is { } from) _waiting[key] = from;
                    else _waiting.TryRemove(key, out _);
                    if (doc is null) continue;
                    made++;
                    LogMade(log, doc.Title);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One workspace's failure must not stop the others; the next round tries it again.
                    LogMakeFailed(log, ex, key);
                }
            }
        }
        return made;
    }

    private async Task AddAiAsync(CancellationToken ct)
    {
        foreach (Guid id in await With(s => s.WaitingForAiAsync(ct)))
        {
            try
            {
                if (await With(s => s.AddAiAsync(id, ct)) is { } state) LogAi(log, id, state);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogAiFailed(log, ex, id);
            }
        }
    }

    /// <summary>Each step gets its own scope, so a failed save leaves nothing behind for the next.</summary>
    private async Task<T> With<T>(Func<AutoReportService, Task<T>> work)
    {
        await using AsyncServiceScope scope = scopes.CreateWorkerScope();
        if (!LicensedScope.TryOpen(scope.ServiceProvider)) throw new InvalidOperationException("The fbmcp-c or daph license is not usable.");
        return await work(scope.ServiceProvider.GetRequiredService<AutoReportService>());
    }

    [LoggerMessage(LogLevel.Warning, "No automatic reports: the fbmcp-c or daph license is not usable.")]
    private static partial void LogUnlicensed(ILogger log);

    [LoggerMessage(LogLevel.Information, "Made the report \"{Title}\".")]
    private static partial void LogMade(ILogger log, string title);

    [LoggerMessage(LogLevel.Error, "The report of {Schedule} could not be made.")]
    private static partial void LogMakeFailed(ILogger log, Exception ex, string schedule);

    [LoggerMessage(LogLevel.Information, "The AI summary of report {ReportId}: {State}.")]
    private static partial void LogAi(ILogger log, Guid reportId, string state);

    [LoggerMessage(LogLevel.Error, "The AI summary of report {ReportId} failed.")]
    private static partial void LogAiFailed(ILogger log, Exception ex, Guid reportId);
}
