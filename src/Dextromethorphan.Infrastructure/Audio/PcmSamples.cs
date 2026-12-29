namespace Dextromethorphan.Infrastructure.Audio;

// Dispatch once per block. Struct type parameters let the JIT inline the reader
// into both the conversion and metering loops without a per-sample delegate call.
internal interface IPcmSample
{
    static abstract double Read(byte[] data, int index);
}

internal readonly struct Pcm8 : IPcmSample
{
    public static double Read(byte[] data, int index) => (data[index] - 128) / 128d;
}

internal readonly struct Pcm16 : IPcmSample
{
    public static double Read(byte[] data, int index) => BitConverter.ToInt16(data, index) / 32768d;
}

internal readonly struct Pcm24 : IPcmSample
{
    public static double Read(byte[] data, int index)
    {
        var value = data[index] | data[index + 1] << 8 | data[index + 2] << 16;
        return (value << 8 >> 8) / 8388608d;
    }
}

internal readonly struct Pcm32 : IPcmSample
{
    public static double Read(byte[] data, int index) => BitConverter.ToInt32(data, index) / 2147483648d;
}

internal readonly struct Float32 : IPcmSample
{
    public static double Read(byte[] data, int index) => BitConverter.ToSingle(data, index);
}

internal readonly struct Float64 : IPcmSample
{
    public static double Read(byte[] data, int index) => BitConverter.ToDouble(data, index);
}
