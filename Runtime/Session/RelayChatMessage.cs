using System;
using Cysharp.Threading.Tasks;
using Nox.CCK.Chat;
using Nox.Players;
using Nox.Sessions;

namespace Nox.Relay.Runtime {
	/// <summary>
	/// A message of a relay session chat, as the relay stored it: it owns the identifier and the two
	/// dates, so the same message is identical for every player of the room.
	/// <para>
	/// The body can be edited by its author, and the message can be removed by its author or by a
	/// privileged player of the room — the relay enforces the same rule.
	/// </para>
	/// </summary>
	internal sealed class RelayChatMessage : IChatMessage {
		private readonly Session _session;

		internal RelayChatMessage(
			Session session,
			IPlayer author,
			ChatMessageSource source,
			IChatComponent content,
			ulong channel,
			ulong messageId,
			DateTime created,
			DateTime updated
		) {
			_session  = session;
			Id        = messageId.ToString();
			Author    = author;
			Source    = source;
			Content   = content ?? ChatComponent.Empty;
			Time      = created;
			Updated   = updated;
			Channel   = channel;
			MessageId = messageId;
		}

		public string Id { get; }

		public IPlayer Author { get; }

		public ChatMessageSource Source { get; }

		public IChatComponent Content { get; private set; }

		/// <summary>Time the relay received the message.</summary>
		public DateTime Time { get; }

		/// <summary>Time of its last edit, equal to <see cref="Time"/> until it is edited.</summary>
		public DateTime Updated { get; private set; }

		/// <summary>Whether the body changed since it was posted.</summary>
		public bool IsEdited
			=> Updated != Time;

		/// <summary>Channel the message was posted on.</summary>
		public ulong Channel { get; }

		/// <summary>Identifier the relay gave the message, unique for the instance.</summary>
		public ulong MessageId { get; }

		/// <summary>
		/// Its author may edit it; its author or a privileged player may remove it. Both are hints for
		/// the UI, the relay decides.
		/// </summary>
		public ChatMessageFlags Flags {
			get {
				if (Source != ChatMessageSource.Player || Author == null)
					return ChatMessageFlags.None;

				var flags = ChatMessageFlags.None;

				if (Author.IsLocal)
					flags |= ChatMessageFlags.Editable;

				if (Author.IsLocal || Author.IsPrivileged)
					flags |= ChatMessageFlags.Removable;

				return flags;
			}
		}

		public UniTask<bool> Edit(IChatComponent content)
			=> _session != null && content != null
				? _session.EditMessage(this, content)
				: UniTask.FromResult(false);

		public UniTask<bool> Remove()
			=> _session != null
				? _session.RemoveMessage(this)
				: UniTask.FromResult(false);

		/// <summary>Applies the edit broadcast by the relay.</summary>
		internal void ApplyEdit(IChatComponent content, DateTime updated) {
			if (content != null)
				Content = content;

			Updated = updated;
		}
	}
}
