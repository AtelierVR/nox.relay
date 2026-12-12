using System.Net;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.Events;
using Buffer = Nox.CCK.Utils.Buffer;

namespace Nox.Relay.Core.Connectors {
	/// <summary>
	/// Interface for a network connector.
	/// </summary>
	public interface IConnector {
		/// <summary>
		/// Get the name of the protocol used by this connector.
		/// </summary>
		/// <returns></returns>
		string Protocol { get; }

		/// <summary>
		/// Check if the connector is connected.
		/// </summary>
		/// <returns></returns>
		bool IsConnected { get; }

		/// <summary>
		/// Get the local endpoint of the connector.
		/// </summary>
		/// <returns></returns>
		EndPoint EndPoint { get; }

		/// <summary>
		/// Connect to a remote address and port.
		/// </summary>
		/// <param name="address"></param>
		/// <param name="port"></param>
		/// <param name="token">Cancellation token to abort the connection attempt.</param>
		/// <returns></returns>
		UniTask<bool> Connect(string address, ushort port, CancellationToken token = default);

		/// <summary>
		/// Get or set the largest payload a single datagram may carry, excluding the headers the transport
		/// adds itself (IP/UDP, QUIC framing, stream chunking). A sender that frames its data can spend
		/// everything up to this value on it.
		/// </summary>
		ushort Mtu { get; set; }

		/// <summary>
		/// Close the connector.
		/// </summary>
		/// <returns></returns>
		UniTask Close();

		/// <summary>
		/// Dispose the connector and release all resources.
		/// </summary>
		/// <returns></returns>
		UniTask Dispose();

		/// <summary>
		/// Event triggered when a packet is received.
		/// </summary>
		UnityEvent<ReceivedPacket> OnReceived { get; }

		/// <summary>
		/// Send a buffer through the connector.
		/// </summary>
		/// <param name="buffer">The framed packet buffer to send.</param>
		/// <param name="type">The channel to use. Defaults to <see cref="SendType.Auto"/>, which inspects the packet type byte and routes Transform/Voice packets as datagrams and all others as bi-directional streams.</param>
		/// <returns></returns>
		UniTask<bool> Send(Buffer buffer, SendType type = SendType.Auto);

		/// <summary>
		/// Sends a datagram without creating a task, for the streams that emit every frame (voice, transforms):
		/// one <see cref="UniTask"/> per packet would fill the player loop with pending sends that never complete.
		/// Only the transports with a synchronous datagram channel answer true; the others refuse the packet and
		/// the caller drops it, which a lossy stream expects.
		/// </summary>
		/// <param name="buffer">The framed packet buffer to send.</param>
		/// <param name="type">The channel to use; only <see cref="SendType.Datagram"/> is served.</param>
		bool TrySend(Buffer buffer, SendType type = SendType.Datagram);

		/// <summary>
		/// Event triggered when the connector is connected.
		/// Is true if the connection was successful, false otherwise.
		/// </summary>
		UnityEvent<bool> OnConnected { get; }

		/// <summary>
		/// Event triggered when the connector is disconnected.
		/// <remarks>The string parameter contains the reason for disconnection.</remarks>
		/// </summary>
		UnityEvent<string> OnDisconnected { get; }
	}
}