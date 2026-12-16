using System.Buffers.Binary;
using System.Collections.Concurrent;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Graph.Audio;

public sealed record AudioDeviceInfo(int DeviceNumber, string Name);

/// <summary>
/// Full-duplex Windows audio engine using NAudio WaveIn/WaveOut + Opus + VAD + multi-peer mixer.
/// Also handles recording and playing chat Voice Notes.
/// </summary>
public sealed class VoiceEngine : IDisposable
{
    private readonly OpusVoiceCodec _txCodec = new(20000);
    private readonly VoiceActivityDetector _vad = new();
    private readonly ConcurrentDictionary<string, PeerAudioChannel> _peerChannels = new();
    private readonly object _recordLock = new();

    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    private MixingSampleProvider? _mixer;

    private bool _isVoiceActive;
    private bool _isMuted;
    private bool _isDeafened;
    private bool _vadEnabled = true;
    private bool _noiseGateEnabled = true;
    private bool _pushToTalkEnabled;
    private bool _pushToTalkPressed;
    private float _inputGain = 1.0f;
    private int _micDevice = -1;
    private int _speakerDevice = -1;

    // Voice note recording buffer
    private bool _recordingNote;
    private readonly List<byte[]> _noteFrames = [];
    private readonly List<float> _noteLevels = [];
    private WaveOutEvent? _notePlayer;

    public event Action<byte[], float, bool>? EncodedVoiceFrameReady;
    public event Action<float, bool>? LocalMicLevelUpdated;

