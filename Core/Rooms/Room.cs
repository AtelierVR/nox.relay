using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nox.CCK.Utils;
using Nox.Relay.Core.Connectors;
using Nox.Relay.Core.Players;
using Nox.Relay.Core.Types;
using Nox.Relay.Core.Types.Avatars;
using Nox.Relay.Core.Types.Content.Rooms;
using Nox.Relay.Core.Types.Contents.Rooms;
using Nox.Relay.Core.Types.Enter;
using Nox.Relay.Core.Types.Event;
using Nox.Relay.Core.Types.Entities;
using Nox.Relay.Core.Types.PlayerUpdate;
using Nox.Relay.Core.Types.Properties;
using Nox.Relay.Core.Types.Quit;
using Nox.Relay.Core.Types.Rooms;
using Nox.Relay.Core.Types.ServerConfig;
using Nox.Relay.Core.Types.Transform;
using Nox.Relay.Core.Types.Traveling;
using Nox.Relay.Core.Types.Stream;
using UnityEngine.Events;
using Buffer = Nox.CCK.Utils.Buffer;
using Nox.Relay.Core.Types.Chat;

namespace Nox.Relay.Core.Rooms {
	/// <summary>
	/// Represents a relay room with its associated properties.
	/// A room is hosted on a specific relay and can accommodate multiple players.
	/// </summary>
	public class Room {
		/// <summary>
		/// Unique identifier to the node hosting this room.
		/// The address is defined in the <see cref="Nox.Relay.Core.Types.Handshakes.HandshakeResponse"/> structure.
		/// </summary>
		public uint NodeId;

		/// <summary>
		/// Is the unique id of the room assigned internally by the relay server.
		/// This ID is used to reference for requests and responses related to this room.
		/// </summary>
		public byte InternalId;

		/// <summary>
		/// Current number of players connected to this room.
		/// Used to determine if the room is full or has available slots for new players.
		/// </summary>
		public ushort PlayerCount;

		/// <summary>
		/// Maximum number of players that can join this room.
		/// <see cref="RoomFlags.AllowOverload"/> can allow more players than this value.
		/// </summary>
		public ushort MaxPlayerCount;

		/// <summary>
		/// Flags representing various properties and behaviors of the room.
		/// These flags can indicate if the room is private,
		/// allows overload, or has other special conditions.
		/// </summary>
		public RoomFlags Flags;

		/// <summary>
		/// Current ticks per second (TPS) rate of the room.
		/// This value indicates the performance the recurrent update rate of the room.
		/// A lower TPS can indicate a laggy or overloaded room.
		/// </summary>
		public byte Tps = byte.MaxValue;

		/// <summary>
		/// Threshold for updating entity transforms in the room.
		/// This value defines the minimum change in position or rotation
		/// required to trigger a transform update event.
		/// </summary>
		public float Threshold = float.Epsilon;

		/// <summary>
		/// Maximum distance at which entities are rendered in the room.
		/// Entities beyond this distance from the player will not be rendered.
		/// This setting helps optimize performance by limiting the number of entities drawn.
		/// </summary>
		public float RenderEntity = float.MaxValue;

		/// <summary>
		/// Interval in seconds at which the client must re-send unchanged LocalEmit properties.
		/// 0 = feature disabled.
		/// </summary>
		public byte PropertyResendInterval = 5;

		/// <summary>
		/// The relay connection associated with this room.
		/// This connection is used to send and receive data related to this room.
		/// </summary>
		public Relay Connection;

		/// <summary>
		/// Set of players currently connected to this room.
		/// This set is updated when players join or leave the room.
		/// </summary>
		public readonly HashSet<Player> Players = new();

		/// <summary>
		/// Event invoked when a traveling event is received in the room.
		/// </summary>
		public UnityEvent<TravelingEvent> OnTraveling { get; } = new();

		/// <summary>
		/// Event invoked when a player joins the room.
		/// </summary>
		public UnityEvent<Types.Join.JoinEvent> OnJoined { get; } = new();

		/// <summary>
		/// Event invoked when a player leaves the room.
		/// </summary>
		public UnityEvent<Types.Leave.LeaveEvent> OnLeft { get; } = new();

