using System.Threading.Channels;
using PowerBiLocalizer.Core;

namespace PowerBiLocalizer.Api;

public sealed record ApplyRequest(string PreviewFingerprint, bool AcknowledgeExternalConsumers = false);
public sealed record RestoreRequest(string PreviewFingerprint);

public sealed class JobWorker(
    JobRepository repository, PlanBuilder builder, DeploymentService deployment,
    ILogger<JobWorker> logger) : BackgroundService
{
    private readonly Channel<(Guid Id, string Operation)> queue = Channel.CreateUnbounded<(Guid, string)>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<Job> CreateAsync(LocalizationRequest request, CancellationToken ct)
    {
        request.Validate();
        await ready.Task.WaitAsync(ct);
        var job = new Job { Request = request };
        await repository.SaveAsync(job, ct);
        await queue.Writer.WriteAsync((job.Id, "preview"), ct);
        return job;
    }

    public async Task ApplyAsync(Guid id, ApplyRequest request, CancellationToken ct)
    {
        await ready.Task.WaitAsync(ct);
        await gate.WaitAsync(ct);
        try
        {
            var job = await repository.GetAsync(id, ct);
            if (job.Status != JobStatus.PreviewReady || job.Diagnostics.Any(d => d.Blocking))
                throw new ConflictException("Only a ready, unblocked preview can be applied.");
            if (request.PreviewFingerprint != JobRepository.PreviewFingerprint(job))
                throw new ConflictException("Preview fingerprint does not match.");
            if (job.Items.Any(p => p.MovedMeasures > 0) && !request.AcknowledgeExternalConsumers)
                throw new ConflictException("Moving existing measures may affect consumers outside this workspace. " +
                    "Review the workspace-boundary diagnostic and set acknowledgeExternalConsumers explicitly.");
            job.Status = JobStatus.Applying;
            await repository.SaveAsync(job, ct);
            await queue.Writer.WriteAsync((id, "apply"), ct);
        }
        finally { gate.Release(); }
    }

    public async Task RestoreAsync(Guid id, RestoreRequest request, CancellationToken ct)
    {
        await ready.Task.WaitAsync(ct);
        await gate.WaitAsync(ct);
        try
        {
            var job = await repository.GetAsync(id, ct);
            if (job.Status is not (JobStatus.Applied or JobStatus.NeedsAttention))
                throw new ConflictException("Only applied or interrupted deployments can be restored.");
            if (request.PreviewFingerprint != JobRepository.PreviewFingerprint(job))
                throw new ConflictException("Preview fingerprint does not match.");
            job.Status = JobStatus.Restoring;
            job.Error = null;
            await repository.SaveAsync(job, ct);
            await queue.Writer.WriteAsync((id, "restore"), ct);
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var id in repository.Ids())
            {
                var job = await repository.GetAsync(id, stoppingToken);
                if (job.Status is JobStatus.Queued or JobStatus.Analyzing)
                {
                    job.Status = JobStatus.Queued;
                    job.Items = [];
                    job.Diagnostics = [];
                    await repository.SaveAsync(job, stoppingToken);
                    await queue.Writer.WriteAsync((id, "preview"), stoppingToken);
                }
                else if (job.Status is JobStatus.Applying or JobStatus.Restoring)
                {
                    job.Status = JobStatus.NeedsAttention;
                    job.Error = "The service stopped during deployment. Inspect item states and restore explicitly; no write was retried.";
                    await repository.SaveAsync(job, stoppingToken);
                }
            }
            ready.TrySetResult();
            await foreach (var (id, operation) in queue.Reader.ReadAllAsync(stoppingToken))
            {
                var job = await repository.GetAsync(id, stoppingToken);
                try
                {
                    logger.LogInformation("Job {JobId}: starting {Operation}", id, operation);
                    Task Checkpoint() => repository.SaveAsync(job, stoppingToken);
                    switch (operation)
                    {
                        case "preview":
                            job.Status = JobStatus.Analyzing;
                            await Checkpoint();
                            await builder.BuildAsync(job, Checkpoint, stoppingToken);
                            break;
                        case "apply": await deployment.ApplyAsync(job, Checkpoint, stoppingToken); break;
                        case "restore": await deployment.RestoreAsync(job, Checkpoint, stoppingToken); break;
                        default: throw new InvalidOperationException("Unknown queued operation.");
                    }
                    await Checkpoint();
                    logger.LogInformation("Job {JobId}: {Status}", id, job.Status);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Job {JobId} failed during {Operation}", id, operation);
                    job.Status = job.Items.Any(p => p.DeploymentState != "NotStarted")
                        ? JobStatus.NeedsAttention : JobStatus.Failed;
                    job.Error = ex is InvalidDataException or InvalidOperationException or ConflictException or HttpRequestException or ArgumentException
                        ? ex.Message : $"{ex.GetType().Name}; inspect server logs for job {id}.";
                    await repository.SaveAsync(job, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { ready.TrySetCanceled(stoppingToken); }
        catch (Exception ex) { ready.TrySetException(ex); throw; }
    }
}
