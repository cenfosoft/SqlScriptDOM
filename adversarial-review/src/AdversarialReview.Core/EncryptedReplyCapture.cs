using System.Diagnostics;
using System.Text.Json;

namespace AdversarialReview;

public sealed class EncryptedReplyCapture(string directory, string openSslExecutable)
{
    public async Task SaveAsync(ReviewRun run, ReviewRound round, string reason, string response)
    {
        string target = Path.Combine(directory, "malformed-response.cms");
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.partial");
        var start = new ProcessStartInfo(openSslExecutable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true,
            ArgumentList = { "cms", "-encrypt", "-binary", "-aes-256-gcm", "-outform", "DER", "-out", temporary,
                Path.Combine(directory, "recipient.pem") }
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows())
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using Process process = Process.Start(start) ?? throw new IOException("Could not start encryption.");
        try
        {
            // Only OpenSSL's ciphertext touches disk. Never forward its stderr into review.log.
            Task drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await using (Stream input = process.StandardInput.BaseStream)
            {
                await JsonSerializer.SerializeAsync(input, new
                {
                    run.Repository, run.PullRequest, run.HeadSha, run.ConfigurationSha, run.WorkflowRunId, run.RunAttempt,
                    round = round.Number, round.Provider, round.Model, reason, response
                }, Contracts.JsonOptions, timeout.Token);
            }
            await Task.WhenAll(drain, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0) throw new IOException($"CMS encryption failed (exit {process.ExitCode}).");
            File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            File.Delete(temporary);
        }
    }
}
