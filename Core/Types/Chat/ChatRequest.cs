using System;
using Nox.Relay.Core.Types.Contents.Rooms;
using Buffer = Nox.CCK.Utils.Buffer;

namespace Nox.Relay.Core.Types.Chat {
	/// <summary>Sub-types of the <c>Chat 0x18</c> packet, like the <c>Stream</c> sub-types.</summary>
	public enum ChatSubType : byte {
		/// <summary>New message: <c>[channel: u64][text: string]</c></summary>
		Post = 0x00,

		/// <summary>Replacement body of a message: <c>[channel: u64][message: u64][text: string]</c></summary>
		Edit = 0x01,

		/// <summary>Removal of a message: <c>[channel: u64][message: u64]</c></summary>
		Remove = 0x02
	}

	/// <summary>
	/// Chat operation sent to the room, on its own packet type (<c>Chat 0x18</c>). The sub-type tells
	/// a post, an edit and a removal apart.
	/// <para>
	/// Neither the sender nor the identifier of a new message is written: the relay stamps both and
	/// broadcasts the message it stored, so a client cannot post as somebody else nor pick an id.
	/// </para>
	/// </summary>
	public class ChatRequest : RoomRequest {
		/// <summary>Longest text a client may post, in UTF-8 bytes (the relay refuses more).</summary>
		public const int MaxTextBytes = 1024;

		/// <summary>Operation carried by this request.</summary>
		public ChatSubType SubType = ChatSubType.Post;

		/// <summary>Channel of the message, see <see cref="ChatChannel"/>.</summary>
		public ulong Channel = ChatChannel.GENERAL;

		/// <summary>Identifier of the message (edit and removal only).</summary>
		public ulong MessageId;

		/// <summary>Body of the message (post and edit).</summary>
		public string Text = string.Empty;

		/// <summary>Posts a message on a channel; the relay gives it its identifier and dates.</summary>
		/// <exception cref="ArgumentException">When the text is empty or longer than <see cref="MaxTextBytes"/>.</exception>
		public static ChatRequest Post(ulong channel, string text)
			=> new() {
				SubType = ChatSubType.Post,
				Channel = channel,
				Text    = Validate(text)
			};

		/// <summary>Replaces the body of a message of the local player.</summary>
		/// <exception cref="ArgumentException">When the text is empty or longer than <see cref="MaxTextBytes"/>.</exception>
		public static ChatRequest Edit(ulong channel, ulong messageId, string text)
			=> new() {
				SubType   = ChatSubType.Edit,
				Channel   = channel,
				MessageId = messageId,
				Text      = Validate(text)
			};

		/// <summary>Removes a message: its author, or a privileged player of the room.</summary>
		public static ChatRequest Remove(ulong channel, ulong messageId)
			=> new() {
				SubType   = ChatSubType.Remove,
				Channel   = channel,
				MessageId = messageId
			};

		private static string Validate(string text) {
			text ??= string.Empty;

			if (text.Length == 0)
				throw new ArgumentException("Text cannot be empty.", nameof(text));

			if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxTextBytes)
				throw new ArgumentException($"Text cannot exceed {MaxTextBytes} bytes.", nameof(text));

			return text;
		}

		public override Buffer ToBuffer() {
			var buffer = new Buffer();
			buffer.Write((byte)SubType);
			buffer.Write(Channel);

			switch (SubType) {
				case ChatSubType.Post:
					buffer.Write(Text ?? string.Empty);
					break;

				case ChatSubType.Edit:
					buffer.Write(MessageId);
					buffer.Write(Text ?? string.Empty);
					break;

				case ChatSubType.Remove:
					buffer.Write(MessageId);
					break;
			}

			return buffer;
		}

		public override string ToString()
			=> $"{GetType().Name}[InternalId={Room.InternalId}, SubType={SubType}, Channel={Channel}, MessageId={MessageId}, TextLength={Text?.Length ?? 0}]";
	}
}
