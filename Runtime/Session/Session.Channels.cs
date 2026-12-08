using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using Nox.Players;
using Nox.Relay.Core.Types.Chat;
using Nox.Sessions;
using UnityEngine.Events;
using Logger = Nox.CCK.Utils.Logger;
using Player = Nox.Relay.Runtime.Players.Player;

namespace Nox.Relay.Runtime {
	/// <summary>
	/// What the client knows about a chat channel: its name, its owner, how to join it and, when the
	/// player belongs to it, who else does.
	/// </summary>
	public sealed class ChatChannelInfo {
		public ulong Id;
		public string Display = string.Empty;

		/// <summary>Player who created the channel; <c>0</c> (the instance master) for the general one.</summary>
		public uint Owner;

		public ChatAccess Access;

		/// <summary>Number of members, as the channel list reports it.</summary>
		public int MemberCount;

		/// <summary>Members, when the channel was described to one of them.</summary>
		public uint[] Members = Array.Empty<uint>();

		/// <summary>Whether the local player belongs to the channel.</summary>
		public bool IsMember;

		/// <summary>Whether this is the general channel every player belongs to.</summary>
		public bool IsGeneral
			=> Id == ChatChannel.GENERAL;

		public override string ToString()
			=> $"{nameof(ChatChannelInfo)}[Id={Id}, Display={Display}, Owner={Owner}, Access={Access}, Members={MemberCount}, IsMember={IsMember}]";
	}

	/// <summary>
	/// Chat channels of the relay session: the list the relay knows, the ones the local player joined
	/// and the operations on them. A channel is identified by the unsigned CRC-64 of its name, which
	/// the client computes with <see cref="Core.Types.Chat.ChatChannel.FromName"/>.
	/// <para>
	/// The general channel (<see cref="Core.Types.Chat.ChatChannel.GENERAL"/>) always exists: every
	/// player belongs to it, it cannot be left nor removed, and its owner is the instance master.
	/// </para>
	/// </summary>
	public sealed partial class Session : IChatChannelSession {
		private readonly Dictionary<ulong, ChatChannelInfo> _channels = new();

		/// <summary>Channel the local client asked to join or created, waiting for its description.</summary>
		private ulong _pendingChannel;

		/// <summary>Raised when the members (or the owner) of the current channel changed.</summary>
		public UnityEvent OnChannelMembersChanged { get; } = new();

		/// <summary>Name of the channel the chat shows, or <c>null</c> when it has none.</summary>
		public string ChannelDisplay
			=> GetChannel(_chatChannel)?.Display;

		/// <summary>Player who owns the channel; <c>0</c> when nobody does (the session itself).</summary>
		public uint ChannelOwner
			=> GetChannel(_chatChannel)?.Owner ?? 0u;

		/// <summary>Members of the channel, in the order they joined.</summary>
		public IReadOnlyList<IPlayer> ChannelMembers
			=> MembersOf(_chatChannel);

		/// <summary>Raised when the set of known channels changed.</summary>
		public UnityEvent OnChannelsChanged { get; } = new();

		/// <summary>Raised when a channel was described (name, owner, access, members).</summary>
		public UnityEvent<ChatChannelInfo> OnChannelChanged { get; } = new();

		/// <summary>Raised when the local player left a channel, or when it was deleted.</summary>
		public UnityEvent<ulong> OnChannelLeft { get; } = new();

		/// <summary>Raised for the owner of a channel when somebody asks to join it.</summary>
		public UnityEvent<ulong, uint> OnChannelRequested { get; } = new();

		/// <summary>Raised when a member invited the local player to a channel.</summary>
		public UnityEvent<ulong> OnChannelInvited { get; } = new();

		/// <summary>Raised when the relay refused a channel operation.</summary>
		public UnityEvent<ulong, ChatChannelError> OnChannelDenied { get; } = new();

		/// <summary>Channels known by the relay.</summary>
		public IReadOnlyCollection<ChatChannelInfo> Channels
			=> _channels.Values;

		public ChatChannelInfo GetChannel(ulong channel)
			=> _channels.TryGetValue(channel, out var info) ? info : null;

		/// <summary>
		/// Drops what was known of the previous room and seeds the general channel, which every player
		/// belongs to and the relay always answers for.
		/// </summary>
		internal void ResetChannels() {
			_channels.Clear();
			_pendingChannel = 0;

			GetOrCreate(ChatChannel.GENERAL);
			OnChannelsChanged.Invoke();
		}

		/// <summary>Asks the relay for the channel list, then for the members of the current channel.</summary>
		public async UniTask<bool> RefreshChannels() {
			if (Room == null)
				return false;

			var listed = await Room.ChatChannel(ChatChannelRequest.List());
			await RefreshChannel(_chatChannel);

			return listed;
		}

		/// <summary>Asks the relay for the description of a channel, members included.</summary>
		public async UniTask<bool> RefreshChannel(ulong channel)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Info(channel));

		/// <summary>
		/// Creates a channel named <paramref name="display"/>; its identifier is the CRC-64 of that
		/// name, so every player of the room computes the same one.
		/// </summary>
		public async UniTask<bool> CreateChannel(string display, ChatAccess access = ChatAccess.Open, string password = null) {
			if (Room == null || string.IsNullOrWhiteSpace(display))
				return false;

			var channel = ChatChannel.FromName(display);
			_pendingChannel = channel;

			return await Room.ChatChannel(ChatChannelRequest.Create(channel, display, access, password));
		}

