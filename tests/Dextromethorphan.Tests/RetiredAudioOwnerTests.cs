using System.IO;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Audio.Dsp;
using NAudio.Wave;

namespace Dextromethorphan.Tests;

public sealed class RetiredAudioOwnerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShutdownWaitsForOutgoingDecoderAfterNaturalPromotion(bool dsp, bool unloadFirst)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("dextro-retired-stream-");
        var previous = CreateTrack(folder, "previous");
        var next = CreateTrack(folder, "next");
        var outgoing = new WaveFileReader(previous.Path);
        var heldOwner = new GatedDecoderOwner(outgoing);
        using var incoming = new WaveFileReader(next.Path);
        await using var engine = new WasapiAudioEngine(null, registerEndpointNotifications: false);
        Task? shutdown = null;
        try
        {
            if (dsp)
            {
                var pipeline = new TransitionSampleProvider(outgoing.ToSampleProvider(), 16, owner: heldOwner, initialTrack: previous);
                pipeline.QueueNext(incoming.ToSampleProvider(), 16, incoming, track: next);
                engine.InstallDspPipelineForTest(pipeline, previous);
                Assert.Equal(20, pipeline.Read(new float[20], 0, 20));
            }
            else
            {
                var pipeline = new DirectGaplessWaveProvider(outgoing, heldOwner, previous);
                pipeline.QueueNext(incoming, incoming, next);
                engine.InstallDirectPipelineForTest(pipeline, previous);
                Assert.Equal(40, pipeline.Read(new byte[40], 0, 40));
            }

            Assert.Same(next, engine.Snapshot.Track);
            await heldOwner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (unloadFirst)
                await Task.Run(() => engine.UnloadAsync(token), token).WaitAsync(TimeSpan.FromSeconds(5), token);

            var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = Task.Run(async () =>
            {
                var pending = engine.DisposeAsync();
                disposalStarted.SetResult();
                await pending;
            }, token);
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            // A second writer cannot open the retired file while its decoder is gated.
            Assert.Throws<IOException>(() =>
            {
                using var locked = File.Open(previous.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            Assert.NotSame(shutdown, await Task.WhenAny(shutdown, Task.Delay(100, token)));
        }
        finally
        {
            heldOwner.Release.Set();
            if (shutdown is not null) await shutdown.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (heldOwner.Entered.Task.IsCompleted)
                await heldOwner.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.Equal(1, heldOwner.DisposeCount);
        using (File.Open(previous.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        incoming.Dispose();
        folder.Delete(recursive: true);
    }

    private static Track CreateTrack(DirectoryInfo folder, string name)
    {
        var path = Path.Combine(folder.FullName, name + ".wav");
        using var wav = new WaveFileWriter(path, new WaveFormat(8000, 16, 2));
        wav.WriteSamples(Enumerable.Repeat((short)1000, 16).ToArray(), 0, 16);
        return new Track { Path = path, Title = name, Duration = TimeSpan.FromMilliseconds(1) };
    }

    private sealed class GatedDecoderOwner(WaveFileReader reader) : IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public int DisposeCount;
        public void Dispose()
        {
            Interlocked.Increment(ref DisposeCount);
            Entered.TrySetResult();
            try
            {
                Release.Wait(TimeSpan.FromSeconds(15));
                reader.Dispose();
            }
            finally { Finished.TrySetResult(); }
        }
    }
}
