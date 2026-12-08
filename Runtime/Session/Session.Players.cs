using Cysharp.Threading.Tasks;
using Nox.CCK.Sessions;
using Nox.CCK.Utils;
using Nox.Players;
using Nox.Relay.Core.Players;
using Nox.Relay.Core.Types.Enter;
using Nox.Relay.Core.Types.Join;
using Nox.Relay.Core.Types.Leave;
using Nox.Relay.Core.Types.PlayerUpdate;
using Nox.Relay.Core.Types.Quit;
using Nox.Relay.Core.Types.Traveling;
using Nox.Relay.Runtime.Players;
using UnityEngine.Events;
using Logger = Nox.CCK.Utils.Logger;
using Player = Nox.Relay.Runtime.Players.Player;

namespace Nox.Relay.Runtime {
	/// <summary>Player join/enter/leave/quit handling, authority transfer and visibility.</summary>
	public sealed partial class Session {
		public IPlayer MasterPlayer {
			get => _entities.GetEntity<Player>(_entities.MasterId);
			set => Logger.LogWarning("Setting the master player is not supported in relay sessions.", tag: Tag);
		}

		public IPlayer LocalPlayer {
			get => _entities.GetEntity<Player>(_entities.LocalId);
			set => Logger.LogWarning("Setting the local player is not supported in relay sessions.", tag: Tag);
		}

		public UnityEvent<IPlayer> OnPlayerJoined { get; } = new();
		public UnityEvent<IPlayer> OnPlayerLeft { get; } = new();
		public UnityEvent<IPlayer, IPlayer> OnAuthorityTransferred { get; } = new();

		public UnityEvent<IPlayer, bool> OnPlayerVisibility { get; } = new();

		internal void OnPlayerQuitedHandler(QuitEvent @event) {
			Logger.LogDebug($"OnQuit: {@event}", tag: Tag);
			var player = _entities.LocalPlayer;
			if (player == null) {
				Logger.LogWarning("Local player not found for Quit event", tag: Tag);
				return;
			}

			player.OnQuit();
			OnPlayerLeftOrQuitedHandler(player);
		}

		internal void OnPlayerJoinedHandler(JoinEvent @event) {
			Logger.LogDebug($"OnJoin: {@event} {@event.Player.Flags}", tag: Tag);
			var player = new RemotePlayer(_entities, @event.Player) {
				Platform = @event.Platform.GetPlatformFromName(),
				Engine   = @event.Engine.GetEngineFromName()
			};

			if (player.IsLocal)
				player.Respawn();

			player.OnJoined();
			OnPlayerJoinedOrEnteredHandler(player);
		}

		private void OnPlayerJoinedOrEnteredHandler(Player player) {
			if (player.Reference.Flags.HasFlag(PlayerFlags.RoomMaster))
				_entities.MasterId = player.Id;

			if (player.IsLocal) {
				player.Respawn();

				// Re-announce the private mutes we apply to the players already in the room.
				NotifyMutedRemotes();
			}

			// The session aggregates the private mute relations owned by the remote players.
			if (player is RemotePlayer remote) {
				remote.OnMutesLocalPlayerChanged.RemoveListener(OnRemoteMutesLocalPlayerChanged);
				remote.OnMutesLocalPlayerChanged.AddListener(OnRemoteMutesLocalPlayerChanged);
			}

			Main.CoreAPI.EventAPI.Emit("session_player_joined", this, player);
			OnPlayerJoined.Invoke(player);

			foreach (var module in GetModules())
				module.OnPlayerJoined(player);

			RefreshPlayerCollisions();
		}

		private void OnPlayerLeftOrQuitedHandler(Player player) {
			if (_entities.MasterId == player.Id)
				_entities.MasterId = Runtime.Entities.InvalidEntityId;

			if (player is RemotePlayer remote)
				remote.OnMutesLocalPlayerChanged.RemoveListener(OnRemoteMutesLocalPlayerChanged);

			Main.CoreAPI.EventAPI.Emit("session_player_left", this, player);
			OnPlayerLeft.Invoke(player);

			foreach (var module in GetModules())
				module.OnPlayerLeft(player);

			player.Dispose();

			RefreshPlayerCollisions();
		}

