using Nox.CCK.Utils;

namespace Nox.Relay.Core.Types.Chat {
	/// <summary>
	/// Channel of a chat message: an unsigned 64 bit id the client computes from the channel name
	/// with <see cref="Hash.CRC64"/>, so two peers of the same channel agree without the relay
	/// knowing the name. Like the stream channels, the id itself is the only thing on the wire, and
	/// the empty name hashes to <c>0</c>, the general channel.
	/// </summary>
	public static class ChatChannel {
		/// <summary>The general channel, used when a client does not name one.</summary>
		public const ulong GENERAL = 0;

		/// <summary>Identifier of a channel name; empty (or <c>null</c>) is <see cref="GENERAL"/>.</summary>
		public static ulong FromName(string name)
			=> unchecked((ulong)Hash.CRC64(name ?? string.Empty));
	}
}
