namespace Graph.Audio;

/// <summary>
/// Lightweight high-pass noise gate and Voice Activity Detector (VAD)
/// so silence produces zero network packets (DTX).
/// </summary>
public sealed class VoiceActivityDetector
{
    private float _prevIn;
    private float _prevOut;
    private int _hangoverFrames;

    public float Threshold { get; set; } = 0.015f;
    public int HangoverFrameCount { get; set; } = 12; // ~240 ms at 20 ms/frame

    /// <summary>
    /// Processes PCM16 samples in-place (optional 80Hz high-pass filter) and returns
    /// normalized RMS level plus whether speech is active.
    /// </summary>
    public (float RmsLevel, bool IsSpeaking) ProcessFrame(Span<short> samples, bool applyNoiseGate, float gain = 1.0f)
    {
        if (samples.IsEmpty)
            return (0f, false);

        double sumSquares = 0;
        const float alpha = 0.968f; // ~80 Hz high-pass at 16 kHz

        for (int i = 0; i < samples.Length; i++)
        {
            var x = (samples[i] / 32768f) * gain;
            if (applyNoiseGate)
            {
                var y = alpha * (_prevOut + x - _prevIn);
                _prevIn = x;
                _prevOut = y;
                x = y;
            }

            var clamped = Math.Clamp(x, -1f, 1f);
            samples[i] = (short)(clamped * 32767f);
            sumSquares += clamped * clamped;
        }

        var rms = (float)Math.Sqrt(sumSquares / samples.Length);
        if (rms >= Threshold)
        {
            _hangoverFrames = HangoverFrameCount;
            return (rms, true);
        }

        if (_hangoverFrames > 0)
        {
            _hangoverFrames--;
            return (rms, true);
        }

        return (rms, false);
    }

    public void Reset()
    {
        _prevIn = 0;
        _prevOut = 0;
        _hangoverFrames = 0;
    }
}
