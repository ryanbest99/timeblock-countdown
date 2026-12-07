using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Countdown;

internal sealed class CompletionSound : IDisposable
{
    private const int SampleRate = 22_050;
    private const double Volume = 0.18;
    private const uint Async = 0x0001;
    private const uint NoDefault = 0x0002;
    private const uint FromMemory = 0x0004;
    private const uint Loop = 0x0008;

    private GCHandle waveform;
    private bool playing;
    private bool disposed;

    public void Start()
    {
        if (disposed || playing)
        {
            return;
        }

        if (!waveform.IsAllocated)
        {
            // WinMM can still read the buffer after asynchronous playback has started.
            waveform = GCHandle.Alloc(CreateWave(), GCHandleType.Pinned);
        }

        playing = PlaySound(waveform.AddrOfPinnedObject(), IntPtr.Zero, Async | NoDefault | FromMemory | Loop);
    }

    public void Stop()
    {
        if (playing && PlaySound(IntPtr.Zero, IntPtr.Zero, 0))
        {
            playing = false;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        Stop();
        if (waveform.IsAllocated && !playing)
        {
            waveform.Free();
        }

        disposed = true;
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(IntPtr sound, IntPtr module, uint flags);

    private static byte[] CreateWave()
    {
        const int frameCount = SampleRate * 3 / 2;
        const int dataLength = frameCount * sizeof(short);
        using var stream = new MemoryStream(44 + dataLength);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // Mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);

        for (var frame = 0; frame < frameCount; frame++)
        {
            var time = frame / (double)SampleRate;
            var melody = SampleTone(time, 0, 0.16, 523.25) + SampleTone(time, 0.22, 0.20, 659.25);
            writer.Write((short)(melody * short.MaxValue * Volume));
        }

        return stream.GetBuffer();
    }

    private static double SampleTone(double time, double start, double duration, double frequency)
    {
        var elapsed = time - start;
        if (elapsed < 0 || elapsed >= duration)
        {
            return 0;
        }

        var fadeIn = Math.Min(elapsed / 0.02, 1);
        var fadeOut = Math.Min((duration - elapsed) / 0.07, 1);
        return Math.Sin(Math.Tau * frequency * elapsed) * fadeIn * fadeOut;
    }
}
