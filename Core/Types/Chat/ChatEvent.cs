using System;
using Nox.Relay.Core.Types.Content.Rooms;
using Buffer = Nox.CCK.Utils.Buffer;

namespace Nox.Relay.Core.Types.Chat {
	/// <summary>
	/// Chat broadcast of the room, on the <c>Chat 0x18</c> packet. The sub-type tells a post, an edit
	/// and a removal apart:
	/// <para>
	/// Post / Edit: <c>[channel: u64][message: u64][sender: u32][created: i64][updated: i64][text]</c>
	/// </para>
	/// <para>
	/// Remove: <c>[channel: u64][message: u64]</c>
	/// </para>
	/// The message comes from the relay, which stamped its identifier and its dates: a reader knows it
	/// was edited when <see cref="Updated"/> differs from <see cref="Created"/>.
	/// </summary>
	public class ChatEvent : RoomResponse {
		/// <summary>Operation carried by this broadcast.</summary>
		public ChatSubType SubType;

		/// <summary>Channel of the message, see <see cref="ChatChannel"/>.</summary>
		public ulong Channel;

		/// <summary>Identifier the relay gave the message, unique for the instance.</summary>
		public ulong MessageId;

		/// <summary>Id of the <see cref="Nox.Relay.Core.Players.Player"/> who posted the message.</summary>
		public uint SenderId;

		/// <summary>Time the relay received the message, in Unix milliseconds (UTC).</summary>
		public long Created;

		/// <summary>Time of its last edit, equal to <see cref="Created"/> until it is edited.</summary>
		public long Updated;

		/// <summary>Body of the message (post and edit).</summary>
		public string Text = string.Empty;

		/// <summary>Creation time as a <see cref="DateTime"/> (UTC).</summary>
		public DateTime CreatedAt
			=> DateTimeOffset.FromUnixTimeMilliseconds(Created).UtcDateTime;

		/// <summary>Time of the last edit as a <see cref="DateTime"/> (UTC).</summary>
		public DateTime UpdatedAt
			=> DateTimeOffset.FromUnixTimeMilliseconds(Updated).UtcDateTime;

		/// <summary>Whether this broadcast posts a new message.</summary>
		public bool IsPost
			=> SubType == ChatSubType.Post;

		/// <summary>Whether this broadcast replaces the body of a message.</summary>
		public bool IsEdit
			=> SubType == ChatSubType.Edit;

		/// <summary>Whether this broadcast removes a message.</summary>
		public bool IsRemove
			=> SubType == ChatSubType.Remove;

		/// <summary>Whether the message was edited since it was posted.</summary>
		public bool IsEdited
			=> Updated != Created;

		public override bool FromBuffer(Buffer buffer) {
			buffer.Start();

			SubType = (ChatSubType)buffer.ReadByte();
			Channel = unchecked((ulong)buffer.ReadLong());
			MessageId = unchecked((ulong)buffer.ReadLong());

			switch (SubType) {
				case ChatSubType.Post:
				case ChatSubType.Edit:
					SenderId = buffer.ReadUInt();
					Created   = buffer.ReadLong();
					Updated   = buffer.ReadLong();
					Text      = buffer.ReadString() ?? string.Empty;
					break;

				case ChatSubType.Remove:
					break;

				default:
					return false;
			}

			return true;
		}

		public override string ToString()
			=> $"{GetType().Name}[InternalId={Room.InternalId}, SubType={SubType}, Channel={Channel}, MessageId={MessageId}, SenderId={SenderId}, Edited={IsEdited}, TextLength={Text.Length}]";
	}
}
