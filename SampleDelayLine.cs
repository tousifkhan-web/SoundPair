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
    private readonly int _maxDelayMs;
    private readonly int _maxDelaySamples;
    private readonly int _maxChunkSamples;
    private readonly float[] _ringBuffer;
    private readonly int _capacitySamples;
    private int _writePos;
    private int _currentDelaySamples;
    private volatile int _targetDelaySamples;
    private bool _crossfadeActive;
    private int _crossfadeOldDelaySamples;
    private int _crossfadeNewDelaySamples;
    private int _crossfadeFramePos;
    private readonly object _lock = new();

    private const int CrossfadeFrames = 256; // ~5.3 ms at 48 kHz for click-free delay transitions

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int DelayMs
    {
        get => (int)Math.Round(_targetDelaySamples * 1000.0 / ((long)_sampleRate * _channels));
        set
        {
            int clampedMs = Math.Clamp(value, 0, _maxDelayMs);
            long frames = (long)clampedMs * _sampleRate / 1000L;
            long samples = frames * _channels;
            _targetDelaySamples = (int)Math.Min(samples, _maxDelaySamples);
        }
    }

    public SampleDelayLine(ISampleProvider source, int initialDelayMs = 0, int maxDelayMs = 4500)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _sampleRate = source.WaveFormat.SampleRate;
        _channels = source.WaveFormat.Channels;
        if (_sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(source), "SampleRate must be positive.");
        if (_channels <= 0) throw new ArgumentOutOfRangeException(nameof(source), "Channels must be positive.");

        _maxDelayMs = Math.Clamp(maxDelayMs, 500, 4000);
        long maxFrames = (long)_maxDelayMs * _sampleRate / 1000L;
        const long headroomFrames = 4096L;
        long totalSamplesLong = (maxFrames + headroomFrames) * _channels;
        if (totalSamplesLong > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxDelayMs), "Requested delay capacity exceeds maximum buffer size.");

        _capacitySamples = (int)totalSamplesLong;
        _maxDelaySamples = (int)(maxFrames * _channels);
        _maxChunkSamples = Math.Max(_channels, ((_capacitySamples - _maxDelaySamples) / _channels) * _channels);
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
        int totalCount = buffer.Length;
        if (totalCount == 0) return 0;

        int read = _source.Read(buffer);
        if (read < totalCount)
        {
            buffer.Slice(read).Clear();
        }

        lock (_lock)
        {
            int offset = 0;
            while (offset < totalCount)
            {
                int chunkCount = Math.Min(_maxChunkSamples, totalCount - offset);
                ProcessChunkLocked(buffer.Slice(offset, chunkCount));
                offset += chunkCount;
            }
        }

        return totalCount;
    }

    private void ProcessChunkLocked(Span<float> chunk)
    {
        int count = chunk.Length;
        int targetDelay = _targetDelaySamples;

        if (!_crossfadeActive && targetDelay != _currentDelaySamples)
        {
            _crossfadeActive = true;
            _crossfadeOldDelaySamples = _currentDelaySamples;
            _crossfadeNewDelaySamples = targetDelay;
            _crossfadeFramePos = 0;
        }
        else if (_crossfadeActive && targetDelay != _crossfadeNewDelaySamples)
        {
            // Retarget cleanly if DelayMs changed mid-crossfade
            _crossfadeOldDelaySamples = _crossfadeNewDelaySamples;
            _crossfadeNewDelaySamples = targetDelay;
            _crossfadeFramePos = 0;
        }

        // Write incoming samples into the circular ring buffer
        for (int i = 0; i < count; i++)
        {
            _ringBuffer[_writePos] = chunk[i];
            _writePos++;
            if (_writePos >= _capacitySamples)
            {
                _writePos = 0;
            }
        }

        if (!_crossfadeActive)
        {
            ReadFromRing(chunk, _currentDelaySamples);
            return;
        }

        int totalFrames = count / _channels;
        int oldBase = _writePos - count - _crossfadeOldDelaySamples;
        int newBase = _writePos - count - _crossfadeNewDelaySamples;

        int f = 0;
        for (; f < totalFrames && _crossfadeFramePos < CrossfadeFrames; f++)
        {
            float t = (float)(_crossfadeFramePos + 1) / CrossfadeFrames;
            int sampleBase = f * _channels;
            for (int ch = 0; ch < _channels; ch++)
            {
                int oldIdx = WrapIndex(oldBase + sampleBase + ch);
                int newIdx = WrapIndex(newBase + sampleBase + ch);
                chunk[sampleBase + ch] = (_ringBuffer[oldIdx] * (1.0f - t)) + (_ringBuffer[newIdx] * t);
            }
            _crossfadeFramePos++;
        }

        int completedSamples = f * _channels;
        for (int i = completedSamples; i < count; i++)
        {
            chunk[i] = _ringBuffer[WrapIndex(newBase + i)];
        }

        if (_crossfadeFramePos >= CrossfadeFrames)
        {
            _crossfadeActive = false;
            _currentDelaySamples = _crossfadeNewDelaySamples;
        }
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