		/// <summary>Joins a channel: open channels take anyone, the others follow their access.</summary>
		public async UniTask<bool> JoinChannel(ulong channel, string password = null) {
			if (Room == null)
				return false;

			_pendingChannel = channel;

			return await Room.ChatChannel(ChatChannelRequest.Join(channel, password));
		}

		/// <summary>Leaves a channel; the general one cannot be left.</summary>
		public async UniTask<bool> LeaveChannel(ulong channel)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Leave(channel));

		/// <summary>Deletes a channel: its owner, or a privileged player of the room.</summary>
		public async UniTask<bool> DeleteChannel(ulong channel)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Delete(channel));

		/// <summary>Invites a player to a channel the local player belongs to.</summary>
		public async UniTask<bool> InviteToChannel(ulong channel, uint player)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Invite(channel, player));

		/// <summary>Asks the owner of a channel to join it.</summary>
		public async UniTask<bool> RequestChannel(ulong channel)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Request(channel));

		/// <summary>Approves the request of a player, as the owner of the channel.</summary>
		public async UniTask<bool> ApproveChannel(ulong channel, uint player)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Approve(channel, player));

		/// <summary>Gives a channel the local player owns to another member.</summary>
		public async UniTask<bool> TransferChannel(ulong channel, uint player)
			=> Room != null && await Room.ChatChannel(ChatChannelRequest.Transfer(channel, player));

		/// <summary>Applies a channel broadcast of the relay.</summary>
		internal void OnChatChannelHandler(ChatChannelEvent @event) {
			if (@event == null)
				return;

			switch (@event.Operation) {
				case ChatChannelOp.Channel:
					ApplyChannel(@event);
					break;

				case ChatChannelOp.Channels:
					ApplyChannelList(@event);
					break;

				case ChatChannelOp.Left:
				case ChatChannelOp.Deleted:
					DropChannel(@event.Channel);
					break;

				case ChatChannelOp.Invited:
					OnChannelInvited.Invoke(@event.Channel);
					break;

				case ChatChannelOp.Requested:
					OnChannelRequested.Invoke(@event.Channel, @event.Player);
					break;

				case ChatChannelOp.Denied:
					if (_pendingChannel == @event.Channel)
						_pendingChannel = 0;

					Logger.LogWarning(
						$"Chat channel {@event.Channel} refused the operation: {@event.Error}",
						tag: Tag
					);

					OnChannelDenied.Invoke(@event.Channel, @event.Error);
					break;
			}
		}

		private void ApplyChannel(ChatChannelEvent @event) {
			var info = GetOrCreate(@event.Channel);
			var local = LocalPlayer?.Id ?? uint.MaxValue;

			info.Display       = @event.Display;
			info.Owner         = @event.Owner;
			info.Access        = @event.Access;
			info.Members       = @event.Members ?? Array.Empty<uint>();
			info.MemberCount   = info.Members.Length;
			info.IsMember      = @event.Channel == ChatChannel.GENERAL || info.Members.Contains(local);

			if (_pendingChannel == @event.Channel && info.IsMember) {
				_pendingChannel = 0;

				if (ChatChannelId != @event.Channel)
					SetChatChannel(@event.Channel);
			}

			OnChannelChanged.Invoke(info);
			OnChannelsChanged.Invoke();

			if (info.Id == _chatChannel)
				OnChannelMembersChanged.Invoke();
		}

		private void ApplyChannelList(ChatChannelEvent @event) {
			var seen = new HashSet<ulong> { ChatChannel.GENERAL };

			foreach (var summary in @event.Channels ?? Array.Empty<ChatChannelSummary>()) {
				var info = GetOrCreate(summary.Channel);

				info.Display     = summary.Display;
				info.Owner       = summary.Owner;
				info.Access      = summary.Access;
				info.MemberCount = summary.MemberCount;
				seen.Add(summary.Channel);
			}

			foreach (var channel in _channels.Keys.Where(channel => !seen.Contains(channel)).ToArray())
				_channels.Remove(channel);

			OnChannelsChanged.Invoke();
		}

		private void DropChannel(ulong channel) {
			_channels.Remove(channel);

			if (ChatChannelId == channel)
				SetChatChannel(ChatChannel.GENERAL);

			OnChannelLeft.Invoke(channel);
			OnChannelsChanged.Invoke();
			OnChannelMembersChanged.Invoke();
		}

		/// <summary>Members of a channel, resolved against the entities of the room.</summary>
		private IReadOnlyList<IPlayer> MembersOf(ulong channel) {
			var info = GetChannel(channel);

			if (info == null || info.Members.Length == 0)
				return Array.Empty<IPlayer>();

			var members = new List<IPlayer>(info.Members.Length);

			foreach (var identifier in info.Members) {
				if (_entities.GetEntity<Player>(identifier) is { } player)
					members.Add(player);
			}

			return members;
		}

		private ChatChannelInfo GetOrCreate(ulong channel) {
			if (_channels.TryGetValue(channel, out var info))
				return info;

			info = new ChatChannelInfo {
				Id      = channel,
				Display = channel == ChatChannel.GENERAL ? "General" : string.Empty,
				Owner   = channel == ChatChannel.GENERAL ? 0u : 0u,
				Access  = ChatAccess.Open,
				IsMember = channel == ChatChannel.GENERAL
			};

			_channels[channel] = info;
			return info;
		}
	}
}
