using System;
using Nox.Relay.Core.Types.Content.Rooms;
using Buffer = Nox.CCK.Utils.Buffer;

namespace Nox.Relay.Core.Types.Chat {
	/// <summary>One entry of a channel list: what a reader needs to show it.</summary>
	public readonly struct ChatChannelSummary {
		public readonly ulong Channel;
		public readonly string Display;
		public readonly uint Owner;
		public readonly ChatAccess Access;
		public readonly ushort MemberCount;

		public ChatChannelSummary(
			ulong channel,
			string display,
			uint owner,
			ChatAccess access,
			ushort memberCount
		) {
			Channel     = channel;
			Display     = display;
			Owner       = owner;
			Access      = access;
			MemberCount = memberCount;
		}
	}

	/// <summary>
	/// Channel broadcast of the room, on the <c>Chat 0x18</c> packet: the operation byte tells what
	/// it carries (see <see cref="ChatChannelOp"/>).
	/// </summary>
	public class ChatChannelEvent : RoomResponse {
		/// <summary>Operation carried by this broadcast.</summary>
		public ChatChannelOp Operation;

		/// <summary>Channel concerned.</summary>
		public ulong Channel;

		/// <summary>Name of the channel (<see cref="ChatChannelOp.Channel"/>).</summary>
		public string Display = string.Empty;

		/// <summary>Owner of the channel (<see cref="ChatChannelOp.Channel"/>); <c>0</c> is the master.</summary>
		public uint Owner;

		/// <summary>How to join the channel (<see cref="ChatChannelOp.Channel"/>).</summary>
		public ChatAccess Access;

		/// <summary>Members of the channel (<see cref="ChatChannelOp.Channel"/>).</summary>
		public uint[] Members = Array.Empty<uint>();

		/// <summary>Channels known by the relay (<see cref="ChatChannelOp.Channels"/>).</summary>
		public ChatChannelSummary[] Channels = Array.Empty<ChatChannelSummary>();

		/// <summary>Player who asked to join (<see cref="ChatChannelOp.Requested"/>) or was invited.</summary>
		public uint Player;

		/// <summary>Reason of the refusal (<see cref="ChatChannelOp.Denied"/>).</summary>
		public ChatChannelError Error;

		public bool IsChannel
			=> Operation == ChatChannelOp.Channel;

		public bool IsChannels
			=> Operation == ChatChannelOp.Channels;

		public bool IsLeft
			=> Operation == ChatChannelOp.Left;

		public bool IsDeleted
			=> Operation == ChatChannelOp.Deleted;

		public bool IsInvited
			=> Operation == ChatChannelOp.Invited;

		public bool IsRequested
			=> Operation == ChatChannelOp.Requested;

		public bool IsDenied
			=> Operation == ChatChannelOp.Denied;

		public override bool FromBuffer(Buffer buffer) {
			buffer.Start();

			Operation = (ChatChannelOp)buffer.ReadByte();

			switch (Operation) {
				case ChatChannelOp.Channel: {
					Channel = unchecked((ulong)buffer.ReadLong());
					Display = buffer.ReadString() ?? string.Empty;
					Owner   = buffer.ReadUInt();
					Access  = (ChatAccess)buffer.ReadByte();

					var count = buffer.ReadUShort();
					Members   = new uint[count];

					for (var index = 0; index < count; index++)
						Members[index] = buffer.ReadUInt();

					break;
				}

				case ChatChannelOp.Channels: {
					var count = buffer.ReadUShort();
					Channels  = new ChatChannelSummary[count];

					for (var index = 0; index < count; index++) {
						var channel = unchecked((ulong)buffer.ReadLong());
						var display = buffer.ReadString() ?? string.Empty;
						var owner   = buffer.ReadUInt();
						var access  = (ChatAccess)buffer.ReadByte();
						var members = buffer.ReadUShort();

						Channels[index] = new ChatChannelSummary(channel, display, owner, access, members);
					}

					break;
				}

				case ChatChannelOp.Requested:
					Channel = unchecked((ulong)buffer.ReadLong());
					Player  = buffer.ReadUInt();
					break;

				case ChatChannelOp.Denied:
					Channel = unchecked((ulong)buffer.ReadLong());
					Error   = (ChatChannelError)buffer.ReadByte();
					break;

				case ChatChannelOp.Left:
				case ChatChannelOp.Deleted:
				case ChatChannelOp.Invited:
					Channel = unchecked((ulong)buffer.ReadLong());
					break;

				default:
					return false;
			}

			return true;
		}

		public override string ToString()
			=> $"{GetType().Name}[InternalId={Room.InternalId}, Operation={Operation}, Channel={Channel}, Owner={Owner}, Members={Members.Length}]";
	}
}
