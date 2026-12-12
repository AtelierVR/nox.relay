using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Nox.Audio.Players;
using Nox.CCK.Utils.Threading;
using Nox.Flux;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Relay.Runtime.Voice {
	/// <summary>
	/// Turns the audio captured by an <see cref="ICapturedAudio"/> into <see cref="VoicePacket"/>: whole
	/// frames are read from the capture ring, encoded with flux off the main thread, and handed to the
	/// transport in order. <see cref="Tick"/> reads and sends; a bounded queue keeps a slow encoder from
	/// delaying the frame it runs in.
	/// </summary>
	public class VoiceSender : IDisposable {
		public class Settings {
			public int Channels = 1;
			public float FrameDurationMs = VoiceConstants.DefaultFrameDurationMs;
			public int Bitrate = VoiceConstants.DefaultVoiceBitrate;
			public int Complexity = VoiceConstants.DefaultComplexity;
			public FluxSignal SignalType = FluxSignal.Voice;
			public int PacketLossPercent = VoiceConstants.DefaultPacketLossPercent;

			/// <summary>Largest payload a datagram may carry (transport MTU minus its framing).</summary>
			public int MaxPayloadSize = VoiceConstants.MaxPacketSize;

			/// <summary>
			/// Settings for a datagram budget: the payload is capped to what the transport carries and the
			/// bitrate fills that budget, up to the configured ceiling. The frame duration stays the one the
			/// capture DSP runs on, so both remain phase-aligned.
			/// </summary>
			public static Settings FromBudget(int maxPayloadBytes) {
				var budget = VoiceConfig.ClampPayload(maxPayloadBytes);

				return new Settings {
					Channels        = 1,
					FrameDurationMs = VoiceConfig.FrameDurationMs,
					Bitrate         = VoiceConfig.ResolveBitrate(budget),
					Complexity      = VoiceConfig.Complexity,
					SignalType      = VoiceConfig.SignalType,
					MaxPayloadSize  = budget,
				};
			}
		}

		/// <summary>Frames a single <see cref="Tick"/> encodes, so a hitch is drained over several frames.</summary>
		private const int MAX_FRAMES_PER_TICK = 6;

		/// <summary>Time one <see cref="Tick"/> may spend, in milliseconds.</summary>
		private const double MAX_TICK_MS = 2.0;

		/// <summary>Frames allowed in the encoder queue; bounds latency and memory.</summary>
		private const int MAX_IN_FLIGHT = 8;

		private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

		private readonly ICapturedAudio _source;
		private readonly Action<VoicePacket> _send;
		private readonly IAudioEncoder _encoder;
		private readonly int _frameSize;
		private readonly float[] _frameBuffer;

		private readonly ConcurrentQueue<float[]> _toEncoder = new();
		private readonly ConcurrentQueue<byte[]> _encoded   = new();
		private readonly ConcurrentQueue<float[]> _pool      = new();
		private readonly AutoResetEvent _signal = new(false);

		private Thread _worker;
		private byte[] _scratch;

		private volatile bool _running;
		private volatile int _maxPayloadSize;
		private volatile int _requestedBitrate = -1;

		private int _inFlight;
		private int _discard;
		private int _frameIndex;
		private long _startedAt;
		private int _lastReadPosition = -1;
		private bool _backlogLogged;
		private bool _disposed;

		/// <summary>False while paused; <see cref="Tick"/> becomes a no-op.</summary>
		public bool IsRunning { get; private set; } = true;

		/// <summary>Bitrate the encoder targets, in bps; follows <see cref="MaxPayloadSize"/>.</summary>
		public int Bitrate { get; private set; }

		/// <summary>
		/// Largest encoded payload a datagram may carry. Assignable at any time: the budget and the bitrate
		/// it allows reach the encoder on its next frame, without interrupting the stream.
		/// </summary>
		public int MaxPayloadSize {
			get => _maxPayloadSize;
			set {
				var budget = VoiceConfig.ClampPayload(value);

				if (budget == _maxPayloadSize)
					return;

				_maxPayloadSize   = budget;
				Bitrate           = VoiceConstants.ClampBitrate(VoiceConfig.ResolveBitrate(budget));
				_requestedBitrate = Bitrate;

				Logger.LogDebug($"Payload budget {budget} B: encoding at {Bitrate / 1000} kbps.", tag: nameof(VoiceSender));
			}
		}

		public VoiceSender(ICapturedAudio source, Action<VoicePacket> send, Settings settings = null) {
			_source = source ?? throw new ArgumentNullException(nameof(source));
			_send   = send ?? throw new ArgumentNullException(nameof(send));

			settings = settings ?? new Settings();

			if (_source.Clip == null)
				throw new ArgumentException("ICapturedAudio.Clip is null: its sample rate is unknown.", nameof(source));

			VoiceConstants.ValidateSampleRate(_source.Clip.frequency);
			VoiceConstants.ValidateChannels(settings.Channels);
			VoiceConstants.ValidateFrameDuration(settings.FrameDurationMs);

			if (_source.Clip.channels != settings.Channels)
				Logger.LogWarning(
					$"Capture has {_source.Clip.channels} channels, the encoder {settings.Channels}: using the configured one.",
					tag: nameof(VoiceSender)
				);

			_frameSize      = VoiceConstants.FrameSize(_source.Clip.frequency, settings.FrameDurationMs);
			_frameBuffer    = new float[_frameSize * settings.Channels];
			_maxPayloadSize = VoiceConfig.ClampPayload(settings.MaxPayloadSize);
			Bitrate         = VoiceConstants.ClampBitrate(settings.Bitrate);

			_encoder = FluxAudioEncoder.TryCreate(_source.Clip.frequency, settings.Channels, Bitrate, settings.Complexity, settings.SignalType);

			if (_encoder == null) {
				Logger.LogError("No audio encoder available: voice is disabled.", tag: nameof(VoiceSender));

				return;
			}

			if (settings.PacketLossPercent > 0)
				_encoder.PacketLoss = settings.PacketLossPercent;
		}

		/// <summary>
		/// Reads the frames captured since the last call, hands them to the encoder and sends the packets it
		/// has finished. Call it once per frame.
		/// </summary>
		public void Tick() {
			if (_disposed || !IsRunning || _encoder == null || _source.Clip == null)
				return;

			DrainEncoded();

			var clipLength = _source.Clip.samples;
			var writePos   = _source.Position;

			if (_lastReadPosition < 0) {
				_lastReadPosition = writePos;

				return;
			}

			var available = writePos - _lastReadPosition;

			if (available < 0)
				available += clipLength;

			if (available <= 0)
				return;

			if (available > clipLength) {
				Logger.LogWarning("Capture buffer overrun: some audio was dropped.", tag: nameof(VoiceSender));
				_lastReadPosition = writePos;

				return;
			}

			var startedAt = Stopwatch.GetTimestamp();

			for (var encoded = 0; available >= _frameSize; encoded++) {
				if (encoded >= MAX_FRAMES_PER_TICK || (Stopwatch.GetTimestamp() - startedAt) * TicksToMs >= MAX_TICK_MS) {
					_lastReadPosition = writePos;

					LogBacklog($"{available} samples pending, the encoder is behind.");

					return;
				}

				_source.Clip.GetData(_frameBuffer, _lastReadPosition);
				Submit();

				_lastReadPosition = (_lastReadPosition + _frameSize) % clipLength;
				available        -= _frameSize;
			}
		}

		/// <summary>Stops <see cref="Tick"/> from doing anything until <see cref="Resume"/> is called.</summary>
		public void Pause()
			=> IsRunning = false;

		/// <summary>
		/// Resumes ticking, dropping what was captured or encoded meanwhile: the next frame starts a clean
		/// timeline instead of flushing a backlog. A no-op while already running.
		/// </summary>
		public void Resume() {
			if (IsRunning)
				return;

			_discard          = Volatile.Read(ref _inFlight);
			_lastReadPosition = -1;
			IsRunning         = true;
		}

		public void Dispose() {
			if (_disposed)
				return;

			_disposed = true;
			IsRunning = false;
			_running  = false;

			_signal.Set();

			var worker = _worker;

			_worker = null;

			if (worker != null) {
				try {
					worker.Join(500);
				} catch (Exception) {
				}
			}

			_toEncoder.Clear();
			_encoded.Clear();
			_pool.Clear();

			_signal.Dispose();
			_encoder?.Dispose();
		}

		/// <summary>Sends the completed packets in encoding order, numbering the slots as they go out.</summary>
		private void DrainEncoded() {
			while (_encoded.TryDequeue(out var payload)) {
				Interlocked.Decrement(ref _inFlight);

				if (Volatile.Read(ref _discard) > 0) {
					Interlocked.Decrement(ref _discard);

					continue;
				}

				Send(payload);
			}
		}

		/// <summary>
		/// Hands the frame in <see cref="_frameBuffer"/> to the worker, or encodes it inline when no thread
		/// is available (platform without threads, failed start): a frame must never wait for the encoder.
		/// </summary>
		private void Submit() {
			if (!EnsureWorker()) {
				Encode(_frameBuffer);

				return;
			}

			if (Volatile.Read(ref _inFlight) >= MAX_IN_FLIGHT) {
				LogBacklog("encoder queue is full: frame dropped.");

				return;
			}

			_backlogLogged = false;

			var samples = Rent();

			Array.Copy(_frameBuffer, samples, _frameBuffer.Length);

			Interlocked.Increment(ref _inFlight);
			_toEncoder.Enqueue(samples);
			_signal.Set();
		}

		/// <summary>Encodes on the calling thread and sends directly.</summary>
		private void Encode(float[] samples) {
			var payload = EncodePayload(samples);

			if (payload != null)
				Send(payload);
		}

		/// <summary>Encodes one frame. Only ever called from one thread at a time, so the codec state is safe.</summary>
		private byte[] EncodePayload(float[] samples) {
			var requested = Interlocked.Exchange(ref _requestedBitrate, -1);

			if (requested > 0)
				_encoder.Bitrate = requested;

			var budget = _maxPayloadSize;

			if (_scratch == null || _scratch.Length != budget)
				_scratch = new byte[budget];

			var written = _encoder.Encode(samples, _frameSize, _scratch, budget);

			if (written <= 0)
				return null;

			var payload = new byte[written];

			Array.Copy(_scratch, payload, written);

			return payload;
		}

		/// <summary>Stamps the packet with its slot and capture time, then hands it to the transport.</summary>
		private void Send(byte[] payload) {
			if (_startedAt == 0)
				_startedAt = Stopwatch.GetTimestamp();

			_send(new VoicePacket(payload, _frameIndex++, (Stopwatch.GetTimestamp() - _startedAt) / (double)Stopwatch.Frequency));
		}

		private bool EnsureWorker() {
			if (_worker != null)
				return _worker.IsAlive;

			_running = true;

			try {
				_worker = ThreadExtensions.ToThread(Loop, "nox-voice-encode", ThreadPriority.AboveNormal);
				_worker.Start();
			} catch (Exception exception) {
				_running = false;
				_worker  = null;

				Logger.LogWarning($"Voice encode thread unavailable, encoding on the main thread: {exception.Message}", tag: nameof(VoiceSender));
			}

			return _worker != null;
		}

		private void Loop() {
			while (_running) {
				_signal.WaitOne(100);

				while (_running && _toEncoder.TryDequeue(out var samples)) {
					try {
						var payload = EncodePayload(samples);

						if (payload != null)
							_encoded.Enqueue(payload);
					} catch (Exception exception) {
						Logger.LogException(exception, tag: nameof(VoiceSender));
					}

					Return(samples);
				}
			}
		}

		private float[] Rent()
			=> _pool.TryDequeue(out var buffer) && buffer.Length == _frameBuffer.Length
				? buffer
				: new float[_frameBuffer.Length];

		private void Return(float[] buffer) {
			if (buffer != null && buffer.Length == _frameBuffer.Length)
				_pool.Enqueue(buffer);
		}

		private void LogBacklog(string message) {
			if (_backlogLogged)
				return;

			_backlogLogged = true;

			Logger.LogDebug($"Voice backlog: {message}", tag: nameof(VoiceSender));
		}
	}
}