		/// <summary>
		/// Event invoked when the local player quites the room.
		/// </summary>
		public UnityEvent<QuitEvent> OnQuited { get; } = new();

		/// <summary>
		/// Event invoked when the local player enters the room.
		/// </summary>
		public UnityEvent<EnterResponse> OnEntered { get; } = new();

		/// <summary>
		/// Event invoked when a transform event is received in the room.
		/// </summary>
		public UnityEvent<TransformEvent> OnTransform { get; } = new();

		/// <summary>
		/// Event invoked when a custom event is received in the room.
		/// </summary>
		public UnityEvent<EventEvent> OnEvent { get; } = new();

		/// <summary>
		/// Event invoked when another player posts or changes a chat message in the room.
		/// </summary>
		public UnityEvent<ChatEvent> OnChat { get; } = new();

		/// <summary>
		/// Event invoked when a chat channel of the room changed (list, members, invitation, ...).
		/// </summary>
		public UnityEvent<ChatChannelEvent> OnChatChannel { get; } = new();

		/// <summary>
		/// Event invoked when a properties event is received in the room.
		/// </summary>
		public UnityEvent<PropertiesEvent> OnProperties { get; } = new();

		/// <summary>
		/// Event invoked when an avatar changed event is received in the room.
		/// </summary>
		public UnityEvent<AvatarChangedEvent> OnAvatarChanged { get; } = new();

		/// <summary>
		/// Event invoked when a player's display name or flags change in the room.
		/// Also fired for direct responses to <see cref="PlayerUpdate"/>.
		/// </summary>
		public UnityEvent<PlayerUpdateResponse> OnPlayerUpdated { get; } = new();

		/// <summary>
		/// Event invoked when the instance configuration changes, or as a direct response
		/// to <see cref="ServerConfig"/>.
		/// </summary>
		public UnityEvent<ServerConfigResponse> OnServerConfig { get; } = new();

		/// <summary>
		/// Event invoked when stream data is received from a remote player.
		/// Both <see cref="StreamSubType.Sample"/> and <see cref="StreamSubType.Control"/>
		/// arrive through this event — check <c>voiceEvent.SubType</c> to distinguish.
		/// </summary>
		public UnityEvent<StreamEvent> OnStream { get; } = new();

		/// <summary>
		/// Event invoked when a networked entity is created, updated, removed or moved in the room.
		/// </summary>
		public UnityEvent<EntityEvent> OnEntity { get; } = new();

		/// <summary>
		/// Handles the reception of data for this relay room.
		/// Is called by <see cref="Relay.HandleInstance"/>, when data is received for this room.
		/// </summary>
		/// <param name="state"></param>
		/// <param name="type"></param>
		/// <param name="buffer"></param>
		internal void OnReceived(ushort state, PacketType type, Buffer buffer) {
			buffer.Start();

			// ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
			switch (type) {
				case PacketType.Quit:
					HandleQuit(state, buffer);
					break;
				case PacketType.Enter:
					HandleEnter(state, buffer);
					break;
				case PacketType.Join:
					HandleJoin(state, buffer);
					break;
				case PacketType.Leave:
					HandleLeave(state, buffer);
					break;
				case PacketType.Transform:
					HandleTransform(state, buffer);
					break;
				case PacketType.Event:
					HandleEvent(state, buffer);
					break;
				case PacketType.Chat:
					HandleChat(state, buffer);
					break;
				case PacketType.Properties:
					HandleProperties(state, buffer);
					break;
				case PacketType.AvatarChanged:
					HandleAvatarChanged(state, buffer);
					break;
				case PacketType.PlayerUpdate:
					HandlePlayerUpdate(state, buffer);
					break;
				case PacketType.ServerConfig:
					HandleServerConfig(state, buffer);
					break;
				case PacketType.Stream:
					HandleStream(state, buffer);
					break;
				case PacketType.Entities:
					HandleEntity(state, buffer);
					break;
				case PacketType.Custom:
				case PacketType.Traveling:
				case PacketType.Teleport:
					break;
				default:
					Logger.LogWarning($"[] Unhandled room response type: {type} (state: {state}) {buffer}", tag: Tag);
					break;
			}
		}

		private string Tag
			=> $"Room:{InternalId}";

