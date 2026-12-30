using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>
/// Runs the timing in a second, short-lived copy of the app. It needs a few gigabytes for some
/// seconds; when the copy ends, Windows gets all of it back at once, and the player never has to
/// stop for a clean-up or share a process with the graphics driver.
/// </summary>
public static class WordTimingHelper
{
    public const string Argument = "--time-words";
    private const string Executable = "Dextromethorphan.exe";
    private static readonly UTF8Encoding Utf8 = new(false);

    internal sealed class StoppedException(string message) : Exception(message);

    private sealed record Request(string Folder, string Path, string? MediaPath, string? CueSheetPath, TimeSpan Start, TimeSpan? End, string? Codec, string Lyrics, bool UseGraphics);

    private enum Kind { Progress, Warning, Done, Refused, Failed }

    private sealed record Message(Kind Kind, string? Text = null, WordTimingStage Stage = default, double Fraction = 0);

    internal static async Task<string> TimeAsync(string folder, Track track, string lyrics, bool useGraphics, IProgress<WordTimingProgress>? progress, Action<string> warn, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Executable), Argument)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8
            }
        };
        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        try
        {
            // Music and the interface come first.
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var request = new Request(folder, track.Path, track.MediaPath, track.CueSheetPath, track.SegmentStart, track.SegmentEnd, track.Codec, lyrics, useGraphics);
            // Its input stays open: when this app goes away, however that happens, the helper sees it close and ends too.
            try
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), cancellationToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) { throw new StoppedException("The word timing helper stopped before it began."); }
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                // Drivers and libraries may print lines of their own.
                if (!line.StartsWith('{')) continue;
                Message? message;
                try { message = JsonSerializer.Deserialize<Message>(line); }
                catch (JsonException) { continue; }
                switch (message?.Kind)
                {
                    case Kind.Progress: progress?.Report(new(message.Stage, message.Fraction)); break;
                    case Kind.Warning: warn(message.Text ?? ""); break;
                    case Kind.Done: return message.Text ?? "";
                    case Kind.Refused: throw new WordTimingException(message.Text ?? "The words could not be timed.");
                    case Kind.Failed: throw new InvalidOperationException(message.Text);
                }
            }
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            throw new StoppedException($"The word timing helper stopped early (0x{process.ExitCode:X8}).");
        }
        finally
        {
            try { process.Kill(); } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            // Until it is really gone it holds its files and the graphics card's memory. WaitForExitAsync
            // returns as soon as an exit code is set, which is some tenths of a second too early.
            await Task.Run(() => process.WaitForExit(5000), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>The helper's own side. Returns the exit code.</summary>
    public static int Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
        void Send(Message message) { lock (output) output.WriteLine(JsonSerializer.Serialize(message)); }
        try
        {
            if (input.ReadLine() is not { } line || JsonSerializer.Deserialize<Request>(line) is not { } request) return 2;
            new Thread(() =>
            {
                try { while (input.ReadLine() is not null) { } } catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
                Environment.Exit(3);
            }) { IsBackground = true }.Start();
            var track = new Track { Path = request.Path, Title = "", MediaPath = request.MediaPath, CueSheetPath = request.CueSheetPath, SegmentStart = request.Start, SegmentEnd = request.End, Codec = request.Codec ?? "" };
            var timed = Task.Run(() => WordTimingJob.RunAsync(request.Folder, track, request.Lyrics, request.UseGraphics,
                value => Send(new(Kind.Progress, null, value.Stage, value.Fraction)), text => Send(new(Kind.Warning, text)), CancellationToken.None)).GetAwaiter().GetResult();
            Send(new(Kind.Done, timed));
            return 0;
        }
        catch (WordTimingException exception) { Send(new(Kind.Refused, exception.Message)); }
        catch (Exception exception) { Send(new(Kind.Failed, exception.GetBaseException().Message)); }
        return 1;
    }
}
