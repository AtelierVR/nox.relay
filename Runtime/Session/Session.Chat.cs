using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nox.CCK.Chat;
using Nox.Players;
using Nox.Relay.Core.Types.Chat;
using Nox.Sessions;
using UnityEngine.Events;
using Logger = Nox.CCK.Utils.Logger;
using Player = Nox.Relay.Runtime.Players.Player;

namespace Nox.Relay.Runtime {
	/// <summary>
	/// Chat of a relay session: the relay keeps the messages and is their authority (identifier and
	/// dates), the client only keeps the history it received, on a channel identified by the unsigned
	/// CRC-64 of its name (<see cref="ChatChannel.FromName"/>), <see cref="ChatChannel.GENERAL"/>
	/// being the default one.
	/// <para>
	/// A broadcast reaches every player of the room, its author included, so the message shown is
	/// always the one the relay stored: no local echo, no duplicate, and an edit is applied the same
	/// way for everybody.
	/// </para>
	/// </summary>
	public sealed partial class Session : IChatSession {
		private readonly List<RelayChatMessage> _chat = new();
		private readonly Dictionary<string, RelayChatMessage> _chatById = new();

		private ulong _chatChannel = ChatChannel.GENERAL;

		public UnityEvent<IChatMessage> OnMessageAdded { get; } = new();
		public UnityEvent<IChatMessage> OnMessageUpdated { get; } = new();
		public UnityEvent<IChatMessage> OnMessageRemoved { get; } = new();

		/// <summary>Channel the local client reads and posts on.</summary>
		public ulong ChatChannelId
			=> _chatChannel;

		/// <summary>Reads and posts on the channel whose name hashes to <see cref="ChatChannel.FromName"/>.</summary>
		public void SetChatChannel(string name)
			=> SetChatChannel(ChatChannel.FromName(name));

		/// <summary>Reads and posts on the channel with the given identifier.</summary>
		public void SetChatChannel(ulong channel) {
			if (_chatChannel == channel)
				return;

			_chatChannel = channel;
			_chat.Clear();
			_chatById.Clear();
			OnChannelMembersChanged.Invoke();

			if (Room != null)
				RefreshChannel(channel).Forget();
		}

		public ChatSessionFlags Flags
			=> IsConnected && LocalPlayer != null
				? ChatSessionFlags.CanSend
				: ChatSessionFlags.None;

		public int Count
			=> _chat.Count;

		public IChatMessage Get(string messageId)
			=> messageId != null && _chatById.TryGetValue(messageId, out var message)
				? message
				: null;

		public UniTask<IChatMessage[]> Fetch(IChatHistoryQuery query, CancellationToken token = default) {
			IEnumerable<RelayChatMessage> messages = _chat;

			if (query?.After is { } after)
				messages = messages.Where(message => message.Time > after);

			if (query?.Before is { } before)
				messages = messages.Where(message => message.Time < before);

			if (query != null && query.Limit > 0) {
				var ordered = messages.ToList();

				if (ordered.Count > query.Limit)
					ordered.RemoveRange(0, ordered.Count - query.Limit);

				return UniTask.FromResult(ordered.Cast<IChatMessage>().ToArray());
			}

			return UniTask.FromResult(messages.Cast<IChatMessage>().ToArray());
		}

		/// <summary>
		/// Posts a message on the current channel. The relay answers by broadcasting the message it
		/// stored, so the result only tells that the request was accepted.
		/// </summary>
		public async UniTask<bool> Send(IChatComponent content) {
			if (content == null || Room == null || LocalPlayer == null || !IsConnected)
				return false;

			var text = content.ToPlainText() ?? string.Empty;

			if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > ChatRequest.MaxTextBytes)
				return false;

			return await Room.Chat(ChatRequest.Post(_chatChannel, text));
		}

		/// <summary>Replaces the body of a message the local player wrote.</summary>
		internal async UniTask<bool> EditMessage(RelayChatMessage message, IChatComponent content) {
			if (message == null || content == null || Room == null || !IsConnected)
				return false;

			if (!message.Flags.HasFlag(ChatMessageFlags.Editable))
				return false;

			var text = content.ToPlainText() ?? string.Empty;

			if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > ChatRequest.MaxTextBytes)
				return false;

			return await Room.Chat(ChatRequest.Edit(message.Channel, message.MessageId, text));
		}

		/// <summary>Removes a message: its author, or a privileged player of the room.</summary>
		internal async UniTask<bool> RemoveMessage(RelayChatMessage message) {
			if (message == null || Room == null || !IsConnected)
				return false;

			if (!message.Flags.HasFlag(ChatMessageFlags.Removable))
				return false;

			return await Room.Chat(ChatRequest.Remove(message.Channel, message.MessageId));
		}

		/// <summary>Drops the local history: it is rebuilt from the next messages the relay sends.</summary>
		public UniTask Clear() {
			_chat.Clear();
			_chatById.Clear();
			return UniTask.CompletedTask;
		}

		public UniTask<bool> Remove(string messageId)
			=> Get(messageId) is RelayChatMessage message
				? RemoveMessage(message)
				: UniTask.FromResult(false);

		/// <summary>Applies a chat operation broadcast by the relay.</summary>
		internal void OnChatHandler(ChatEvent @event) {
			if (@event == null)
				return;

			switch (@event.SubType) {
				case ChatSubType.Post: {
					if (@event.Channel != _chatChannel)
						return;

					var author = _entities.GetEntity<Player>(@event.SenderId) as IPlayer;

					if (author == null) {
						Logger.LogWarning($"Player with ID {@event.SenderId} not found for Chat event", tag: Tag);
						return;
					}

					Add(
						new RelayChatMessage(
							this,
							author,
							ChatMessageSource.Player,
							ChatComponent.Plain(@event.Text ?? string.Empty),
							@event.Channel,
							@event.MessageId,
							@event.CreatedAt,
							@event.UpdatedAt
						)
					);
					break;
				}

				case ChatSubType.Edit:
					if (Find(@event) is { } edited)
						Update(edited, ChatComponent.Plain(@event.Text ?? string.Empty), @event.UpdatedAt);
					break;

				case ChatSubType.Remove:
					if (Find(@event) is { } removed)
						Drop(removed);
					break;
			}
		}

		private RelayChatMessage Find(ChatEvent @event)
			=> _chatById.TryGetValue(@event.MessageId.ToString(), out var message)
				? message
				: null;

		private void Add(RelayChatMessage message) {
			if (message == null || _chatById.ContainsKey(message.Id))
				return;

			_chat.Add(message);
			_chatById[message.Id] = message;
			OnMessageAdded.Invoke(message);
		}

		private void Update(RelayChatMessage message, IChatComponent content, DateTime updated) {
			message.ApplyEdit(content, updated);
			OnMessageUpdated.Invoke(message);
		}

		private void Drop(RelayChatMessage message) {
			if (message == null || !_chat.Remove(message))
				return;

			_chatById.Remove(message.Id);
			OnMessageRemoved.Invoke(message);
		}
	}
}
