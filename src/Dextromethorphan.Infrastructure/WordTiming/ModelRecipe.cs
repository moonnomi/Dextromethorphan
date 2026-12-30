using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Dextromethorphan.Infrastructure.WordTiming;

/// <summary>
/// Rebuilds a model from the checkpoint its authors publish. The recipe holds the layout of the
/// model and where each trained weight sits in the checkpoint, but none of the weights. Nothing in
/// the checkpoint is run: only plain numbers at known places are read, and the result has to match
/// its fingerprint exactly.
/// </summary>
internal sealed class ModelRecipe
{
    // Literal: Count bytes of layout. Otherwise Count runs of Width numbers from the checkpoint.
    private readonly record struct Step(bool Literal, bool FromSingle, bool ToSingle, int Factor, long Offset, int Count, int Width, long Next, int Stride);

    private readonly Step[] _steps;
    private readonly byte[] _layout;
    private readonly long _length;
    private readonly byte[] _sha256;

    private ModelRecipe(Step[] steps, byte[] layout, long length, byte[] sha256) => (_steps, _layout, _length, _sha256) = (steps, layout, length, sha256);

    public static ModelRecipe Load(string name)
    {
        using var stream = typeof(ModelRecipe).Assembly.GetManifestResourceStream($"Dextromethorphan.Infrastructure.WordTiming.Recipes.{name}.recipe")
            ?? throw new FileNotFoundException($"The recipe for {name} is missing.");
        return Read(stream);
    }

    internal static ModelRecipe Read(Stream compressed)
    {
        using var unpacked = new GZipStream(compressed, CompressionMode.Decompress);
        using var reader = new BinaryReader(unpacked);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("WTR1"u8)) throw new InvalidDataException("Not a model recipe.");
        var length = reader.ReadInt64();
        var sha256 = reader.ReadBytes(32);
        var steps = new Step[reader.ReadInt32()];
        long literal = 0;
        for (var i = 0; i < steps.Length; i++)
        {
            if (reader.ReadByte() == 0)
            {
                steps[i] = new Step(true, false, false, 1, 0, reader.ReadInt32(), 0, 0, 0);
                literal += steps[i].Count;
            }
            else steps[i] = new Step(false, reader.ReadByte() == 1, reader.ReadByte() == 1, reader.ReadByte(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32());
        }
        var layout = reader.ReadBytes(checked((int)literal));
        if (layout.Length != literal) throw new InvalidDataException("The model recipe is incomplete.");
        return new ModelRecipe(steps, layout, length, sha256);
    }

    /// <summary>Writes the model to <paramref name="target"/>. Throws when it is not the expected one.</summary>
    public async Task BuildAsync(string checkpoint, string target, CancellationToken cancellationToken)
    {
        using var source = File.OpenHandle(checkpoint, options: FileOptions.RandomAccess);
        var available = RandomAccess.GetLength(source);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // One pair of buffers for the whole file, handed back afterwards.
        byte[] input = [], result = [];
        long written = 0;
        try
        {
            var layout = 0;
            foreach (var step in _steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (step.Literal)
                {
                    await Write(_layout.AsMemory(layout, step.Count)).ConfigureAwait(false);
                    layout += step.Count;
                    continue;
                }
                int from = step.FromSingle ? 4 : 2, to = step.ToSingle ? 4 : 2;
                var span = checked((int)((step.Count - 1) * step.Next + (step.Width - 1L) * step.Stride * from + from));
                if (step.Offset < 0 || step.Next < 0 || step.Offset + span > available) throw new InvalidDataException("The model recipe does not fit this file.");
                Need(ref input, span);
                for (var read = 0; read < span;)
                {
                    var count = await RandomAccess.ReadAsync(source, input.AsMemory(read, span - read), step.Offset + read, cancellationToken).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException();
                    read += count;
                }
                var size = checked(step.Count * step.Width * to);
                Need(ref result, size);
                Convert(step, input, result, from, to);
                await Write(result.AsMemory(0, size)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (input.Length > 0) ArrayPool<byte>.Shared.Return(input);
            if (result.Length > 0) ArrayPool<byte>.Shared.Return(result);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (written != _length || !hash.GetHashAndReset().AsSpan().SequenceEqual(_sha256)) throw new InvalidDataException("The rebuilt model is not the expected one.");

        async Task Write(ReadOnlyMemory<byte> bytes)
        {
            hash.AppendData(bytes.Span);
            await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            written += bytes.Length;
        }

        static void Need(ref byte[] buffer, int size)
        {
            if (buffer.Length >= size) return;
            if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
            buffer = ArrayPool<byte>.Shared.Rent(size);
        }
    }

    private static void Convert(Step step, ReadOnlySpan<byte> input, Span<byte> output, int from, int to)
    {
        var at = 0;
        for (var run = 0; run < step.Count; run++)
        {
            var start = (int)(run * step.Next);
            for (var i = 0; i < step.Width; i++, at += to)
            {
                var number = input.Slice(start + i * step.Stride * from, from);
                // Copied bit for bit where nothing changes.
                if (from == to && step.Factor == 1) { number.CopyTo(output[at..]); continue; }
                var value = (step.FromSingle ? BinaryPrimitives.ReadSingleLittleEndian(number) : (float)BinaryPrimitives.ReadHalfLittleEndian(number)) * step.Factor;
                if (step.ToSingle) BinaryPrimitives.WriteSingleLittleEndian(output[at..], value);
                else BinaryPrimitives.WriteHalfLittleEndian(output[at..], (Half)value);
            }
        }
    }
}
