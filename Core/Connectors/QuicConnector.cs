#if !UNITY_WEBGL
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Nox.CCK.Utils;
using StirlingLabs.MsQuic;
using StirlingLabs.MsQuic.Bindings;
using UnityEngine.Events;
using Buffer = Nox.CCK.Utils.Buffer;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Relay.Core.Connectors {
	public class QuicConnector : IConnector {
		public const string PROTOCOL_NAME = "quic";

		/// <summary>Platforms this transport can open: the native QUIC library does not exist in a browser.</summary>
		private static readonly Compatibility _platforms = new(exclude: new[] { "webgl" });

		/// <summary>
		/// Whether this transport can run on the running platform. A page has neither raw sockets nor the
		/// MsQuic bindings, which cannot be linked into a WebGL build either.
		/// </summary>
		public static bool IsCompatible
			=> _platforms.Allows(PlatformExtensions.CurrentPlatform);

		private const string ALPN_TOKEN = "relay";
		private const int CONNECT_TIMEOUT_MS = 10_000;
		private const int SHUTDOWN_TIMEOUT_MS = 3_000;

		private readonly QuicRegistration _registration;
		private readonly QuicClientConfiguration _config;

		private QuicClientConnection _connection;
		// Stores the TCS for the current Connect() call; shared with named callbacks
		// so no lambda captures are needed (IL2CPP AOT safety).
		private TaskCompletionSource<bool> _connectTcs;

		// Completed by ConnectionShutdownComplete, latched for the whole lifetime of the connection:
		// a close that misses the event (peer already gone) must not wait for it again.
		private UniTaskCompletionSource _shutdownTcs;
		private bool _shutdownCompleted;
		// Serializes the native teardown: closing the registration while a connection close is still
		// in flight is a use-after-close in MsQuic and takes the whole process down.
		private UniTaskCompletionSource _teardownGate;
		// Streams opened for outgoing requests — tracked so we can ensure they are
		// fully shut down before the registration is disposed. (Prevents the
		// MsQuicClose crash where a native worker thread is still delivering a
		// DataReceived callback while the library tears down.)
		private readonly ConcurrentBag<QuicStream> _openStreams = new();
		private EndPoint _endPoint;
		private volatile bool _isConnected;
		private bool _disposed;

		// ── Constructor ─────────────────────────────────────────────────────

		public QuicConnector() {
			_registration = new QuicRegistration("relay-client");
			_config       = new QuicClientConfiguration(_registration, ALPN_TOKEN);
			// NO_CERTIFICATE_VALIDATION: relay servers use self-signed certs; skip native
			// certificate validation entirely so the managed DefaultManagedCallback never
			// tries to call SignedCms.Decode(ReadOnlySpan<byte>), which is absent from
			// Unity's embedded Mono runtime in standalone builds.
			_config.ConfigureCredentials(QUIC_CREDENTIAL_FLAGS.NO_CERTIFICATE_VALIDATION);
		}

		// ── IQuicRelayClient ────────────────────────────────────────────────

		public string Protocol
			=> PROTOCOL_NAME;

		public bool IsConnected
			=> _isConnected;

		public EndPoint EndPoint
			=> _endPoint;

		/// <summary>Protocol cap advertised by the server during the handshake; 0 while it did not set one.</summary>
		private ushort _maxPacketSize;

		/// <summary>
		/// Usable payload per datagram: the smaller of the server's protocol cap and the QUIC datagram max
		/// send length. The latter follows path MTU discovery, so it changes **live** while connected —
		/// consumers must re-read it instead of caching it.
		/// </summary>
		public ushort Mtu {
			get {
				var path = _connection?.MaxSendLength ?? 0;
				if (path == 0)
					return 0;

				return _maxPacketSize == 0 || _maxPacketSize > path
					? path
					: _maxPacketSize;
			}
			// The handshake advertises what the server accepts; the path MTU still bounds it.
			set => _maxPacketSize = value;
		}

		public UnityEvent<ReceivedPacket> OnReceived { get; } = new();
		public UnityEvent<bool> OnConnected { get; } = new();
		public UnityEvent<string> OnDisconnected { get; } = new();

		// ── Connect ─────────────────────────────────────────────────────────

		public async UniTask<bool> Connect(string address, ushort port, CancellationToken token = default) {
			token.ThrowIfCancellationRequested();

			if (!PlayerLoopHelper.IsMainThread)
				throw new InvalidOperationException($"Send must be called from the Unity main thread (your current {Thread.CurrentThread.ManagedThreadId} thread is not allowed to call Send).");

			if (_disposed)
				throw new ObjectDisposedException(nameof(QuicConnector));

			// Tear down any previous connection (registration & config are reused)
			await DropConnection();

			_connection = new QuicClientConnection(_config);
			_shutdownCompleted = false;

			// Set provisional endpoint from the call parameters so EndPoint is
			// available as soon as Connect() completes, regardless of whether
			// the MsQuic RemoteEndPoint is populated at Connected-event time.
			_endPoint = IPAddress.TryParse(address, out var parsedIp)
				? new IPEndPoint(parsedIp, port)
				: new DnsEndPoint(address, port);

			// NO_CERTIFICATE_VALIDATION is already set in the config — no cert callback needed.
			// (Adding a CertificateReceived lambda here would create a closure IL2CPP cannot
			// reliably AOT-compile during the TLS handshake, which was the root cause of the
			// standalone build timeout.)

			_connectTcs = new TaskCompletionSource<bool>();
			using var registration = token.Register(() => _connectTcs?.TrySetCanceled(token));

			// Named instance methods instead of lambdas: IL2CPP generates correct AOT
			// trampolines for method-group delegates, whereas lambda closures that capture
			// variables can silently fail inside native MsQuic callbacks in IL2CPP builds.
			_connection.Connected                  += HandleConnected;
			_connection.ConnectionShutdown         += HandleConnectionShutdown;
			_connection.ConnectionShutdownComplete += HandleConnectionShutdownComplete;
			_connection.IncomingStream             += HandleIncomingStream;
			_connection.DatagramReceived           += HandleDatagramReceived;

			try {
				// Start is fire-and-forget; Connected / ConnectionShutdown drive the TCS
				_connection.Start(address, port);

				var timeout  = Task.Delay(CONNECT_TIMEOUT_MS);
				var finished = await Task.WhenAny(_connectTcs.Task, timeout).ConfigureAwait(false);

				token.ThrowIfCancellationRequested();

				if (finished == timeout) {
					OnConnected?.Invoke(false);
					return false;
				}

				return await _connectTcs.Task.ConfigureAwait(false);
			} catch (OperationCanceledException) {
				throw;
			} catch (Exception ex) {
				Logger.LogError($"[QuicConnector] Exception during Connect to {address}:{port} — {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
				OnConnected?.Invoke(false);
				return false;
			} finally {
				await UniTask.SwitchToMainThread();
			}
		}

		// ── QuicClientConnection callbacks ──────────────────────────────────
		// Named instance methods instead of lambdas: IL2CPP generates correct AOT
		// trampolines for method-group delegates. Lambda closures that capture local
		// variables are compiled as compiler-generated closure classes whose AOT
		// trampolines IL2CPP cannot always guarantee during native MsQuic callbacks.

		private void HandleConnected(QuicClientConnection conn) {
			_isConnected = true;
			if (conn.RemoteEndPoint != null)
				_endPoint = conn.RemoteEndPoint;
			_connectTcs?.TrySetResult(true);
			OnConnected?.Invoke(true);
		}

		private void HandleConnectionShutdown(QuicPeerConnection _, ulong errorCode, bool initiatedByTransport, bool initiatedByPeer) {
			_isConnected = false;
			var reason = initiatedByPeer
				? "Server closed the connection"
				: initiatedByTransport
					? $"Transport error (code {errorCode})"
					: $"Application closed the connection (code {errorCode})";
			Logger.LogWarning($"[QuicConnector] ConnectionShutdown: {reason} (byPeer={initiatedByPeer}, byTransport={initiatedByTransport}, code={errorCode})");
			_connectTcs?.TrySetResult(false);
			OnDisconnected?.Invoke(reason);
		}

		private void HandleIncomingStream(QuicPeerConnection _, QuicStream stream)
			=> AttachStreamHandlers(stream);

		private void HandleConnectionShutdownComplete(QuicPeerConnection _, bool appCloseInProgress, bool transportShutdown, bool _unused) {
			_shutdownCompleted = true;
			_shutdownTcs?.TrySetResult();
		}

		private void HandleDatagramReceived(QuicPeerConnection _, ReadOnlySpan<byte> span) {
			var data = span.ToArray();
			var buff = new Buffer();
			buff.Write(data);
			buff.Start();

			var packet = ReceivedPacket.Now(buff);
			UniTask.Post(() => OnReceived?.Invoke(packet));
		}

		// ── Stream helpers ───────────────────────────────────────────────────

		/// <summary>
		/// Opens a fresh bidi stream and attaches receive handlers so the relay's
		/// response fires <see cref="OnReceived"/>.
		/// Does NOT call Start() — the stream is started atomically on the first
		/// SendAsync via <see cref="QUIC_SEND_FLAGS.START"/>, which avoids the
		/// QUIC_STATUS_INVALID_STATE that occurs when Start() (async) and SendAsync
		/// are issued back-to-back before the start acknowledgement arrives.
		/// </summary>
		private QuicStream OpenRequestStream() {
			var stream = _connection.OpenStream();
			_openStreams.Add(stream);
			AttachStreamHandlers(stream); // subscribe to relay response before any send
			return stream;
		}

		private void AttachStreamHandlers(QuicStream stream) {
			// Un récepteur par flux, avec son propre buffer de réassemblage. Classe explicite
			// plutôt qu'une closure : les closures qui capturent des variables ne sont pas
			// garanties AOT-compilables dans les chemins natifs de MsQuic (IL2CPP).
			var receiver = new StreamReceiver(OnReceived, _openStreams);
			stream.DataReceived     += receiver.OnDataReceived;
			stream.ShutdownComplete += receiver.OnShutdownComplete;
		}

		/// <summary>
		/// Lit un flux QUIC et réassemble les messages du relais : chacun est préfixé d'un
		/// uint16 big-endian donnant sa longueur totale (en-tête de framing inclus).
		///
		/// Un flux est une suite d'octets, il ne préserve PAS les frontières des messages : un
		/// message peut arriver en plusieurs <c>DataReceived</c>, et plusieurs messages peuvent
		/// arriver dans un seul. Comme <c>Receive</c> retire les octets du flux, tout reliquat
		/// non consommé doit être conservé — sinon la trame suivante est lue à un offset faux et
		/// le flux reste désynchronisé définitivement. C'était la cause du flot de
		/// « Partial message at stream end » : le reliquat était jeté à chaque chunk, ce qui
		/// perdait des messages et faisait lire des longueurs fantaisistes.
		/// </summary>
		private sealed class StreamReceiver {
			private const int LengthFieldSize = 2;
			private const int MinMessageSize  = 5; // length(2) + state(2) + type(1)
			private const int InitialCapacity = 8 * 1024;

			private readonly UnityEvent<ReceivedPacket> _onReceived;
			private readonly ConcurrentBag<QuicStream> _openStreams;

			private byte[] _buffer = new byte[InitialCapacity];
			private int    _length;
			private bool   _desynced;

			public StreamReceiver(UnityEvent<ReceivedPacket> onReceived, ConcurrentBag<QuicStream> openStreams) {
				_onReceived  = onReceived;
				_openStreams = openStreams;
			}

			public void OnDataReceived(QuicStream stream) {
				var available = (int)stream.DataAvailable;
				if (available <= 0)
					return;

				var chunk = new byte[available];
				var read  = stream.Receive(new Span<byte>(chunk));
				if (read <= 0)
					return;

				Append(chunk, read);

				while (TryTakeFrame(out var frame))
					Dispatch(frame);
			}

			/// <summary>Ajoute les octets reçus au reliquat, en agrandissant le buffer au besoin.</summary>
			private void Append(byte[] chunk, int count) {
				var required = _length + count;
				if (required > _buffer.Length) {
					// Croissance géométrique : une seule réallocation pour un gros message.
					var capacity = _buffer.Length;
					while (capacity < required)
						capacity *= 2;
					Array.Resize(ref _buffer, capacity);
				}

				Array.Copy(chunk, 0, _buffer, _length, count);
				_length = required;
			}

			/// <summary>
			/// Extrait la trame de tête si elle est complète. Renvoie <c>false</c> — sans rien
			/// jeter — quand elle est incomplète : c'est le cas normal sur un flux, pas une
			/// anomalie, et le reliquat doit être conservé pour le prochain chunk.
			/// </summary>
			private bool TryTakeFrame(out byte[] frame) {
				frame = null;

				if (_desynced || _length < LengthFieldSize)
					return false;

				var msgLen = (_buffer[0] << 8) | _buffer[1];

				if (msgLen < MinMessageSize) {
					// Alignement perdu : impossible de retrouver la frontière des trames. On
					// désactive la lecture de ce flux (et on le signale une seule fois) plutôt
					// que de logger à chaque chunk : le relais n'envoie qu'un message par flux
					// de réponse, il n'y a donc rien à récupérer.
					_desynced = true;
					_length   = 0;
					Logger.LogError($"Invalid message length prefix ({msgLen}) on a stream; the rest of the stream is ignored.", tag: nameof(QuicConnector));
					return false;
				}

				if (_length < msgLen)
					return false; // trame incomplète : on attend le prochain chunk

				frame = new byte[msgLen];
				Array.Copy(_buffer, 0, frame, 0, msgLen);

				_length -= msgLen;
				if (_length > 0)
					Array.Copy(_buffer, msgLen, _buffer, 0, _length);

				return true;
			}

			/// <summary>
			/// Les abonnés de <see cref="OnReceived"/> touchent des objets Unity : on repasse
			/// donc sur le thread principal avant de publier le message.
			/// </summary>
			private void Dispatch(byte[] frame) {
				var buff = new Buffer();
				buff.Write(frame);
				buff.Start();

				var packet = ReceivedPacket.Now(buff);
				UniTask.Post(() => _onReceived?.Invoke(packet));
			}

			public void OnShutdownComplete(QuicPeerConnection sender, bool connectionShutdown, bool appCloseInProgress) {
				// When the relay closes its send side the stream reaches SHUTDOWN_COMPLETE.
				// Close the stream here so the native handle is returned to MsQuic
				// before the registration is torn down (prevents the MsQuicClose crash).
				// (sender porte le flux : l'évènement est déclaré sur la base QuicPeerConnection.)
				if (!connectionShutdown) // still alive when conn is being shut down — conn.Dispose handles it
					try { sender.Dispose(); } catch {
						// ignored
					}
				_openStreams.TryTake(out _); // keep the bag small
			}
		}

		// ── Send ─────────────────────────────────────────────────────────────

		public async UniTask<bool> Send(Buffer buffer, SendType type) {
			if (!PlayerLoopHelper.IsMainThread)
				throw new InvalidOperationException($"Send must be called from the Unity main thread (your current {Thread.CurrentThread.ManagedThreadId} thread is not allowed to call Send).");

			if (_connection == null || !_isConnected)
				return false;

			try {
				switch (type) {
					case SendType.Datagram:
						// SendDatagram expects Memory<byte>; copy via byte[] (implicit cast)
						_connection.SendDatagram(buffer.ToArray());
						return true;

					case SendType.Auto:
					case SendType.Stream:
						// Open a fresh bidi stream per request — the relay reads exactly one
						// framed message per bidi stream then closes its send side.
						// START atomically starts the stream on the first send (avoids the
						// INVALID_STATE that arises from a separate async Start() call).
						// FIN closes our send half so the relay knows the request is complete.
						var stream = OpenRequestStream();
						await stream.SendAsync(buffer, QUIC_SEND_FLAGS.START | QUIC_SEND_FLAGS.FIN).ConfigureAwait(false);
						return true;

					default:
						throw new ArgumentOutOfRangeException(nameof(type));
				}
			} catch (Exception) {
				return false;
			} finally {
				await UniTask.SwitchToMainThread();
			}
		}

		/// <inheritdoc/>
		public bool TrySend(Buffer buffer, SendType type = SendType.Datagram) {
			if (type != SendType.Datagram || buffer == null || buffer.Length == 0)
				return false;

			if (!PlayerLoopHelper.IsMainThread || _connection == null || !_isConnected)
				return false;

			try {
				_connection.SendDatagram(buffer.ToArray());

				return true;
			} catch (Exception) {
				return false;
			}
		}

		// ── Close / Dispose ──────────────────────────────────────────────────

		public async UniTask Close() {
			if (!PlayerLoopHelper.IsMainThread)
				throw new InvalidOperationException($"Send must be called from the Unity main thread (your current {Thread.CurrentThread.ManagedThreadId} thread is not allowed to call Send).");

			_isConnected = false;
			await DropConnection();
		}

		/// <summary>
		/// Tears down only the current <see cref="QuicClientConnection"/>.
		/// The <see cref="QuicRegistration"/> and <see cref="QuicClientConfiguration"/>
		/// remain alive and are reused on the next <see cref="Connect"/> call.
		/// </summary>
		/// <remarks>
		/// Two rules make the native close safe, and breaking either one crashes the process with
		/// "Got a UNKNOWN while executing native code" inside <c>MsQuicConnectionClose</c>:
		///
		/// 1. Streams are closed <b>before</b> waiting for <c>ConnectionShutdownComplete</c>. A live
		/// stream keeps the connection from ever reaching SHUTDOWN_COMPLETE, so waiting first always
		/// burns the timeout and then calls ConnectionClose the instant MsQuic starts working on the
		/// connection (the streams just being closed) — the native close then races MsQuic's worker
		/// thread on a handle it is actively shutting down.
		/// 2. Nothing here runs on a thread-pool continuation: the close must happen on the Unity main
		/// thread, one teardown at a time, never overlapping another close for this connector.
		/// </remarks>
		private async UniTask DropConnection() {
			// Another teardown is already running (a reconnect racing a session dispose for instance):
			// wait for it instead of closing the same native objects twice.
			while (_teardownGate != null)
				await _teardownGate.Task;

			var conn = _connection;
			_connection = null;
			if (conn == null)
				return;

			var gate = _teardownGate = new UniTaskCompletionSource();
			try {
				await Teardown(conn);
			} finally {
				_teardownGate = null;
				gate.TrySetResult();
			}
		}

		private async UniTask Teardown(QuicClientConnection conn) {
			_shutdownTcs = new UniTaskCompletionSource();

			// The streams must be gone before the connection can complete its shutdown (see above),
			// including the ones whose ShutdownComplete never fired.
			while (_openStreams.TryTake(out var stream))
				try { stream.Dispose(); } catch (Exception) {
					// ignored
				}

			// Only a connection we shut down ourselves can still deliver the completion event: when
			// the peer already closed it, the event fired before this teardown was even requested.
			var shuttingDown = false;
			if (_isConnected)
				try {
					conn.Shutdown();
					shuttingDown = true;
				} catch (Exception e) {
					Logger.LogWarning($"[QuicConnector] Shutdown failed, closing anyway: {e.GetType().Name}: {e.Message}");
				}

			if (shuttingDown && !_shutdownCompleted) {
				var win = await UniTask.WhenAny(_shutdownTcs.Task, UniTask.Delay(SHUTDOWN_TIMEOUT_MS));
				if (win == 1)
					Logger.LogWarning($"[QuicConnector] No ConnectionShutdownComplete after {SHUTDOWN_TIMEOUT_MS} ms, closing the connection anyway.");
			}

			_shutdownTcs = null;
			_isConnected = false;

			try { conn.Dispose(); } catch (Exception e) {
				Logger.LogWarning($"[QuicConnector] Connection close failed: {e.GetType().Name}: {e.Message}");
			}
		}

		public async UniTask Dispose() {
			if (!PlayerLoopHelper.IsMainThread)
				throw new InvalidOperationException($"Send must be called from the Unity main thread (your current {Thread.CurrentThread.ManagedThreadId} thread is not allowed to call Send).");

			if (_disposed)
				return;

			_disposed    = true;
			_isConnected = false;

			// Await full native teardown before disposing config/registration so
			// MsQuicClose is never called while MsQuic worker threads are still
			// delivering DataReceived callbacks (cause of the msquic-openssl crash).
			await DropConnection();

			try { _config.Dispose(); } catch {
				// ignored
			}

			try { _registration.Dispose(); } catch {
				// ignored
			}

			GC.SuppressFinalize(this);
			await UniTask.SwitchToMainThread();
		}
	}
}
#endif
