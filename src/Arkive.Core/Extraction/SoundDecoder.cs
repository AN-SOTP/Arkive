using System.ComponentModel;
using System.Diagnostics;

namespace Arkive.Core.Extraction;

/// <summary>
/// Runs the external sound decoder (vgmstream) on one .wem file and writes a .wav beside the export's other files.
/// The clip is decoded once from start to end: a loop inside it is not played again and nothing is faded.
/// </summary>
internal static class SoundDecoder
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    /// <exception cref="InvalidDataException">The decoder could not read the audio.</exception>
    /// <exception cref="InvalidOperationException">The decoder did not start.</exception>
    public static async Task DecodeAsync(string decoder, string wemPath, string wavPath, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(decoder)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(decoder)!,
        };
        start.ArgumentList.Add("-i"); // play through once, whatever loop the file names
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add(wavPath);
        start.ArgumentList.Add(wemPath);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("The sound decoder did not start.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException($"The sound decoder did not start: {exception.Message}", exception);
        }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Limit);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It ended by itself in the meantime.
                }
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidDataException($"The sound decoder did not finish within {Limit.TotalMinutes:N0} minutes.");
            }
            var message = (await errors.ConfigureAwait(false)).Trim();
            await output.ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(wavPath))
                throw new InvalidDataException($"The sound could not be decoded: {(message.Length > 0 ? message : $"exit code {process.ExitCode}")}");
        }
    }
}
