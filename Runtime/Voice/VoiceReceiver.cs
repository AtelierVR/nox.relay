using System;
using System.Collections.Generic;
using Nox.Audio.Players;
using Nox.CCK.Utils;
using Nox.Flux;
using UnityEngine;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Relay.Runtime.Voice {
	/// <summary>
	/// Plays a remote voice stream: the received packets are decoded and written into a circular
	/// <see cref="AudioClip"/>, mirroring how Unity's Microphone exposes captured audio. Loop an
	/// <see cref="AudioSource"/> on <see cref="Clip"/> to hear it.
	/// </summary>
	/// <remarks>
	/// Datagrams are reordered, duplicated and lost, so every packet carries the slot it holds in the
	/// sender's timeline (<see cref="Receive"/>), and the playout asks for the next slot once per frame
	/// duration (<see cref="PopFrame"/>). The pending buffer restores the sender's order, ignores a
	/// retransmission, conceals a slot that never arrived instead of delaying the ones after it, and pads
	/// with silence when the stream stops. Its depth is bounded
	/// (<see cref="Settings.MaxBufferedFrames"/>): beyond it the playout resynchronizes on the newest
	/// packet rather than growing the latency.
	/// </remarks>
	public class VoiceReceiver : IDisposable, ICapturedAudio {
		public class Settings {
			public int Channels = 1;
			public float FrameDurationMs = VoiceConstants.DefaultFrameDurationMs;

			/// <summary>Length of the circular playback buffer, in seconds.</summary>
			public float RingBufferSeconds = 1f;

			/// <summary>
			/// Slots the pending buffer accepts ahead of the playout, so a burst cannot grow the latency;
			/// a packet further ahead resynchronizes the timeline instead.
			/// </summary>
			public int MaxBufferedFrames = 25;

			/// <summary>
			/// Beyond this long without a packet, a hole comes from the sender's voice gate: write real
			/// silence and wait for the stream to lock a new timeline.
			/// </summary>
			public float ConcealMaxSilenceMs = 150f;

			/// <summary>
			/// Missing slots in a row concealed with PLC. Beyond that a hole is padded with silence: a long
			/// PLC tail drones, and the slots in between are lost anyway.
			/// </summary>
			public int MaxConcealedFrames = 3;

			/// <summary>
			/// Gain applied to the RMS when computing <see cref="Level"/>. The default normalizes a
			/// full-scale sine (RMS = 1/sqrt 2) to 1, so the level follows the amplitude instead of
			/// saturating as soon as the input is loud.
			/// </summary>
			public float LevelGain = 1.41421f;
		}

		public AudioClip Clip { get; private set; }

		public int Position => _writePosition;

		/// <summary>Slots received but not played yet: the jitter cushion currently held.</summary>
		public int BufferedFrames => _pending.Count;

		/// <summary>
		/// Level of the slot currently played by the audio output, in the 0-1 range (silence to full
		/// scale). Set <see cref="ReadPosition"/> to the output read head (<c>AudioSource.timeSamples</c>)
		/// so indicators follow what is heard instead of what was just written.
		/// </summary>
		public float Level {
			get {
				if (_frameLevels.Length == 0)
					return 0f;

				var position = _readPosition < 0
					? _writePosition
					: _readPosition;

				return _frameLevels[position / _frameSize % _frameLevels.Length];
			}
		}

		/// <summary>
		/// Sample position played by the output, in <see cref="Clip"/> coordinates. Negative means "not
		/// playing": <see cref="Level"/> then reports the slot just written.
		/// </summary>
		public int ReadPosition {
			get => _readPosition;
			set => _readPosition = value;
		}

		private readonly Settings _settings;
		private readonly IAudioDecoder _decoder;
		private readonly int _channels;
		private readonly int _frameSize;
		private readonly int _maxFrameSize;
		private readonly float[] _frameBuffer;
		private readonly float[] _frameLevels;

		/// <summary>Slots received but not played yet, keyed by the sender's frame index. A null payload is
		/// a slot the sender announced as silence, which keeps the timeline continuous.</summary>
		private readonly Dictionary<int, byte[]> _pending = new();

		private float[] _writeBuffer;
		private int _writePosition;
		private int _readPosition = -1;
		private int _nextIndex   = -1;
		private int _concealed;
		private int _slotsSincePacket;
		private bool _disposed;
		public VoiceReceiver(int sampleRate, Settings settings = null, string clipName = "VoiceReceiver") {
			_settings = settings ?? new Settings();

			VoiceConstants.ValidateSampleRate(sampleRate);
			VoiceConstants.ValidateChannels(_settings.Channels);
			VoiceConstants.ValidateFrameDuration(_settings.FrameDurationMs);

			_channels  = _settings.Channels;
			_frameSize = VoiceConstants.FrameSize(sampleRate, _settings.FrameDurationMs);

			// A single Opus packet may carry up to 120 ms, so the decode buffer is sized for that maximum
			// instead of one frame: such a packet is decoded rather than rejected and concealed.
			_maxFrameSize = sampleRate * 120 / 1000;
			_frameBuffer  = new float[_maxFrameSize * _channels];

			var ringSamples = Mathf.Max(_frameSize, Mathf.CeilToInt(sampleRate * _settings.RingBufferSeconds));

			ringSamples = (ringSamples + _frameSize - 1) / _frameSize * _frameSize;

			Clip         = AudioClip.Create(clipName, ringSamples, _channels, sampleRate, false);
			_frameLevels = new float[ringSamples / _frameSize];

			_decoder = FluxAudioDecoder.TryCreate(sampleRate, _channels);

			if (_decoder == null)
				Logger.LogError("No audio decoder available: incoming voice is muted.", tag: nameof(VoiceReceiver));
		}

		/// <summary>
		/// Hands a packet received from the network to the playout buffer. Packets are ordered by
		/// <see cref="VoicePacket.FrameIndex"/>: a slot already played (duplicate, retransmission, or a
		/// stream that fell behind) is ignored, an empty payload marks the slot as silence, and a packet
		/// too far ahead resynchronizes the timeline. <see cref="PopFrame"/> then plays the slots in the
		/// sender's order.
		/// </summary>
		public void Receive(in VoicePacket packet) {
			if (_disposed)
				return;

			var index = packet.FrameIndex;

			_slotsSincePacket = 0;

			if (_nextIndex < 0 || index - _nextIndex >= _settings.MaxBufferedFrames) {
				_pending.Clear();
				_nextIndex = index;
			} else if (index < _nextIndex) {
				return;
			}

			_pending[index] = packet.IsSilence
				? null
				: packet.Payload;
		}

		/// <summary>
		/// Writes the slot the sender's timeline expects next into the ring: the buffered one, a concealed
		/// (PLC) one while the stream is merely late, or real silence when the slot is lost beyond repair or
		/// the stream stopped, so nothing stale keeps looping. Call it once per frame duration.
		/// </summary>
		public void PopFrame() {
			if (_disposed)
				return;

			// No stream locked (nothing received yet, or it stopped): keep the ring fed with silence.
			if (_nextIndex < 0) {
				WriteSilence();
				return;
			}

			_slotsSincePacket++;

			if (_pending.Remove(_nextIndex, out var payload)) {
				_concealed       = 0;
				_slotsSincePacket = 0;

				Play(payload);
				_nextIndex++;

				return;
			}

			if (_slotsSincePacket * _settings.FrameDurationMs > _settings.ConcealMaxSilenceMs) {
				// The stream stopped: write silence and wait for it to lock onto a new timeline.
				WriteSilence();
				ResetTimeline();

				return;
			}

			if (_concealed >= _settings.MaxConcealedFrames) {
				// Hole too deep to conceal: pad it with silence so the playout keeps its pace.
				WriteSilence();
			} else {
				WriteConcealed();
				_concealed++;
			}

			_nextIndex++;
		}

		/// <summary>
		/// Forgets the timeline and everything buffered for it: the next received packet locks a new one.
		/// </summary>
		public void ResetTimeline() {
			_pending.Clear();

			_nextIndex        = -1;
			_concealed        = 0;
			_slotsSincePacket = 0;
		}

		public void Dispose() {
			if (_disposed)
				return;

			_disposed = true;

			_decoder?.Dispose();
			_pending.Clear();

			if (Clip != null) {
				Clip.Destroy();
				Clip = null;
			}
		}

		/// <summary>Writes one slot: its packet decoded, or silence when the sender announced one.</summary>
		private void Play(byte[] payload) {
			if (payload == null || _decoder == null) {
				WriteSilence();
				return;
			}

			WriteFrame(_decoder.Decode(payload, _frameBuffer, _maxFrameSize));
		}

		/// <summary>Writes one concealed (PLC) frame, keeping the playout cadence without stale audio.</summary>
		private void WriteConcealed() {
			var concealed = _decoder == null
				? 0
				: _decoder.DecodeLost(_frameBuffer, _frameSize);

			if (concealed > 0) {
				WriteFrame(concealed);
				return;
			}

			Array.Clear(_frameBuffer, 0, _frameSize * _channels);
			WriteFrame(_frameSize);
		}

		/// <summary>Writes one frame of silence: the stream is idle, there is nothing to conceal.</summary>
		private void WriteSilence() {
			Array.Clear(_frameBuffer, 0, _frameSize * _channels);
			WriteFrame(_frameSize);
		}

		/// <summary>
		/// Writes the first <paramref name="samples"/> samples of <see cref="_frameBuffer"/> into the ring
		/// and moves the write head by that same amount. Advancing by the configured frame size instead
		/// would duplicate the stale tail of a shorter frame.
		/// </summary>
		private void WriteFrame(int samples) {
			if (samples <= 0)
				return;

			var sampleCount = samples * _channels;

			if (_writeBuffer == null || _writeBuffer.Length != sampleCount)
				_writeBuffer = new float[sampleCount];

			Array.Copy(_frameBuffer, _writeBuffer, sampleCount);
			Main.AudioProcessorAPI?.Publish(Clip, _writeBuffer, _channels);
			Clip.SetData(_writeBuffer, _writePosition);

			_frameLevels[_writePosition / _frameSize % _frameLevels.Length] = ComputeLevel(sampleCount);

			_writePosition = (_writePosition + samples) % Clip.samples;
		}

		private float ComputeLevel(int sampleCount) {
			if (sampleCount <= 0)
				return 0f;

			var sumSquares = 0f;

			for (var i = 0; i < sampleCount; i++)
				sumSquares += _frameBuffer[i] * _frameBuffer[i];

			return Mathf.Clamp01(Mathf.Sqrt(sumSquares / sampleCount) * _settings.LevelGain);
		}
	}
}
