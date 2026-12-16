using Graph.Audio;
using Xunit;

namespace Graph.Tests;

public class AudioAndVadTests
{
    [Fact]
    public void OpusVoiceCodec_EncodesAndDecodes_20msFrame()
    {
        using var codec = new OpusVoiceCodec(20000);
        var pcm = new short[OpusVoiceCodec.FrameSamples];
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / OpusVoiceCodec.SampleRate) * 8000);

        var encoded = codec.EncodeFrame(pcm);
        Assert.InRange(encoded.Length, 4, 250); // Very compact low-bandwidth frame

        var decoded = codec.DecodeFrame(encoded);
        Assert.Equal(OpusVoiceCodec.FrameSamples, decoded.Length);

        // PLC check (empty frame)
        var plc = codec.DecodeFrame(ReadOnlySpan<byte>.Empty);
        Assert.Equal(OpusVoiceCodec.FrameSamples, plc.Length);
    }

    [Fact]
    public void VoiceActivityDetector_GatesSilenceAndDetectsSpeech()
    {
        var vad = new VoiceActivityDetector { Threshold = 0.02f, HangoverFrameCount = 2 };

        var silence = new short[OpusVoiceCodec.FrameSamples];
        var (rmsSilence, speakingSilence) = vad.ProcessFrame(silence, applyNoiseGate: true);
        Assert.False(speakingSilence);
        Assert.True(rmsSilence < 0.001f);

        var loud = new short[OpusVoiceCodec.FrameSamples];
        for (int i = 0; i < loud.Length; i++)
            loud[i] = (short)(Math.Sin(2 * Math.PI * 300 * i / OpusVoiceCodec.SampleRate) * 12000);

        var (rmsLoud, speakingLoud) = vad.ProcessFrame(loud, applyNoiseGate: true);
        Assert.True(speakingLoud);
        Assert.True(rmsLoud > 0.05f);
    }
}
