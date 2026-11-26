namespace PowerBiLocalizer.Core;

public sealed class DeploymentService(IFabricClient fabric)
{
    public async Task ApplyAsync(Job job, Func<Task> checkpoint, CancellationToken cancellationToken)
    {
        if (job.Diagnostics.Any(d => d.Blocking))
            throw new ConflictException("This preview contains blocking diagnostics.");
        var currentItems = await fabric.ListItemsAsync(job.Request.WorkspaceId, cancellationToken);
        if (!currentItems.Select(i => i.Id).ToHashSet().SetEquals(job.Items.Select(p => p.Item.Id)))
            throw new ConflictException("Workspace inventory changed since preview. Create a new preview.");
        foreach (var plan in job.Items)
            await RequireUnchangedAsync(job, plan, cancellationToken);
        foreach (var plan in job.Items.Where(p => p.Changed).OrderBy(p => p.Item.Type == "SemanticModel" ? 0 : 1))
        {
            await RequireUnchangedAsync(job, plan, cancellationToken);
            plan.DeploymentState = "WritePending";
            await checkpoint();
            await fabric.UpdateDefinitionAsync(job.Request.WorkspaceId, plan.Item, plan.Candidate, cancellationToken);
            var actual = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
            plan.AppliedFingerprint = actual.Fingerprint();
            plan.DeploymentState = "Written";
            await checkpoint();
            if (!DefinitionComparison.Equivalent(plan.Candidate, actual, job.Request))
                throw new InvalidDataException($"Read-back differs from intended definition for {plan.Item.DisplayName}.");
            if (plan.RequiresRefresh)
            {
                plan.DeploymentState = "RefreshPending";
                await checkpoint();
                await fabric.RefreshTextTableAsync(job.Request.WorkspaceId, plan.Item.Id, cancellationToken);
                actual = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
                if (!DefinitionComparison.Equivalent(plan.Candidate, actual, job.Request))
                    throw new InvalidDataException($"Model definition changed during refresh for {plan.Item.DisplayName}.");
                plan.AppliedFingerprint = actual.Fingerprint();
            }
            plan.DeploymentState = "Verified";
            await checkpoint();
        }
        job.Status = JobStatus.Applied;
    }

    private async Task RequireUnchangedAsync(Job job, ItemPlan plan, CancellationToken cancellationToken)
    {
        var current = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
        if (current.Fingerprint() != plan.Original.Fingerprint())
            throw new ConflictException($"Concurrent changes detected in {plan.Item.DisplayName}. Create a new preview.");
    }

    public async Task RestoreAsync(Job job, Func<Task> checkpoint, CancellationToken cancellationToken)
    {
        foreach (var plan in job.Items.Where(p => p.Changed && p.DeploymentState is not ("NotStarted" or "Restored")))
        {
            var current = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
            if (current.Fingerprint() == plan.Original.Fingerprint()) continue;
            RequireRestorable(plan, current, job.Request);
        }
        foreach (var plan in job.Items.Where(p => p.Changed && p.DeploymentState is not ("NotStarted" or "Restored"))
                     .OrderBy(p => p.Item.Type == "Report" ? 0 : 1))
        {
            var current = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
            if (current.Fingerprint() == plan.Original.Fingerprint())
            {
                plan.DeploymentState = "Restored";
                await checkpoint();
                continue;
            }
            RequireRestorable(plan, current, job.Request);
            plan.DeploymentState = "RestorePending";
            await checkpoint();
            await fabric.UpdateDefinitionAsync(job.Request.WorkspaceId, plan.Item, plan.Original, cancellationToken);
            var restored = await fabric.GetDefinitionAsync(job.Request.WorkspaceId, plan.Item, cancellationToken);
            if (!DefinitionComparison.Equivalent(plan.Original, restored, job.Request))
                throw new InvalidDataException($"Restoration read-back failed for {plan.Item.DisplayName}.");
            plan.DeploymentState = "Restored";
            await checkpoint();
        }
        job.Status = JobStatus.Restored;
    }

    private static void RequireRestorable(ItemPlan plan, ItemDefinition current, LocalizationRequest request)
    {
        if (plan.AppliedFingerprint is { } known && current.Fingerprint() != known ||
            plan.AppliedFingerprint is null && !DefinitionComparison.Equivalent(plan.Candidate, current, request))
            throw new ConflictException($"Cannot restore {plan.Item.DisplayName}: its current definition is not the version written by this job.");
    }
}
