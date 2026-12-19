using System;
using System.Collections.Generic;
using Nox.Avatars;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Events;
using Nox.Controllers;
using Nox.Audio;
using Nox.CCK.Audio;
using Nox.Sessions;
using Nox.Users;
using Nox.Worlds;
#if !UNITY_WEBGL
using StirlingLabs.MsQuic.Bindings;
#endif
using Nox.Nameplate;
using Nox.Players;
using Nox.CCK.Language;
using Nox.Flux;
using Nox.Relay.Runtime.Commands;
using Nox.Scripting;

namespace Nox.Relay.Runtime {
	public class Main : ISessionRegister {
		public bool TryMakeSession(string name, Dictionary<string, object> options, out ISession session) {
			if (name != "relay" && name != "external:relay") {
				session = null;
				return false;
			}

			session = Helper.Create(Options.From(options));
			return true;
		}

		static internal IMainModCoreAPI CoreAPI;
		static internal ChannelRegister VoiceRegister;
		private EventSubscription[] _events = Array.Empty<EventSubscription>();
		private LanguagePack _lang;
		private TerminalCommands _commands;

		public void OnInitializeMain(IMainModCoreAPI api) {
			CoreAPI = api;

			_lang = api.AssetAPI.GetAsset<LanguagePack>("lang.asset");
			LanguageManager.AddPack(_lang);

			// Preload MsQuic native libraries using LibAPI (mod-aware plugin folders, platform detection, ref-counted loading)
#if !UNITY_WEBGL
			MsQuic.Init(api.LibAPI.Load, api.LibAPI.GetSymbol);
#endif

			// Register voice volume channel (protected from removal until dispose)
			VoiceRegister = new ChannelRegister("voice", new[] { "general" }, api);

			FluxAudio.Attach(api.LibAPI);

			_events = new[] {
				api.EventAPI.Subscribe("controller_changed", OnControllerChanged),
				api.EventAPI.Subscribe("controller_avatar_changed", OnAvatarOfControllerChanged),
			};

			_commands = new TerminalCommands(api);
			SessionAPI.Register(this);
		}

		private static void OnControllerChanged(EventData context) {
			if (!context.TryGet(0, out IController controller))
				return;
			if (!SessionAPI.TryGet(SessionAPI.Current, out var s))
				return;
			if (s is not Session session)
				return;
			session.OnControllerChanged(controller);
		}

		private static void OnAvatarOfControllerChanged(EventData context) {
			// Les émetteurs publient (source, IRuntimeAvatar) — voir AvatarLoaderConnector.
			// L'index 0 est le connecteur (MonoBehaviour), pas un IControllerAvatar : lire
			// l'index 0 faisait toujours échouer ce handler, laissant les propriétés de
			// paramètres avatar liées à un avatar détruit.
			if (!context.TryGet(1, out IRuntimeAvatar avatar))
				return;
			if (!SessionAPI.TryGet(SessionAPI.Current, out var s))
				return;
			if (s is not Session session)
				return;
			session.OnAvatarOfControllerChanged(avatar);
		}

		public void OnDisposeMain() {
			VoiceRegister?.Dispose();
			VoiceRegister = null;

			FluxAudio.Detach();
			_commands?.Dispose();
			_commands = null;
			SessionAPI.Unregister(this);
			foreach (var ev in _events)
				CoreAPI.EventAPI.Unsubscribe(ev);
			_events = Array.Empty<EventSubscription>();
			LanguageManager.RemovePack(_lang);
			_lang = null;
			CoreAPI = null;
		}

		internal static IWorldAPI WorldAPI
			=> CoreAPI.ModAPI
				.GetMod("worlds")
				.GetInstance<IWorldAPI>();


		/// <summary>Scripting API of the optional <c>scripting</c> mod.</summary>
		internal static IScriptingAPI ScriptingAPI
			=> CoreAPI?.ModAPI?
				.GetMod("scripting")
				?.GetInstance<IScriptingAPI>();

		/// <summary>Audio API of the audio mod (channels, deafen state).</summary>
		internal static IAudioAPI AudioAPI
			=> CoreAPI?.ModAPI?
				.GetMod("audio")
				?.GetInstance<IAudioAPI>();

		internal static IAudioProcessorAPI AudioProcessorAPI
			=> CoreAPI?.ModAPI?
				.GetMod("audio")
				?.GetInstance<IAudioProcessorAPI>();

		internal static ISessionAPI SessionAPI
			=> CoreAPI.ModAPI
				.GetMod("sessions")
				.GetInstance<ISessionAPI>();

		internal static IControllerAPI ControllerAPI
			=> CoreAPI.ModAPI
				.GetMod("controllers")
				.GetInstance<IControllerAPI>();

		internal static IUserAPI UserAPI
			=> CoreAPI.ModAPI
				.GetMod("users")
				.GetInstance<IUserAPI>();

		internal static IAvatarAPI AvatarAPI
			=> CoreAPI.ModAPI
				.GetMod("avatar")
				.GetInstance<IAvatarAPI>();

		internal static IMicrophoneAPI MicrophoneAPI
			=> CoreAPI.ModAPI
				.GetMod("audio")
				.GetInstance<IMicrophoneAPI>();

		internal static IPlayerAPI PlayerAPI
			=> CoreAPI.ModAPI
				.GetMod("players")
				.GetInstance<IPlayerAPI>();

		/// <summary>
		/// API of the optional <c>nox.nameplate</c> mod: null when the mod is not loaded,
		/// in which case no plate is created for the remote physicals.
		/// </summary>
		internal static INameplateAPI NameplateAPI
			=> CoreAPI?.ModAPI?
				.GetMod("nameplate")?
				.GetInstance<INameplateAPI>();
	}
}