    public static IReadOnlyList<AudioDeviceInfo> GetInputDevices()
    {
        var list = new List<AudioDeviceInfo> { new(-1, "Default Microphone") };
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            list.Add(new AudioDeviceInfo(i, caps.ProductName));
        }
        return list;
    }

    public static IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var list = new List<AudioDeviceInfo> { new(-1, "Default Speaker") };
        for (int i = 0; i < WaveOut.DeviceCount; i++)
        {
            var caps = WaveOut.GetCapabilities(i);
            list.Add(new AudioDeviceInfo(i, caps.ProductName));
        }
        return list;
    }

    public void Configure(
        int bitrateBps,
        bool vadEnabled,
        float vadThreshold,
        bool noiseGateEnabled,
        bool pushToTalkEnabled,
        float inputGain,
        int micDeviceNumber,
        int speakerDeviceNumber)
    {
        _txCodec.Bitrate = bitrateBps;
        _vadEnabled = vadEnabled;
        _vad.Threshold = vadThreshold;
        _noiseGateEnabled = noiseGateEnabled;
        _pushToTalkEnabled = pushToTalkEnabled;
        _inputGain = Math.Clamp(inputGain, 0.2f, 2.5f);

        var deviceChanged = micDeviceNumber != _micDevice || speakerDeviceNumber != _speakerDevice;
        _micDevice = micDeviceNumber;
        _speakerDevice = speakerDeviceNumber;

        if (deviceChanged && _isVoiceActive)
        {
            StopVoice();
            StartVoice();
        }
    }

    public void SetMuteState(bool isMuted, bool isDeafened)
    {
        _isMuted = isMuted;
        _isDeafened = isDeafened;
    }

    public void SetPushToTalkPressed(bool pressed) => _pushToTalkPressed = pressed;

    public void SetPeerVolume(string peerId, float volume)
    {
        if (_peerChannels.TryGetValue(peerId, out var ch))
            ch.VolumeProvider.Volume = Math.Clamp(volume, 0f, 2f);
    }

    public void StartVoice()
    {
        if (_isVoiceActive)
            return;

        _isVoiceActive = true;
        StartPlaybackPipeline();
        StartCapturePipeline();
    }

    public void StopVoice()
    {
        _isVoiceActive = false;
        if (!_recordingNote)
            StopCapturePipeline();
        StopPlaybackPipeline();
        foreach (var ch in _peerChannels.Values)
            ch.Dispose();
        _peerChannels.Clear();
    }

    public void StartVoiceNoteRecording()
    {
        lock (_recordLock)
        {
            _noteFrames.Clear();
            _noteLevels.Clear();
            _recordingNote = true;
        }
        StartCapturePipeline();
    }

    public (byte[] OpusPayload, int DurationMs, float[] Waveform) StopVoiceNoteRecording()
    {
        lock (_recordLock)
        {
            _recordingNote = false;
            if (!_isVoiceActive)
                StopCapturePipeline();

            var payload = OpusVoiceCodec.PackVoiceNote(_noteFrames);
            var durationMs = _noteFrames.Count * OpusVoiceCodec.FrameDurationMs;
            var waveform = DownsampleWaveform(_noteLevels, 32);
            _noteFrames.Clear();
            _noteLevels.Clear();
            return (payload, durationMs, waveform);
        }
    }

    public void PlayVoiceNote(byte[] packedOpusPayload, Action? onCompleted = null)
    {
        try
        {
            _notePlayer?.Stop();
            _notePlayer?.Dispose();

            var pcm = OpusVoiceCodec.DecodeVoiceNoteToPcm16(packedOpusPayload);
            var provider = new RawSourceWaveStream(new MemoryStream(pcm),
                new WaveFormat(OpusVoiceCodec.SampleRate, 16, OpusVoiceCodec.Channels));

            _notePlayer = new WaveOutEvent { DeviceNumber = _speakerDevice };
            _notePlayer.Init(provider);
            _notePlayer.PlaybackStopped += (_, _) => onCompleted?.Invoke();
            _notePlayer.Play();
        }
        catch
        {
            onCompleted?.Invoke();
        }
    }

    public void FeedRemoteAudio(string peerId, ReadOnlySpan<byte> opusFrame)
    {
        if (!_isVoiceActive || _isDeafened || _mixer is null)
            return;

        var channel = _peerChannels.GetOrAdd(peerId, _ =>
        {
            var decoder = new OpusVoiceCodec();
            var buffer = new BufferedWaveProvider(new WaveFormat(OpusVoiceCodec.SampleRate, 16, OpusVoiceCodec.Channels))
            {
                BufferDuration = TimeSpan.FromMilliseconds(400),
                DiscardOnBufferOverflow = true
            };
            var volume = new VolumeSampleProvider(buffer.ToSampleProvider()) { Volume = 1.0f };
            _mixer.AddMixerInput(volume);
            return new PeerAudioChannel(decoder, buffer, volume);
        });

        var samples = channel.Decoder.DecodeFrame(opusFrame);
        var pcmBytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.AsSpan(i * 2, 2), samples[i]);

        channel.Buffer.AddSamples(pcmBytes, 0, pcmBytes.Length);
    }

    private void StartCapturePipeline()
    {
        if (_waveIn is not null)
            return;

        try
        {
            _waveIn = new WaveInEvent
            {
                DeviceNumber = _micDevice,
                WaveFormat = new WaveFormat(OpusVoiceCodec.SampleRate, 16, OpusVoiceCodec.Channels),
                BufferMilliseconds = OpusVoiceCodec.FrameDurationMs
            };
            _waveIn.DataAvailable += OnMicDataAvailable;
            _waveIn.StartRecording();
        }
        catch
        {
            _waveIn?.Dispose();
            _waveIn = null;
        }
    }

    private void StopCapturePipeline()
    {
        if (_waveIn is null)
            return;
        try
        {
            _waveIn.DataAvailable -= OnMicDataAvailable;
            _waveIn.StopRecording();
            _waveIn.Dispose();
        }
        catch
        {
        }
        _waveIn = null;
        _vad.Reset();
    }

    private void StartPlaybackPipeline()
    {
        if (_waveOut is not null)
            return;

        try
        {
            _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(OpusVoiceCodec.SampleRate, OpusVoiceCodec.Channels))
            {
                ReadFully = true
            };
            _waveOut = new WaveOutEvent
            {
                DeviceNumber = _speakerDevice,
                DesiredLatency = 80
            };
            _waveOut.Init(_mixer);
            _waveOut.Play();
        }
        catch
        {
            _waveOut?.Dispose();
            _waveOut = null;
            _mixer = null;
        }
    }

    private void StopPlaybackPipeline()
    {
        if (_waveOut is null)
            return;
        try
        {
            _waveOut.Stop();
            _waveOut.Dispose();
        }
        catch
        {
        }
        _waveOut = null;
        _mixer = null;
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded < OpusVoiceCodec.FrameBytes)
            return;

        // Process exact 20ms chunks
        Span<short> pcm = stackalloc short[OpusVoiceCodec.FrameSamples];
        for (int offset = 0; offset + OpusVoiceCodec.FrameBytes <= e.BytesRecorded; offset += OpusVoiceCodec.FrameBytes)
        {
            for (int i = 0; i < OpusVoiceCodec.FrameSamples; i++)
                pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(e.Buffer.AsSpan(offset + i * 2, 2));

            var (rms, vadSpeaking) = _vad.ProcessFrame(pcm, _noiseGateEnabled, _inputGain);

            lock (_recordLock)
            {
                if (_recordingNote)
                {
                    _noteFrames.Add(_txCodec.EncodeFrame(pcm));
                    _noteLevels.Add(Math.Clamp(rms * 6f, 0.05f, 1f));
                }
            }

            if (_isVoiceActive)
            {
                var allowTransmit = !_isMuted &&
                    (_pushToTalkEnabled ? _pushToTalkPressed : (!_vadEnabled || vadSpeaking));

                LocalMicLevelUpdated?.Invoke(rms, allowTransmit);

                if (allowTransmit)
                {
                    var encoded = _txCodec.EncodeFrame(pcm);
                    EncodedVoiceFrameReady?.Invoke(encoded, rms, vadSpeaking);
                }
            }
        }
    }

    private static float[] DownsampleWaveform(List<float> source, int targetBars)
    {
        if (source.Count == 0)
            return Enumerable.Repeat(0.15f, targetBars).ToArray();

        var result = new float[targetBars];
        for (int i = 0; i < targetBars; i++)
        {
            var idx = Math.Min(source.Count - 1, (int)((i / (double)targetBars) * source.Count));
            result[i] = MathF.Round(source[idx], 2);
        }
        return result;
    }

    public void Dispose()
    {
        StopVoice();
        _notePlayer?.Dispose();
        _txCodec.Dispose();
    }

    private sealed class PeerAudioChannel(OpusVoiceCodec decoder, BufferedWaveProvider buffer, VolumeSampleProvider volumeProvider) : IDisposable
    {
        public OpusVoiceCodec Decoder { get; } = decoder;
        public BufferedWaveProvider Buffer { get; } = buffer;
        public VolumeSampleProvider VolumeProvider { get; } = volumeProvider;

        public void Dispose() => Decoder.Dispose();
    }
}
