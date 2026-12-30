using System.Runtime.InteropServices;
using Dextromethorphan.Core.Models;
using Microsoft.ML.OnnxRuntime;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>Runs the two models: one keeps only the singer, the other hears which sounds are sung.</summary>
internal static class WordTimingModels
{
    private static readonly Lock Gate = new();
    private static string? _runtime;

    // The managed library asks Windows for "onnxruntime". Windows ships an older one of its own,
    // so the verified file has to be in the process first.
    private static void LoadRuntime(string folder)
    {
        lock (Gate)
        {
            if (_runtime is not null) return;
            var path = Path.Combine(folder, WordTimingFolder.Runtime);
            if (!NativeLibrary.TryLoad(path, out _)) throw new WordTimingException("Windows could not load onnxruntime.dll. Word timing needs the Microsoft Visual C++ runtime.");
            _runtime = path;
        }
    }

    private static SessionOptions Options()
    {
        // Half the processor is left for playback and the interface.
        var options = new SessionOptions { IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2), LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        // Threads that spin between steps would keep a laptop's fans running for nothing.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    /// <summary>Returns the singer alone, in mono at the same rate.</summary>
    public static float[] IsolateVocals(string folder, float[] left, float[] right, bool useGraphics, Action<double> progress, CancellationToken cancellationToken)
    {
        LoadRuntime(folder);
        using var options = Options();
        if (useGraphics)
        {
            options.EnableMemoryPattern = false;
            // Joining steps together on the graphics card silently returns noise for this model.
            options.AddSessionConfigEntry("ep.dml.disable_graph_fusion", "1");
            options.AppendExecutionProvider("DML", new Dictionary<string, string> { ["performance_preference"] = "high_performance" });
        }
        using var session = new InferenceSession(Path.Combine(folder, WordTimingFolder.Separator), options);
        cancellationToken.ThrowIfCancellationRequested();

        const int piece = SeparatorSpectrogram.PieceLength;
        var (mean, deviation) = Level(left, right);
        var total = Math.Max(left.Length, piece);
        var result = new float[total];
        var weights = new float[total];
        var mix = new float[piece * 2];
        var spectrum = new float[4 * SeparatorSpectrogram.Bins * SeparatorSpectrogram.Frames];
        var vocals = new float[piece];
        var spectrogram = new SeparatorSpectrogram();
        using var run = new RunOptions();
        using var stop = cancellationToken.Register(() => { try { run.Terminate = true; } catch (ObjectDisposedException) { } });
        using var mixInput = OrtValue.CreateTensorValueFromMemory(mix, [1, 2, piece]);
        using var spectrumInput = OrtValue.CreateTensorValueFromMemory(spectrum, [1, 4, SeparatorSpectrogram.Bins, SeparatorSpectrogram.Frames]);

        var starts = Starts(total);
        for (var i = 0; i < starts.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Take(left, starts[i], mix.AsSpan(0, piece));
            Take(right, starts[i], mix.AsSpan(piece));
            spectrogram.Forward(mix.AsSpan(0, piece), mix.AsSpan(piece), spectrum);
            try
            {
                using var outputs = session.Run(run, ["mix", "spectrum"], [mixInput, spectrumInput], ["vocal_spectrum", "vocal_wave"]);
                Array.Clear(vocals);
                spectrogram.AddInverse(outputs[0].GetTensorDataAsSpan<float>(), vocals);
                var wave = outputs[1].GetTensorDataAsSpan<float>();
                for (var s = 0; s < piece; s++) vocals[s] += (wave[s] + wave[piece + s]) * .5f;
            }
            catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
            CheckBelievable(mix, vocals);
            for (var s = 0; s < piece; s++)
            {
                // Pieces fade into each other.
                var weight = Math.Min(s + 1, piece - s) * (2f / piece);
                result[starts[i] + s] += vocals[s] * weight;
                weights[starts[i] + s] += weight;
            }
            progress((i + 1d) / starts.Count);
        }
        for (var s = 0; s < total; s++) result[s] = result[s] / weights[s] * deviation + mean;
        return result.Length == left.Length ? result : result[..left.Length];

        void Take(float[] source, int from, Span<float> target)
        {
            target.Clear();
            var count = Math.Min(target.Length, source.Length - from);
            for (var s = 0; s < count; s++) target[s] = (source[from + s] - mean) / deviation;
        }
    }

    internal static List<int> Starts(int length)
    {
        const int piece = SeparatorSpectrogram.PieceLength, stride = (int)(.9 * piece);
        var starts = new List<int>();
        for (var at = 0; at <= length - piece; at += stride) starts.Add(at);
        if (starts[^1] + piece < length) starts.Add(length - piece);
        return starts;
    }

    private static (float Mean, float Deviation) Level(float[] left, float[] right)
    {
        double sum = 0, squares = 0;
        for (var i = 0; i < left.Length; i++)
        {
            var mono = (left[i] + (double)right[i]) * .5;
            sum += mono;
            squares += mono * mono;
        }
        var mean = sum / left.Length;
        return ((float)mean, (float)(Math.Sqrt(Math.Max(0, squares / left.Length - mean * mean)) + 1e-8));
    }

    /// <summary>One singer cannot be far louder than the song. A faulty graphics driver can say so.</summary>
    internal static void CheckBelievable(ReadOnlySpan<float> mix, ReadOnlySpan<float> vocals)
    {
        double song = 0, singer = 0;
        foreach (var sample in mix) song += sample * (double)sample;
        foreach (var sample in vocals) singer += sample * (double)sample;
        song /= mix.Length;
        singer /= vocals.Length;
        if (!double.IsFinite(singer) || singer > song * 9 + 1e-3) throw new InvalidDataException("The separated vocals are not believable.");
    }

    /// <summary>A score for every sound in every frame. Quick enough for the processor.</summary>
    public static float[] HearSounds(string folder, float[] mel, int melFrames, CancellationToken cancellationToken)
    {
        LoadRuntime(folder);
        using var options = Options();
        using var session = new InferenceSession(Path.Combine(folder, WordTimingFolder.Aligner), options);
        // Pieces of 31 seconds with 3.5 seconds of context at either side.
        const int piece = 2700, context = 300, classes = Pronunciations.Classes, bands = VocalFeatures.Bands;
        var usable = melFrames / 3 * 3;
        var scores = new float[usable / 3 * classes];
        using var run = new RunOptions();
        for (var at = 0; at < usable; at += piece)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = Math.Max(0, at - context);
            var to = Math.Min(usable, at + piece + context);
            var width = to - from;
            var input = new float[bands * width];
            for (var band = 0; band < bands; band++) mel.AsSpan(band * melFrames + from, width).CopyTo(input.AsSpan(band * width));
            using var value = OrtValue.CreateTensorValueFromMemory(input, [1, 1, bands, width]);
            using var outputs = session.Run(run, ["mel"], [value], ["logp"]);
            var count = (Math.Min(usable, at + piece) - at) / 3 * classes;
            outputs[0].GetTensorDataAsSpan<float>().Slice((at - from) / 3 * classes, count).CopyTo(scores.AsSpan(at / 3 * classes));
        }
        return scores;
    }
}
