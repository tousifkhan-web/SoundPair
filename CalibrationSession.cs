using System;
using System.Collections.Generic;
using System.Linq;

namespace SoundPair;

/// <summary>
/// Encapsulates Visual Calibration Studio tap state and latency calculation math,
/// decoupled from Avalonia UI controls for unit testability.
/// </summary>
internal sealed class CalibrationSession
{
    public const double HumanReactionCompensationMs = 200.0;
    public const int MaxLatencyMs = 3000;

    public int ActiveSlot { get; set; } // 0 = Global, 1..3 = Slot
    public int NudgeOffsetMs { get; set; }
    public int MeasuredAdjustMs { get; set; }
    public List<double> RecordedRawTaps { get; } = new();

    public void Reset()
    {
        RecordedRawTaps.Clear();
        NudgeOffsetMs = 0;
        MeasuredAdjustMs = 0;
    }

    public int CalculateEffectiveLatency(int globalOffsetMs, int? savedProfileLatency, bool compensateHumanReaction)
    {
        if (RecordedRawTaps.Count == 0)
        {
            if (ActiveSlot == 0)
            {
                return Math.Clamp(globalOffsetMs + NudgeOffsetMs + MeasuredAdjustMs, 0, MaxLatencyMs);
            }
            if (savedProfileLatency.HasValue)
            {
                return Math.Clamp(savedProfileLatency.Value + NudgeOffsetMs + MeasuredAdjustMs, 0, MaxLatencyMs);
            }
            return Math.Clamp(NudgeOffsetMs + MeasuredAdjustMs, 0, MaxLatencyMs);
        }

        double avgRaw = RecordedRawTaps.Average();
        double result = compensateHumanReaction
            ? (avgRaw - HumanReactionCompensationMs)
            : avgRaw;

        result += NudgeOffsetMs + MeasuredAdjustMs;
        int rounded = (int)(Math.Round(result / 5.0, MidpointRounding.AwayFromZero) * 5);
        return Math.Clamp(rounded, 0, MaxLatencyMs);
    }
}
