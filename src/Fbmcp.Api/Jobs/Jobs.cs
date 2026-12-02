// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Embeddings;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Work;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Jobs;

/// <summary>Turns expired leases back into pending work (docs/plan.md 5.4).</summary>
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
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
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

/// <summary>Partitions of report_rows and retention (docs/plan.md 4.4 and 5.7). Runs at startup, then every IntervalHours.</summary>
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
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PartitionService>().EnsureAsync(2, stoppingToken);
                RetentionReport r = await scope.ServiceProvider.GetRequiredService<RetentionService>().RunAsync(stoppingToken);
                LogRetention(log, r.RunEvents, r.Runs, r.Summaries, r.AuditEntries, r.Partitions.Count, r.EmbeddingTexts);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(LogLevel.Information, "Retention deleted {Events} run events, {Runs} runs, {Summaries} summaries, {Audit} audit entries, {Partitions} row partitions, {Texts} embedding texts.")]
    private static partial void LogRetention(ILogger log, long events, long runs, long summaries, long audit, int partitions, long texts);

    [LoggerMessage(LogLevel.Error, "The maintenance job failed.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Makes embedding vectors in the background (docs/plan.md 5.9). Ingest never waits for it.</summary>
internal sealed partial class EmbeddingJob(
    IServiceScopeFactory scopes, IEmbedderProvider embedders, TimeProvider time, IOptions<EmbeddingsOptions> options, ILogger<EmbeddingJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (embedders.Embedder is not { } embedder)
        {
            return;
        }
        EmbeddingsOptions o = options.Value;
        bool registered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            int done = 0;
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                EmbeddingIndexer indexer = scope.ServiceProvider.GetRequiredService<EmbeddingIndexer>();
                if (!registered)
                {
                    await indexer.EnsureModelAsync(embedder, stoppingToken);
                    registered = true;
                    LogModel(log, embedder.ModelId, embedder.Dimensions);
                }
                done = await indexer.IndexBatchAsync(embedder, Math.Max(1, o.BatchSize), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
            if (done == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, o.IdleSeconds)), time, stoppingToken);
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Embedding with model {ModelId} ({Dimensions} dimensions).")]
    private static partial void LogModel(ILogger log, string modelId, int dimensions);

    [LoggerMessage(LogLevel.Error, "The embedding job failed; it tries again shortly.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}

/// <summary>Verifies row_hash in the background when Ingest:VerifyHashOnIngest is false.</summary>
internal sealed partial class HashVerificationJob(
    IServiceScopeFactory scopes, TimeProvider time, IOptions<IngestOptions> options, ILogger<HashVerificationJob> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        IngestOptions o = options.Value;
        if (!o.VerifyHashAsync)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            int done = 0;
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                done = await scope.ServiceProvider.GetRequiredService<HashVerifier>()
                    .VerifyBatchAsync(Math.Max(1, o.HashVerifyBatchSize), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(log, ex);
            }
            if (done == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, o.HashVerifyIdleSeconds)), time, stoppingToken);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "The hash verification job failed; it tries again shortly.")]
    private static partial void LogFailed(ILogger log, Exception ex);
}