		internal void OnPlayerEnteredHandler(EnterResponse @event)
			=> OnPlayerEnteredHandler(@event, true);

		internal void OnPlayerEnteredHandler(EnterResponse @event, bool travel) {
			Logger.LogDebug($"OnEnter: {@event}", tag: Tag);
			var player = new LocalPlayer(_entities, @event.Player);
			_entities.LocalId = player.Id;

			Room                        = @event.Room;
			Room.Tps                    = @event.Tps;
			_lastKnownTps               = @event.Tps;
			Room.Threshold              = @event.Threshold;
			Room.RenderEntity           = @event.RenderEntity;
			Room.PropertyResendInterval = @event.PropertyResendInterval;

			// The room owns part of the session info (player capacity).
			HookRoomInfo();

			// Initialize room voice routing (idempotent)

			SetupVoiceRouting();

			// The relay owns the chat channels: load the list once the room is entered.
			ResetChannels();
			RefreshChannels().Forget();

			if (travel)
				Room.Traveling(TravelingRequest.Travel()).Forget();

			player.OnEntered();
			OnPlayerJoinedOrEnteredHandler(player);

			if (SessionHelper.IsCurrent(Main.SessionAPI, this))
				OnControllerChanged(Main.ControllerAPI.Current);
		}

		internal void OnPlayerLeftHandler(LeaveEvent @event) {
			Logger.LogDebug($"OnLeave: {@event}", tag: Tag);
			var player = _entities.GetEntity<RemotePlayer>(@event.PlayerId);
			if (player == null) {
				Logger.LogWarning($"Player with ID {@event.PlayerId} not found for Leave event");
				return;
			}

			player.OnLeft();
			OnPlayerLeftOrQuitedHandler(player);
		}

		public void OnAuthorityTransferredHandler(Player @new, Player old) {
			Logger.LogDebug($"OnAuthorityTransferred: {old} -> {@new}", tag: Tag);

			Main.CoreAPI.EventAPI.Emit("session_authority_transferred", this, @new, old);
			OnAuthorityTransferred.Invoke(@new, old);

			foreach (var module in GetModules())
				module.OnAuthorityTransferred(@new, old);

			RefreshMasterOwnership(@new, old);
		}

		/// <summary>
		/// A player's data changed on the relay. The flags carry the authority: when the master leaves, the
		/// relay hands it over to another player and only this update tells the clients who it is.
		/// </summary>
		private void OnPlayerUpdatedHandler(PlayerUpdateResponse response) {
			if (response == null || !response.Flags.HasFlag(PlayerUpdateFlags.Flags))
				return;

			var player = _entities.GetEntity<Player>(response.PlayerId);
			if (player?.Reference == null)
				return;

			player.Reference.Flags = (PlayerFlags)response.PlayerFlags;

			if (player.Reference.Flags.HasFlag(PlayerFlags.RoomMaster))
				_entities.MasterId = player.Id;
			else if (_entities.MasterId == player.Id)
				_entities.MasterId = Runtime.Entities.InvalidEntityId;
		}

		public void OnPlayerVisibilityChangedHandler(IPlayer player, bool isVisible) {
			Logger.LogDebug($"OnPlayerVisibilityChanged: {player} is now {(isVisible ? "visible" : "invisible")}", tag: Tag);

			Main.CoreAPI.EventAPI.Emit("session_player_visibility_changed", this, player, isVisible);
			OnPlayerVisibility.Invoke(player, isVisible);

			foreach (var module in GetModules())
				module.OnPlayerVisibilityChanged(player, isVisible);

			// The body of a culled player is gone, and a shown one has a fresh physical to read.
			RefreshPlayerCollisions();
		}
	}
}
