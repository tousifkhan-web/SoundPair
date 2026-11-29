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
                return Math.Max(0, globalOffsetMs + NudgeOffsetMs + MeasuredAdjustMs);
            }
            if (savedProfileLatency.HasValue)
            {
                return Math.Max(0, savedProfileLatency.Value + NudgeOffsetMs + MeasuredAdjustMs);
            }
            return Math.Max(0, NudgeOffsetMs + MeasuredAdjustMs);
        }

        double avgRaw = RecordedRawTaps.Average();
        double result = compensateHumanReaction
            ? Math.Max(0, avgRaw - HumanReactionCompensationMs)
            : avgRaw;

        result += NudgeOffsetMs + MeasuredAdjustMs;
        return Math.Max(0, (int)(Math.Round(result / 5.0) * 5));
    }
}
