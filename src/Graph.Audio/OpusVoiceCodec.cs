using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;

namespace Graph.Audio;

/// <summary>
/// Wideband (16 kHz, 20 ms) Opus codec wrapper tuned for minimal bandwidth and low CPU usage.
/// </summary>
public sealed class OpusVoiceCodec : IDisposable
{
    public const int SampleRate = 16000;
    public const int Channels = 1;
    public const int FrameDurationMs = 20;
    public const int FrameSamples = SampleRate * FrameDurationMs / 1000; // 320 samples
    public const int FrameBytes = FrameSamples * 2; // 640 bytes PCM16

    private readonly IOpusEncoder _encoder;
    private readonly IOpusDecoder _decoder;
    private readonly byte[] _encodeScratch = new byte[1275];

    public OpusVoiceCodec(int bitrateBps = 20000)
    {
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = Math.Clamp(bitrateBps, 8000, 64000);
        _encoder.Complexity = 5; // Balanced low CPU
        _encoder.UseVBR = true;
        _encoder.UseDTX = true;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;

        _decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
    }

    public int Bitrate
    {
        get => _encoder.Bitrate;
        set => _encoder.Bitrate = Math.Clamp(value, 8000, 64000);
    }

    public byte[] EncodeFrame(ReadOnlySpan<short> pcmSamples)
    {
        if (pcmSamples.Length != FrameSamples)
            throw new ArgumentException($"Expected {FrameSamples} samples, got {pcmSamples.Length}.", nameof(pcmSamples));

        var len = _encoder.Encode(pcmSamples, FrameSamples, _encodeScratch, _encodeScratch.Length);
        return _encodeScratch.AsSpan(0, len).ToArray();
    }

    public short[] DecodeFrame(ReadOnlySpan<byte> opusPacket)
    {
        var output = new short[FrameSamples];
        if (opusPacket.IsEmpty)
        {
            // Packet Loss Concealment (PLC)
            _decoder.Decode(ReadOnlySpan<byte>.Empty, output, FrameSamples, false);
            return output;
        }

        _decoder.Decode(opusPacket, output, FrameSamples, false);
        return output;
    }

    /// <summary>
    /// Packs a list of encoded Opus frames into a compact binary voice-note payload.
    /// </summary>
    public static byte[] PackVoiceNote(IReadOnlyList<byte[]> frames)
    {
        using var ms = new MemoryStream();
        Span<byte> lenBuf = stackalloc byte[2];
        foreach (var frame in frames)
        {
            if (frame.Length > ushort.MaxValue)
                continue;
            BinaryPrimitives.WriteUInt16BigEndian(lenBuf, (ushort)frame.Length);
            ms.Write(lenBuf);
            ms.Write(frame);
        }
        return ms.ToArray();
    }

    public static byte[] DecodeVoiceNoteToPcm16(ReadOnlySpan<byte> packedPayload)
    {
        using var codec = new OpusVoiceCodec();
        using var pcmStream = new MemoryStream();
        Span<byte> sampleBytes = stackalloc byte[FrameBytes];

        var pos = 0;
        while (pos + 2 <= packedPayload.Length)
        {
            var frameLen = BinaryPrimitives.ReadUInt16BigEndian(packedPayload.Slice(pos, 2));
            pos += 2;
            if (pos + frameLen > packedPayload.Length)
                break;

            var pcm = codec.DecodeFrame(packedPayload.Slice(pos, frameLen));
            pos += frameLen;

            for (int i = 0; i < pcm.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(sampleBytes.Slice(i * 2, 2), pcm[i]);

            pcmStream.Write(sampleBytes);
        }

        return pcmStream.ToArray();
    }

    public void Dispose()
    {
        (_encoder as IDisposable)?.Dispose();
        (_decoder as IDisposable)?.Dispose();
    }
}
