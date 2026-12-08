namespace Nox.Relay.Core.Types {
	/// <summary>
	/// All packet types exchanged between clients and the relay.
	/// Mirrors the Rust <c>PacketType</c> enum from <c>relay/src/proto/packet_type.rs</c>.
	/// </summary>
	public enum PacketType : byte {
		None = 0xFF,

		// System Messages
		Disconnect = 0x00,
		Handshake  = 0x01,
		Message    = 0x02,
		Reliable   = 0x03,
		Latency    = 0x04,

		Authentication      = 0x05,
		Enter               = 0x06,
		Quit                = 0x07,
		Custom              = 0x08,
		PasswordRequirement = 0x09,
		Traveling           = 0x0A,
		Transform           = 0x0B,
		Teleport            = 0x0C,
		AvatarChanged       = 0x0D,
		ServerConfig        = 0x0E,
		Properties          = 0x0F,
		Join                = 0x10,
		Leave               = 0x11,
		PlayerUpdate        = 0x12,
		Sessions            = 0x13,
		Stream              = 0x14,
		Event               = 0x15,
		Entities            = 0x16,

		/// <summary>
		/// Server asks the client to go somewhere: another relay (with a transfer token) when the
		/// address is set, or another instance of the same relay otherwise.
		/// </summary>
		Transfer = 0x17,

		/// <summary>Chat message on a channel, see <see cref="Chat.ChatRequest"/>.</summary>
		Chat = 0x18,
	}
}
