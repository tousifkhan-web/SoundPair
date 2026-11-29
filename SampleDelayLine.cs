using System;
using NAudio.Wave;

namespace SoundPair;

/// <summary>
/// Circular float[] delay line implementing ISampleProvider for glitch-free, real-time
/// per-speaker audio delay adjustments without flushing BufferedWaveProvider.
/// </summary>
internal sealed class SampleDelayLine : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float[] _ringBuffer;
    private readonly int _capacitySamples;
    private int _writePos;
    private int _currentDelaySamples;
    private volatile int _targetDelaySamples;
    private readonly object _lock = new();

    private const int CrossfadeFrames = 256; // ~5.3 ms at 48 kHz for click-free delay transitions

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int DelayMs
    {
        get => (int)Math.Round(_targetDelaySamples * 1000.0 / (_sampleRate * _channels));
        set
        {
            int clampedMs = Math.Clamp(value, 0, 4000);
            int frames = (int)((long)clampedMs * _sampleRate / 1000);
            _targetDelaySamples = Math.Min(frames * _channels, _capacitySamples - _channels);
        }
    }

    public SampleDelayLine(ISampleProvider source, int initialDelayMs = 0, int maxDelayMs = 4500)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _sampleRate = source.WaveFormat.SampleRate;
        _channels = source.WaveFormat.Channels;

        int maxFrames = (int)((long)Math.Max(maxDelayMs, 500) * _sampleRate / 1000);
        _capacitySamples = (maxFrames + 4096) * _channels;
        _ringBuffer = new float[_capacitySamples];

        DelayMs = initialDelayMs;
        _currentDelaySamples = _targetDelaySamples;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public int Read(Span<float> buffer)
    {
        int count = buffer.Length;
        int read = _source.Read(buffer);
        if (read < count)
        {
            buffer.Slice(read).Clear();
        }

        lock (_lock)
        {
            int targetDelay = _targetDelaySamples;
            int currentDelay = _currentDelaySamples;

            // Write incoming samples into the circular ring buffer
            for (int i = 0; i < count; i++)
            {
                _ringBuffer[_writePos] = buffer[i];
                _writePos++;
                if (_writePos >= _capacitySamples)
                {
                    _writePos = 0;
                }
            }

            if (currentDelay == targetDelay)
            {
                ReadFromRing(buffer, currentDelay);
            }
            else
            {
                // Crossfade smoothly between old delay offset and new delay offset to avoid clicks
                int fadeSamples = Math.Min(count, CrossfadeFrames * _channels);
                int oldBase = _writePos - count - currentDelay;
                int newBase = _writePos - count - targetDelay;

                for (int i = 0; i < fadeSamples; i++)
                {
                    int oldIdx = WrapIndex(oldBase + i);
                    int newIdx = WrapIndex(newBase + i);
                    float t = (float)(i + 1) / fadeSamples;
                    buffer[i] = (_ringBuffer[oldIdx] * (1.0f - t)) + (_ringBuffer[newIdx] * t);
                }

                for (int i = fadeSamples; i < count; i++)
                {
                    buffer[i] = _ringBuffer[WrapIndex(newBase + i)];
                }

                _currentDelaySamples = targetDelay;
            }
        }

        return count;
    }

    private void ReadFromRing(Span<float> buffer, int delaySamples)
    {
        int readStart = _writePos - buffer.Length - delaySamples;
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = _ringBuffer[WrapIndex(readStart + i)];
        }
    }

    private int WrapIndex(int idx)
    {
        int mod = idx % _capacitySamples;
        return mod < 0 ? mod + _capacitySamples : mod;
    }
}
