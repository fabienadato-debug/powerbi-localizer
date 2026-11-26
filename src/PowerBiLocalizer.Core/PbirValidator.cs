using System.Diagnostics;
using System.Text.Json;

namespace PowerBiLocalizer.Core;

public sealed class PbirValidator : IReportValidator
{
    public async Task<IReadOnlyList<Diagnostic>> ValidateAsync(ItemDefinition original, ItemDefinition candidate,
        CancellationToken cancellationToken)
    {
        var before = await RunAsync(original, cancellationToken);
        var after = await RunAsync(candidate, cancellationToken);
        var diagnostics = new List<Diagnostic>();
        foreach (var finding in after)
        {
            var baseline = before.Contains(finding);
            diagnostics.Add(new((baseline ? "baseline/" : "regression/") + finding.Code,
                finding.Message, !baseline && finding.Severity == "error"));
        }
        return diagnostics;
    }

    private static async Task<HashSet<Finding>> RunAsync(ItemDefinition definition, CancellationToken cancellationToken)
    {
        definition.Validate();
        var scratch = Path.Combine(Path.GetTempPath(), "powerbi-localizer-validation-" + Guid.NewGuid().ToString("N"));
        var report = Path.Combine(scratch, "report.Report");
        Directory.CreateDirectory(report);
        try
        {
            foreach (var part in definition.Parts.Where(p => p.Path != ".platform"))
            {
                var path = Path.Combine(report, part.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, part.Bytes(), cancellationToken);
            }
            var start = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "powerbi-report-author",
                WorkingDirectory = scratch,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in OperatingSystem.IsWindows()
                         ? new[] { "/d", "/c", "powerbi-report-author validate report.Report --out validation.json" }
                         : new[] { "validate", "report.Report", "--out", "validation.json" })
                start.ArgumentList.Add(arg);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the PBIR validator.");
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(true); throw; }
            _ = await stdout;
            _ = await stderr;
            var resultPath = Path.Combine(scratch, "validation.json");
            if (!File.Exists(resultPath))
                throw new InvalidOperationException("PBIR validator produced no result. Install powerbi-report-author and check its version.");
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath, cancellationToken));
            var data = result.RootElement.GetProperty("data");
            var status = data.GetProperty("result").GetString();
            if (status is not ("failed" or "succeeded" or "succeededWithWarnings"))
                throw new InvalidDataException($"Unknown PBIR validator result: {status}.");
            var findings = new HashSet<Finding>();
            if (data.TryGetProperty("diagnostics", out var codes))
                foreach (var code in codes.EnumerateObject())
                    foreach (var item in code.Value.GetProperty("items").EnumerateArray())
                    {
                        var message = item.GetProperty("message").GetString()!.Replace(report, "<report>", StringComparison.OrdinalIgnoreCase);
                        var file = item.TryGetProperty("file", out var f) ? f.GetString() ?? "" : "";
                        file = file.Replace(report, "<report>", StringComparison.OrdinalIgnoreCase);
                        findings.Add(new(code.Name, code.Value.GetProperty("severity").GetString()!, file, message));
                    }
            if (status == "failed" && !findings.Any(f => f.Severity == "error"))
                throw new InvalidDataException("PBIR validator failed without actionable error diagnostics.");
            return findings;
        }
        finally { Directory.Delete(scratch, true); }
    }

    private sealed record Finding(string Code, string Severity, string File, string Message);
}