		private void HandleAvatarChanged(ushort state, Buffer buffer) {
			var avatarChanged = new AvatarChangedEvent { State = state, Connection = Connection, Room = this };
			if (!avatarChanged.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse AvatarChangedEvent", tag: Tag);
				return;
			}

			OnAvatarChanged.Invoke(avatarChanged);
		}

		private void HandleEvent(ushort state, Buffer buffer) {
			var evt = new Types.Event.EventEvent { State = state, Connection = Connection, Room = this };
			if (!evt.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse EventEvent", tag: Tag);
				return;
			}

			OnEvent.Invoke(evt);
		}

		private void HandleChat(ushort state, Buffer buffer) {
			// One packet carries both families: the operation byte tells a message from a channel.
			buffer.Start();
			var operation = buffer.ReadByte();

			if (operation >= (byte)ChatChannelOp.List) {
				HandleChatChannel(state, buffer);
				return;
			}

			var chat = new ChatEvent { State = state, Connection = Connection, Room = this };
			if (!chat.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse ChatEvent", tag: Tag);
				return;
			}

			OnChat.Invoke(chat);
		}

		private void HandleChatChannel(ushort state, Buffer buffer) {
			var channel = new ChatChannelEvent { State = state, Connection = Connection, Room = this };
			if (!channel.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse ChatChannelEvent", tag: Tag);
				return;
			}

			OnChatChannel.Invoke(channel);
		}

		private void HandleProperties(ushort state, Buffer buffer) {
			var properties = new PropertiesEvent { State = state, Connection = Connection, Room = this };
			if (!properties.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse PropertiesEvent", tag: Tag);
				return;
			}

			OnProperties.Invoke(properties);
		}

		private void HandleTransform(ushort state, Buffer buffer) {
			var transform = new TransformEvent { State = state, Connection = Connection, Room = this };
			if (!transform.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse TransformEvent", tag: Tag);
				return;
			}

			OnTransform.Invoke(transform);
		}


		private void HandleQuit(ushort state, Buffer buffer) {
			var quit = new QuitEvent { State = state, Connection = Connection, Room = this };
			if (!quit.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse QuitEvent", tag: Tag);
				return;
			}

			OnQuited.Invoke(quit);
			Players.Clear();
			Connection.Rooms.Remove(this);
		}

	private void HandleEnter(ushort state, Buffer buffer) {
		var enter = new EnterResponse { State = state, Connection = Connection, Room = this };
		if (!enter.FromBuffer(buffer)) {
			Logger.LogWarning("Failed to parse EnterResponse", tag: Tag);
			return;
		}

		if (enter.IsError)
			return;

		// Update room properties with server values
		Tps = enter.Tps;
		Threshold = enter.Threshold;
		RenderEntity = enter.RenderEntity;

		OnEntered.Invoke(enter);

		Players.Add(enter.Player);
		Connection.Rooms.Add(this);
	}

		private void HandleJoin(ushort state, Buffer buffer) {
			var join = new Types.Join.JoinEvent { State = state, Connection = Connection, Room = this };
			if (!join.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse JoinEvent", tag: Tag);
				return;
			}

			OnJoined.Invoke(join);
			Players.Add(join.Player);
		}

		private void HandleLeave(ushort state, Buffer buffer) {
			var leave = new Types.Leave.LeaveEvent { State = state, Connection = Connection, Room = this };
			if (!leave.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse LeaveEvent", tag: Tag);
				return;
			}

			OnLeft.Invoke(leave);
			Players.RemoveWhere(p => p.Id == leave.PlayerId);
		}

		private void HandlePlayerUpdate(ushort state, Buffer buffer) {
			var response = new PlayerUpdateResponse { State = state, Connection = Connection, Room = this };
			if (!response.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse PlayerUpdateResponse", tag: Tag);
				return;
			}

			OnPlayerUpdated.Invoke(response);
		}

		private void HandleServerConfig(ushort state, Buffer buffer) {
			var response = new ServerConfigResponse { State = state, Connection = Connection, Room = this };
			if (!response.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse ServerConfigResponse", tag: Tag);
				return;
			}

			// Keep local room state in sync with server-side changes
			if (response.Flags.HasFlag(ServerConfigFlags.TPS))
				Tps = response.Tps;
			if (response.Flags.HasFlag(ServerConfigFlags.Capacity))
				MaxPlayerCount = response.Capacity;
			if (response.Flags.HasFlag(ServerConfigFlags.Flags))
				Flags = response.InstanceFlags;

			OnServerConfig.Invoke(response);
		}

