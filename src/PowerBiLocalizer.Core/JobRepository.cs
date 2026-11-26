using System.Text.Json;

namespace PowerBiLocalizer.Core;

public sealed class JobRepository
{
    private readonly string root;
    private readonly SemaphoreSlim io = new(1, 1);
    public JobRepository(string root)
    {
        this.root = Path.GetFullPath(root);
        Directory.CreateDirectory(this.root);
    }

    public async Task SaveAsync(Job job, CancellationToken cancellationToken)
    {
        await io.WaitAsync(cancellationToken);
        var target = Path.Combine(root, job.Id.ToString("N") + ".json");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, job, Json.Options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(temporary, target, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { io.Release(); }
        }
    }

    public async Task<Job> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await io.WaitAsync(cancellationToken);
        try
        {
            var path = Path.Combine(root, id.ToString("N") + ".json");
            if (!File.Exists(path)) throw new KeyNotFoundException("Job not found.");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 65536, FileOptions.Asynchronous);
            return await JsonSerializer.DeserializeAsync<Job>(stream, Json.Options, cancellationToken)
                   ?? throw new InvalidDataException("Stored job is invalid.");
        }
        finally { io.Release(); }
    }

    public IEnumerable<Guid> Ids() => Directory.EnumerateFiles(root, "*.json")
        .Select(Path.GetFileNameWithoutExtension).Where(n => Guid.TryParseExact(n, "N", out _))
        .Select(n => Guid.ParseExact(n!, "N"));

    public static string PreviewFingerprint(Job job) => Json.Hash(JsonSerializer.Serialize(new
    {
        job.Request,
        items = job.Items.OrderBy(p => p.Item.Id).Select(p => new
        {
            p.Item.Id,
            original = p.Original.Fingerprint(),
            candidate = p.Candidate.Fingerprint()
        }),
        job.Diagnostics
    }, Json.Options));
}
