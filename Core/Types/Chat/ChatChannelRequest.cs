using System;
using Nox.Relay.Core.Types.Contents.Rooms;
using Buffer = Nox.CCK.Utils.Buffer;

namespace Nox.Relay.Core.Types.Chat {
	/// <summary>
	/// Operations of the chat channels, carried by the <c>Chat 0x18</c> packet: the message sub-types
	/// take <c>0x00</c>–<c>0x0F</c>, so the channel operations start at <c>0x10</c>.
	/// </summary>
	public enum ChatChannelOp : byte {
		/// <summary>None: <c>[]</c></summary>
		List = 0x10,

		/// <summary><c>[channel: u64][access: u8][display: string][password: string]</c></summary>
		Create = 0x11,

		/// <summary><c>[channel: u64][password: string]</c></summary>
		Join = 0x12,

		/// <summary><c>[channel: u64]</c></summary>
		Leave = 0x13,

		/// <summary><c>[channel: u64]</c></summary>
		Delete = 0x14,

		/// <summary><c>[channel: u64][player: u32]</c></summary>
		Invite = 0x15,

		/// <summary><c>[channel: u64]</c></summary>
		Request = 0x16,

		/// <summary><c>[channel: u64][player: u32]</c></summary>
		Approve = 0x17,

		/// <summary><c>[channel: u64]</c></summary>
		Info = 0x18,

		/// <summary>Gives the channel to another member: <c>[channel: u64][player: u32]</c></summary>
		Transfer = 0x19,

		/// <summary>One channel with its members: <c>[channel][display][owner: u32][access: u8][count: u16][ids…]</c></summary>
		Channel = 0x80,

		/// <summary>Every channel: <c>[count: u16]</c> then per channel <c>[channel][display][owner][access][count: u16]</c></summary>
		Channels = 0x81,

		/// <summary>Left: <c>[channel: u64]</c></summary>
		Left = 0x82,

		/// <summary>Deleted: <c>[channel: u64]</c></summary>
		Deleted = 0x83,

		/// <summary>Invited to: <c>[channel: u64]</c></summary>
		Invited = 0x84,

		/// <summary>Asked to join (sent to the owner): <c>[channel: u64][player: u32]</c></summary>
		Requested = 0x85,

		/// <summary>Refused: <c>[channel: u64][error: u8]</c></summary>
		Denied = 0x86
	}

	/// <summary>How a player may join a channel.</summary>
	public enum ChatAccess : byte {
		/// <summary>Anyone may join.</summary>
		Open = 0x00,

		/// <summary>Only the players a member invited may join.</summary>
		Invite = 0x01,

		/// <summary>A player asks, the owner approves.</summary>
		Request = 0x02,

		/// <summary>Joining needs the password given at creation.</summary>
		Password = 0x03
	}

	/// <summary>Why a channel operation was refused.</summary>
	public enum ChatChannelError : byte {
		NotFound = 0x00,
		Exists = 0x01,
		Access = 0x02,
		Password = 0x03,
		Owner = 0x04,
		AlreadyMember = 0x05,
		Invalid = 0x06
	}

	/// <summary>
	/// Channel operation sent to the room, on the <c>Chat 0x18</c> packet (same packet as the
	/// messages, the operation byte telling them apart).
	/// </summary>
	public class ChatChannelRequest : RoomRequest {
		/// <summary>Operation carried by this request.</summary>
		public ChatChannelOp Operation = ChatChannelOp.List;

		/// <summary>Channel the operation applies to.</summary>
		public ulong Channel;

		/// <summary>How to join it (create only).</summary>
		public ChatAccess Access = ChatAccess.Open;

		/// <summary>Name of the channel (create only).</summary>
		public string Display = string.Empty;

		/// <summary>Password of the channel (create and join).</summary>
		public string Password = string.Empty;

		/// <summary>Player concerned by an invitation or an approval.</summary>
		public uint Player;

		public static ChatChannelRequest List()
			=> new() { Operation = ChatChannelOp.List };

		public static ChatChannelRequest Create(ulong channel, string display, ChatAccess access, string password = null)
			=> new() {
				Operation = ChatChannelOp.Create,
				Channel   = channel,
				Display   = display ?? string.Empty,
				Access    = access,
				Password  = password ?? string.Empty
			};

		public static ChatChannelRequest Join(ulong channel, string password = null)
			=> new() {
				Operation = ChatChannelOp.Join,
				Channel   = channel,
				Password  = password ?? string.Empty
			};

		public static ChatChannelRequest Leave(ulong channel)
			=> new() { Operation = ChatChannelOp.Leave, Channel = channel };

		public static ChatChannelRequest Delete(ulong channel)
			=> new() { Operation = ChatChannelOp.Delete, Channel = channel };

		public static ChatChannelRequest Invite(ulong channel, uint player)
			=> new() { Operation = ChatChannelOp.Invite, Channel = channel, Player = player };

		public static ChatChannelRequest Request(ulong channel)
			=> new() { Operation = ChatChannelOp.Request, Channel = channel };

		public static ChatChannelRequest Approve(ulong channel, uint player)
			=> new() { Operation = ChatChannelOp.Approve, Channel = channel, Player = player };

		public static ChatChannelRequest Info(ulong channel)
			=> new() { Operation = ChatChannelOp.Info, Channel = channel };

		/// <summary>Gives the channel to another member (its owner only).</summary>
		public static ChatChannelRequest Transfer(ulong channel, uint player)
			=> new() { Operation = ChatChannelOp.Transfer, Channel = channel, Player = player };

		public override Buffer ToBuffer() {
			var buffer = new Buffer();
			buffer.Write((byte)Operation);

			switch (Operation) {
				case ChatChannelOp.List:
					break;

				case ChatChannelOp.Create:
					buffer.Write(Channel);
					buffer.Write((byte)Access);
					buffer.Write(Display ?? string.Empty);
					buffer.Write(Password ?? string.Empty);
					break;

				case ChatChannelOp.Join:
					buffer.Write(Channel);
					buffer.Write(Password ?? string.Empty);
					break;

				case ChatChannelOp.Invite:
				case ChatChannelOp.Approve:
				case ChatChannelOp.Transfer:
					buffer.Write(Channel);
					buffer.Write(Player);
					break;

				case ChatChannelOp.Leave:
				case ChatChannelOp.Delete:
				case ChatChannelOp.Request:
				case ChatChannelOp.Info:
					buffer.Write(Channel);
					break;
			}

			return buffer;
		}

		public override string ToString()
			=> $"{GetType().Name}[InternalId={Room.InternalId}, Operation={Operation}, Channel={Channel}, Player={Player}]";
	}
}
