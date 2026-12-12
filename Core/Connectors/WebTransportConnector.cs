using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.Events;
using Buffer = Nox.CCK.Utils.Buffer;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Relay.Core.Connectors {
	/// <summary>
	/// WebTransport connector: the web transport that keeps the semantics of the QUIC one, since it runs
	/// on HTTP/3. A request goes on its own bi-directional stream (one framed message, then the send side
	/// closes) and transform/voice packets go as unreliable datagrams, exactly like
	/// <see cref="QuicConnector"/>.
	/// <para>
	/// Only available inside a browser: the connector is a bridge to <c>NoxWebTransport.jslib</c> and
	/// <see cref="IsCompatible"/> is <c>false</c> everywhere else, so an address that needs it is simply
	/// skipped there.
	/// </para>
	/// </summary>
	public class WebTransportConnector : IConnector {
		/// <summary>Protocol name, as it may appear in a relay address (<c>webtransport://host:port</c>).</summary>
		public const string PROTOCOL_NAME = "webtransport";

		/// <summary>Alias accepted in a relay address.</summary>
		public const string SHORT_PROTOCOL_NAME = "wt";

		/// <summary>Scheme WebTransport runs on: it is HTTP/3, so it is always TLS.</summary>
		public const string SCHEME = "https";

		private const int CONNECT_TIMEOUT_MS = 10_000;
		private const int DEFAULT_MTU        = 1200;

		private static readonly Dictionary<int, WebTransportConnector> Transports = new();
		private static int _nextId;

		private readonly SemaphoreSlim _sendGate = new(1, 1);
		private readonly Dictionary<int, RelayFrameReader> _streams = new();
		private RelayFrameReader _datagrams;

		private int                       _id;
		private bool                      _opened;
		private bool                      _closedRaised;
		private volatile bool             _isConnected;
		private bool                      _disposed;
		private UniTaskCompletionSource   _openTcs;

		/// <summary>
		/// Whether this transport can run on the running platform: a page has to expose <c>WebTransport</c>.
		/// Always <c>false</c> outside a WebGL build.
		/// </summary>
		public static bool IsCompatible
			=> Native.IsSupported;

		public string Protocol
			=> PROTOCOL_NAME;

		public bool IsConnected
			=> _isConnected && !_disposed;

		/// <summary>WebTransport does not expose a local endpoint: kept for interface parity.</summary>
		public EndPoint EndPoint
			=> null;

		/// <summary>
		/// Largest payload of one datagram, as negotiated by the browser. The relay handshake may lower it
		/// further (<see cref="Relay"/> applies it).
		/// </summary>
		public ushort Mtu { get; set; } = DEFAULT_MTU;

		public UnityEvent<ReceivedPacket> OnReceived { get; } = new();
		public UnityEvent<bool>           OnConnected { get; } = new();
		public UnityEvent<string>         OnDisconnected { get; } = new();

		public async UniTask<bool> Connect(string address, ushort port, CancellationToken token = default) {
			token.ThrowIfCancellationRequested();

			if (IsConnected) {
				Logger.LogWarning($"Already connected to {address}", tag: nameof(WebTransportConnector));
				return false;
			}

			if (!IsCompatible) {
				Logger.LogWarning("WebTransport is not available on this platform", tag: nameof(WebTransportConnector));
				return false;
			}

			_id           = Interlocked.Increment(ref _nextId);
			_opened       = false;
			_closedRaised = false;
			_datagrams    = new RelayFrameReader(nameof(WebTransportConnector), "datagrams");
			_streams.Clear();
			_openTcs      = new UniTaskCompletionSource();
			Transports[_id] = this;

			Native.Create(
				$"{SCHEME}://{address}:{port}/",
				_id,
				Marshal.GetFunctionPointerForDelegate(OnOpenCallback),
				Marshal.GetFunctionPointerForDelegate(OnDatagramCallback),
				Marshal.GetFunctionPointerForDelegate(OnMessageCallback),
				Marshal.GetFunctionPointerForDelegate(OnEndCallback),
				Marshal.GetFunctionPointerForDelegate(OnCloseCallback)
			);

			var timeout = UniTask.Delay(CONNECT_TIMEOUT_MS, cancellationToken: token);
			var winner  = await UniTask.WhenAny(_openTcs.Task, timeout);
			if (winner == 1 || !_opened) {
				Logger.LogError($"Failed to connect to {SCHEME}://{address}:{port}", tag: nameof(WebTransportConnector));
				await Dispose();
				return false;
			}

			_isConnected = true;

			var maxDatagramSize = Native.MaxDatagramSize(_id);
			if (maxDatagramSize > 0)
				Mtu = (ushort)Math.Min(maxDatagramSize, ushort.MaxValue);

			await UniTask.SwitchToMainThread();
			OnConnected?.Invoke(true);
			return true;
		}

		public async UniTask<bool> Send(Buffer buffer, SendType type = SendType.Auto) {
			if (!IsConnected)
				return false;

			var data = buffer.ToArray();

			await _sendGate.WaitAsync();
			try {
				if (type == SendType.Datagram)
					return Native.SendDatagram(_id, data, data.Length) != 0;

				// Same shape as QUIC: a fresh bi-directional stream carries the request, the relay answers
				// with a single framed message on it. START/FIN are implicit in the first write.
				var stream = Native.CreateStream(_id);
				if (stream <= 0)
					return false;

				return Native.SendOnStream(_id, stream, data, data.Length) != 0;
			} catch (Exception e) {
				Logger.LogError(new Exception("Failed to send over WebTransport", e), tag: nameof(WebTransportConnector));
				return false;
			} finally {
				_sendGate.Release();
			}
		}

		/// <inheritdoc/>
		public bool TrySend(Buffer buffer, SendType type = SendType.Datagram) {
			if (type != SendType.Datagram || !IsConnected || buffer == null || buffer.Length == 0)
				return false;

			var data = buffer.ToArray();

			try {
				return Native.SendDatagram(_id, data, data.Length) != 0;
			} catch (Exception e) {
				Logger.LogError(
					new Exception("Failed to send a datagram over WebTransport", e),
					tag: nameof(WebTransportConnector)
				);

				return false;
			}
		}

		public async UniTask Close() {
			if (!IsConnected)
				return;

			_isConnected = false;
			await Dispose();
			RaiseDisconnected("closed locally");
		}

		public UniTask Dispose() {
			if (_disposed)
				return UniTask.CompletedTask;

			_disposed    = true;
			_isConnected = false;

			_streams.Clear();

			if (Transports.Remove(_id))
				Native.Close(_id);

			return UniTask.CompletedTask;
		}

		// ── Receive ──────────────────────────────────────────────────────────

		private void OnDatagramFrame(byte[] data) {
			// A datagram carries exactly one frame: no reassembly.
			var buffer = new Buffer();
			buffer.Write(data);
			buffer.Start();

			var packet = ReceivedPacket.Now(buffer);
			UniTask.Post(() => OnReceived?.Invoke(packet));
		}

		private void OnStreamChunk(int stream, byte[] data) {
			if (!_streams.TryGetValue(stream, out var reader)) {
				reader = new RelayFrameReader(nameof(WebTransportConnector), $"stream {stream}");
				_streams[stream] = reader;
			}

			reader.Append(data, data.Length);
			Drain(reader);
		}

		private void OnStreamEnd(int stream) {
			if (!_streams.TryGetValue(stream, out var reader))
				return;

			Drain(reader);
			_streams.Remove(stream);
		}

		private void Drain(RelayFrameReader reader) {
			while (reader.TryTakeFrame(out var frame))
				Dispatch(frame);
		}

		private void Dispatch(byte[] frame) {
			var buffer = new Buffer();
			buffer.Write(frame);
			buffer.Start();

			var packet = ReceivedPacket.Now(buffer);
			UniTask.Post(() => OnReceived?.Invoke(packet));
		}

		private void RaiseDisconnected(string reason) {
			if (_closedRaised)
				return;

			_closedRaised = true;
			_isConnected  = false;

			Logger.Log($"WebTransport connection closed: {reason}", tag: nameof(WebTransportConnector));
			UniTask.Post(() => OnDisconnected?.Invoke(reason));
		}

		// ── Bridge callbacks ─────────────────────────────────────────────────

		private delegate void OpenCallback(int id, int ok);
		private delegate void DatagramCallback(int id, IntPtr data, int length);
		private delegate void MessageCallback(int id, int stream, IntPtr data, int length);
		private delegate void EndCallback(int id, int stream);
		private delegate void CloseCallback(int id, IntPtr reason);

		private static readonly OpenCallback     OnOpenCallback     = HandleOpen;
		private static readonly DatagramCallback OnDatagramCallback = HandleDatagram;
		private static readonly MessageCallback  OnMessageCallback  = HandleMessage;
		private static readonly EndCallback      OnEndCallback      = HandleEnd;
		private static readonly CloseCallback    OnCloseCallback    = HandleClose;

		[AOT.MonoPInvokeCallback(typeof(OpenCallback))]
		private static void HandleOpen(int id, int ok) {
			if (!Transports.TryGetValue(id, out var transport))
				return;

			transport._opened = ok != 0;
			transport._openTcs?.TrySetResult();
		}

		[AOT.MonoPInvokeCallback(typeof(DatagramCallback))]
		private static void HandleDatagram(int id, IntPtr data, int length) {
			if (length <= 0 || !Transports.TryGetValue(id, out var transport) || transport._datagrams == null)
				return;

			transport._datagrams.Append(Copy(data, length), length);
			transport.Drain(transport._datagrams);
		}

		[AOT.MonoPInvokeCallback(typeof(MessageCallback))]
		private static void HandleMessage(int id, int stream, IntPtr data, int length) {
			if (length <= 0 || !Transports.TryGetValue(id, out var transport))
				return;

			transport.OnStreamChunk(stream, Copy(data, length));
		}

		[AOT.MonoPInvokeCallback(typeof(EndCallback))]
		private static void HandleEnd(int id, int stream) {
			if (Transports.TryGetValue(id, out var transport))
				transport.OnStreamEnd(stream);
		}

		[AOT.MonoPInvokeCallback(typeof(CloseCallback))]
		private static void HandleClose(int id, IntPtr reason) {
			if (!Transports.TryGetValue(id, out var transport))
				return;

			Transports.Remove(id);

			var message = reason == IntPtr.Zero ? "closed" : Marshal.PtrToStringAnsi(reason) ?? "closed";
			transport._openTcs?.TrySetResult();
			transport.RaiseDisconnected(message);
		}

		private static byte[] Copy(IntPtr data, int length) {
			var bytes = new byte[length];
			Marshal.Copy(data, bytes, 0, length);
			return bytes;
		}

		// ── Browser binding ──────────────────────────────────────────────────

		/// <summary>
		/// Thin layer over the jslib bridge. Outside WebGL every entry point is a no-op that reports
		/// failure, so the connector compiles and can be probed on any platform.
		/// </summary>
		private static class Native {
#if UNITY_WEBGL && !UNITY_EDITOR
			[DllImport("__Internal", EntryPoint = "nox_webtransport_is_supported")]
			private static extern int IsSupportedCall();

			[DllImport("__Internal", EntryPoint = "nox_webtransport_create")]
			private static extern void CreateCall(string url, int id, IntPtr onOpen, IntPtr onDatagram, IntPtr onMessage, IntPtr onEnd, IntPtr onClose);

			[DllImport("__Internal", EntryPoint = "nox_webtransport_create_stream")]
			private static extern int CreateStreamCall(int id);

			[DllImport("__Internal", EntryPoint = "nox_webtransport_send_on_stream")]
			private static extern int SendOnStreamCall(int id, int stream, byte[] data, int length);

			[DllImport("__Internal", EntryPoint = "nox_webtransport_send_datagram")]
			private static extern int SendDatagramCall(int id, byte[] data, int length);

			[DllImport("__Internal", EntryPoint = "nox_webtransport_max_datagram_size")]
			private static extern int MaxDatagramSizeCall(int id);

			[DllImport("__Internal", EntryPoint = "nox_webtransport_close")]
			private static extern void CloseCall(int id);

			public static bool IsSupported => IsSupportedCall() != 0;

			public static void Create(string url, int id, IntPtr onOpen, IntPtr onDatagram, IntPtr onMessage, IntPtr onEnd, IntPtr onClose)
				=> CreateCall(url, id, onOpen, onDatagram, onMessage, onEnd, onClose);

			public static int CreateStream(int id)
				=> CreateStreamCall(id);

			public static int SendOnStream(int id, int stream, byte[] data, int length)
				=> SendOnStreamCall(id, stream, data, length);

			public static int SendDatagram(int id, byte[] data, int length)
				=> SendDatagramCall(id, data, length);

			public static int MaxDatagramSize(int id)
				=> MaxDatagramSizeCall(id);

			public static void Close(int id)
				=> CloseCall(id);
#else
			public static bool IsSupported
				=> false;

			public static void Create(string url, int id, IntPtr onOpen, IntPtr onDatagram, IntPtr onMessage, IntPtr onEnd, IntPtr onClose) { }

			public static int CreateStream(int id)
				=> 0;

			public static int SendOnStream(int id, int stream, byte[] data, int length)
				=> 0;

			public static int SendDatagram(int id, byte[] data, int length)
				=> 0;

			public static int MaxDatagramSize(int id)
				=> 0;

			public static void Close(int id) { }
#endif
		}
	}
}