		private void HandleStream(ushort state, Buffer buffer) {
			var streamEvent = new StreamEvent { State = state, Connection = Connection, Room = this };
			if (!streamEvent.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse StreamEvent", tag: Tag);
				return;
			}

			OnStream.Invoke(streamEvent);
		}

		private void HandleEntity(ushort state, Buffer buffer) {
			var entityEvent = new EntityEvent { State = state, Connection = Connection, Room = this };
			if (!entityEvent.FromBuffer(buffer)) {
				Logger.LogWarning("Failed to parse EntityEvent", tag: Tag);
				return;
			}

			OnEntity.Invoke(entityEvent);
		}

		/// <summary>
		/// Sends an enter request to join this room.
		/// On success, the local player is added to the room's player set.
		/// Note: The actual addition is handled by HandleEnter() when the response is received.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<EnterResponse> Enter(EnterRequest request, CancellationToken token = default) {
			var enter = await Request<EnterResponse>(
				request,
				PacketType.Enter,
				PacketType.Enter,
				Connection.NextState(),
				token: token
			);

			enter ??= EnterResponse.Unknown(this, "Unknown enter request");

			// Note: Players.Add() and Connection.Rooms.Add() are handled by HandleEnter()
			// when the Enter response is received via OnReceived()

			return enter;
		}

		/// <summary>
		/// Sends a quit request to leave this room.
		/// On success, the local player is removed from the room's player set.
		/// Note: The actual cleanup is handled by HandleQuit() when the response is received.
		/// </summary>
		/// <param name="type"></param>
		/// <param name="reason"></param>
		/// <returns></returns>
		public async UniTask<QuitEvent> Quit(QuitType type = QuitType.Normal, string reason = null) {
			var quit = await Request<QuitEvent>(
				new QuitRequest {
					Type = type,
					Reason = reason
				},
				PacketType.Quit,
				PacketType.Quit,
				Connection.NextState()
			);

			quit ??= QuitEvent.Unknown(this, "Unknown quit request");

			// Note: Players.Clear() and Connection.Rooms.Remove() are handled by HandleQuit()
			// when the Quit response is received via OnReceived()

			return quit;
		}

