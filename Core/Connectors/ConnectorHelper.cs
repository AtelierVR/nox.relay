using System;
using System.Net;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Nox.Relay.Core.Connectors {
	/// <summary>
	/// Helper methods for connectors.
	/// </summary>
	public static class ConnectorHelper {
		/// <summary>
		/// Port used when an address does not name one: <see cref="Uri.Port"/> is <c>-1</c> for a scheme
		/// that declares no default port (and <see cref="IPEndPoint"/> rejects it), so the relay default is
		/// used instead of failing the connection.
		/// </summary>
		public const int DEFAULT_PORT = 23032;

		/// <summary>Port named by a URI, or <see cref="DEFAULT_PORT"/> when it declares none.</summary>
		private static int PortOf(Uri uri)
			=> uri.Port > 0 ? uri.Port : DEFAULT_PORT;

		/// <summary>
		/// Try to parse an IPEndPoint from a string in the format "ip:port".
		/// </summary>
		/// <param name="input"></param>
		/// <param name="endPoint"></param>
		/// <returns></returns>
		public static bool TryParseIPEndPoint(string input, out IPEndPoint endPoint) {
			endPoint = null;
			if (string.IsNullOrWhiteSpace(input))
				return false;

			var parts = input.Split(':');
			if (parts.Length != 2)
				return false;

			if (!IPAddress.TryParse(parts[0], out var ip))
				return false;

			if (!ushort.TryParse(parts[1], out var port))
				return false;

			endPoint = new IPEndPoint(ip, port);
			return true;
		}

		/// <summary>
		/// Splits a relay address into its scheme, its host and its port.
		/// <para>
		/// The host is never resolved here: every connector accepts a name (QUIC builds a
		/// <c>DnsEndPoint</c>, the browser transports let the browser resolve it), and a browser has no DNS
		/// at all. Only the port of the returned endpoint is consumed, but an address that already is an IP
		/// keeps it.
		/// </para>
		/// </summary>
		public static UniTask<(string, string, IPEndPoint)> ParseIPEndPoint(string address, CancellationToken token = default) {
			token.ThrowIfCancellationRequested();

			if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri))
				return UniTask.FromResult<(string, string, IPEndPoint)>((null, null, null));

			if (Uri.CheckHostName(uri.Host) is UriHostNameType.Unknown)
				return UniTask.FromResult<(string, string, IPEndPoint)>((null, null, null));

			var ip = IPAddress.TryParse(uri.Host, out var parsed) ? parsed : IPAddress.Any;
			return UniTask.FromResult<(string, string, IPEndPoint)>((uri.Scheme, uri.Host, new IPEndPoint(ip, PortOf(uri))));
		}


		/// <summary>
		/// Builds the connector for a relay address scheme, or <c>null</c> when no transport can run on the
		/// current platform.
		/// <para>
		/// Each transport states its own compatibility (<see cref="IConnector"/> implementations expose it
		/// as a static <c>IsCompatible</c>), so the same code serves every build: a scheme a page cannot
		/// open falls through to the last arm, which is WebTransport, the only transport a browser has.
		/// </para>
		/// </summary>
		public static IConnector From(string protocol) {
			var scheme = protocol?.ToLowerInvariant();

			#pragma warning disable CS0618 // legacy transports still accepted while the relay advertises them
			return scheme switch {
				WebTransportConnector.PROTOCOL_NAME when WebTransportConnector.IsCompatible       => new WebTransportConnector(),
				WebTransportConnector.SHORT_PROTOCOL_NAME when WebTransportConnector.IsCompatible => new WebTransportConnector(),
#if !UNITY_WEBGL
				QuicConnector.PROTOCOL_NAME when QuicConnector.IsCompatible                       => new QuicConnector(),
#endif
				TcpConnector.PROTOCOL_NAME when TcpConnector.IsCompatible                         => new TcpConnector(),
				UdpConnector.PROTOCOL_NAME when UdpConnector.IsCompatible                         => new UdpConnector(),
				_ when WebTransportConnector.IsCompatible                                         => new WebTransportConnector(),
				_ => null,
			};
			#pragma warning restore CS0618
		}
	}
}