		/// <summary>
		/// Sends a properties request to set or clear properties for an entity in this room.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<bool> Properties(PropertiesRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Properties,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Sends a transform request to update the transform of an object/entity in this room.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<bool> Transform(TransformRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Transform,
				Connection.NextState(),
				SendType.Datagram // Transforms are latency-sensitive and can be sent as unreliable datagrams
			)).Success;

		/// <summary>
		/// Sends an event request a event in this room.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<bool> Event(EventRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Event,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Posts a chat message in this room: the relay broadcasts it to the other players and does not
		/// echo it back, so the caller shows its own message.
		/// </summary>
		/// <param name="request">Message to post.</param>
		/// <returns><c>true</c> when the relay accepted the request.</returns>
		public async UniTask<bool> Chat(ChatRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Chat,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Sends a chat channel operation (list, create, join, leave, delete, invite, request, approve
		/// or info). Answers and state changes come back on <see cref="OnChatChannel"/>.
		/// </summary>
		/// <param name="request">Operation to run.</param>
		/// <returns><c>true</c> when the relay accepted the request.</returns>
		public async UniTask<bool> ChatChannel(ChatChannelRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Chat,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Sends a player-update request to the server.
		/// Use <see cref="PlayerUpdateRequest.Flags"/> = <see cref="PlayerUpdateFlags.None"/> to request
		/// a read-back of the current state without making changes.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<PlayerUpdateResponse> PlayerUpdate(PlayerUpdateRequest request)
			=> await Request<PlayerUpdateResponse>(
				request,
				PacketType.PlayerUpdate,
				PacketType.PlayerUpdate,
				Connection.NextState()
			);

		/// <summary>
		/// Reads or modifies the instance configuration.
		/// Requires <c>INSTANCE_OWNER</c> or <c>MASTER_MODERATOR</c> player flags.
		/// Set <see cref="ServerConfigRequest.Flags"/> = <see cref="ServerConfigFlags.None"/> to echo
		/// the current configuration back without making any changes.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<ServerConfigResponse> ServerConfig(ServerConfigRequest request)
			=> await Request<ServerConfigResponse>(
				request,
				PacketType.ServerConfig,
				PacketType.ServerConfig,
				Connection.NextState()
			);

		/// <summary>
		/// Sends a voice audio packet as a QUIC datagram.
		/// The server broadcasts the sample to all other players in the instance.
		/// </summary>
		/// <param name="request">Voice request carrying the raw PCM sample.</param>
		/// <returns><c>true</c> if the datagram was queued successfully.</returns>
		public async UniTask<bool> Stream(StreamRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Stream,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Sends a stream sample without creating a task: one <see cref="UniTask"/> per audio packet would
		/// queue a pending send for every frame the microphone produces. False when the transport has no
		/// synchronous datagram channel, which a voice stream simply drops.
		/// </summary>
		public bool TryStream(StreamRequest request)
			=> request != null
				&& Connection.TryEmit(
					request.ToBuffer(),
					PacketType.Stream,
					Connection.NextState()
				);

		/// <summary>
		/// Sends an entity operation (create / update / remove) to the room.
		/// </summary>
		/// <param name="request"></param>
		/// <returns></returns>
		public async UniTask<bool> Entity(EntityRequest request)
			=> (await Emit(
				request.ToBuffer(),
				PacketType.Entities,
				Connection.NextState()
			)).Success;

		/// <summary>
		/// Emits a buffer to this room with the specified request type and state.
		/// </summary>
		/// <param name="request"></param>
		/// <param name="type"></param>
		/// <param name="state"></param>
		/// <param name="send"></param>
		/// <returns></returns>
		public async UniTask<Relay.EmitResult> Emit(Buffer request, PacketType type, ushort state = Relay.BROADCAST, SendType send = SendType.Auto) {
			var buffer = new Buffer();
			buffer.Write(InternalId);
			buffer.Write(request);
			return await Connection.Emit(buffer, type, state, send);
		}

		/// <summary>
		/// Sends a request to this room and awaits a response of the specified type.
		/// </summary>
		/// <param name="request"></param>
		/// <param name="out"></param>
		/// <param name="in"></param>
		/// <param name="state"></param>
		/// <param name="timeout"></param>
		/// <typeparam name="T"></typeparam>
		/// <returns></returns>
		public async UniTask<T> Request<T>(
			RoomRequest request,
			PacketType @out,
			PacketType @in,
			ushort state = Relay.BROADCAST,
			SendType send = SendType.Auto,
			ushort timeout = Relay.DEFAULT_TIMEOUT,
			CancellationToken token = default)
			where T : RoomResponse, new() {
			request.Room = this;
			return await Connection.Request<T>(
				request,
				@out,
				@in,
				state,
				send,
				timeout,
				Emit,
				Validate,
				token
			);
		}

		private bool Validate<T>(Relay.ValidateInput<T> input) where T : RoomResponse, new() {
			input.payload.Start();
			var instanceId = input.payload.ReadByte();
			if (instanceId != InternalId)
				return false;
			input.response.Room = this;
			return input.response.FromBuffer(input.payload.Clone(1));
		}

		public override string ToString()
			=> $"{GetType().Name}[Iid={InternalId}, NodeId={NodeId}, Players={PlayerCount}/{MaxPlayerCount}, Flags={Flags}]";

		public async UniTask<TravelingEvent> Traveling(TravelingRequest request, CancellationToken token = default)
			=> (await Request<TravelingEvent>(
					request,
					PacketType.Traveling,
					PacketType.Traveling,
					Connection.NextState(),
					token: token
				))
				?? TravelingEvent.Unknown(this, "Unknown traveling request");

		public async UniTask<AvatarChangedEvent> ChangeAvatar(AvatarChangedRequest request)
			=> (await Request<AvatarChangedEvent>(
					request,
					PacketType.AvatarChanged,
					PacketType.AvatarChanged,
					Connection.NextState()
				))
				?? AvatarChangedEvent.Unknown(this, "Unknown avatar change request");
	}
}
