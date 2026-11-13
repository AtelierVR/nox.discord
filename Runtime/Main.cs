using System;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Events;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Sessions;
using Nox.CCK.Utils;
using Nox.Players;
using Nox.Sessions;
using Nox.Users;
using UnityEngine;

namespace Nox.Discord {

	public class Main : IMainModInitializer {
		private static IMainModCoreAPI _coreAPI;

		private const string ApplicationId = "1353926096487190618";
		private bool _isInitialized;
		private bool _isReady;

		private static IUserAPI UserAPI
			=> _coreAPI.ModAPI
				.GetMod("users")
				?.GetInstance<IUserAPI>();

		private static ISessionAPI SessionAPI
			=> _coreAPI.ModAPI
				.GetMod("sessions")
				?.GetInstance<ISessionAPI>();

		private EventSubscription[] _events = Array.Empty<EventSubscription>();

		public void OnInitializeMain(IMainModCoreAPI api) {
			_coreAPI = api;

			if (DiscordRpc.IsInitialized)
				DiscordRpc.Dispose();

			DiscordRpc.InitializeLib(api.LibAPI);
			InitializeRpc();			// Don't retry before the library had time to connect.
			_nextRpcAttempt = Time.unscaledTime + RPC_RETRY_INTERVAL;
			_coreAPI.LoggerAPI.Log("Discord RPC initialized.");
			_isInitialized = true;
			_lastUser      = null;
			_presenceStartedAt = 0;

			_events = new[] {
				api.EventAPI.Subscribe("user_fetch", OnUserUpdateEvent),
				api.EventAPI.Subscribe("session_current_changed", OnChangeUpdateEvent),
				api.EventAPI.Subscribe("session_updated", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_joined", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_left", OnSessionChanged)
			};
		}

		private IUser _lastUser;

		private void InitializeRpc() {
			var handlers = new DiscordRpc.EventHandlers {
				disconnectedCallback = OnDisconnected,
				errorCallback        = OnError,
				joinCallback         = OnJoin,
				readyCallback        = OnReady,
				spectateCallback     = OnSpectate,
				requestCallback      = OnRequest
			};

			DiscordRpc.Initialize(ApplicationId, ref handlers, true, null);
		}

		/// <summary>Unix seconds of the current presence start (stable: it drives the elapsed timer).</summary>
		private long _presenceStartedAt;

		/// <summary>Set by a Discord callback; the presence is then pushed from <see cref="OnUpdateMain"/>.</summary>
		private bool _presencePending;

		/// <summary>Unscaled time of the next RPC reconnect attempt.</summary>
		private float _nextRpcAttempt;

		/// <summary>Whether the connection failure was already reported at log level.</summary>
		private bool _rpcRetryLogged;

		/// <summary>Last-resort reconnect delay: the library already reconnects on its own.</summary>
		private const float RPC_RETRY_INTERVAL = 60f;

		/// <summary>The session currently selected, or <c>null</c> when there is none.</summary>
		private static ISession CurrentSession()
			=> SessionAPI != null && SessionAPI.TryGet(SessionAPI.Current, out var session) ? session : null;

		/// <summary>
		/// Players present in the session (never 0: a joined session holds at least the local player).
		/// </summary>
		private static int PlayerCount(ISession session) {
			if (session == null)
				return 0;

			var count = 0;
			try {
				count = session.Entities?.GetCount<IPlayer>() ?? 0;
			} catch {
				// The entity manager may not be ready yet: fall back to the local player below.
			}

			return count > 0 ? count : 1;
		}

		/// <summary>Identifier of the party: the instance the session runs on.</summary>
		private static string PartyId(ISession session) {
			var identifier = session?.GetInstance() ?? Identifier.Invalid;
			return identifier.IsValid() ? identifier.ToString() : null;
		}

		private void OnUserUpdateEvent(EventData context) {
			if (!context.TryGet<IUser>(0, out var user))
				return;
			if (UserAPI?.Current?.Id != user.Id)
				return;
			_lastUser = user;
			UpdateDetails(_lastUser, CurrentSession());
		}

		private void OnChangeUpdateEvent(EventData context) {
			if (!context.TryGet<ISession>(0, out var session))
				return;
			if (session == null)
				return;
			if (SessionAPI == null || !SessionAPI.TryGet(SessionAPI.Current, out var current) || !current.GetInstance().Equals(session.GetInstance()))
				return;
			_presenceStartedAt = 0; // new session: restart the elapsed timer
			UpdateDetails(_lastUser, current);
		}

		/// <summary>Only refresh when the change concerns the session we display.</summary>
		private void OnSessionChanged(EventData context) {
			if (context == null || !context.TryGet<ISession>(0, out var session) || session == null)
				return;

			var current = CurrentSession();
			if (current == null || current.Id != session.Id)
				return;

			UpdateDetails(_lastUser, current);
		}

		public void OnUpdateMain() {
			if (!_isInitialized || !DiscordRpc.IsInitialized)
				return;

			DiscordRpc.RunCallbacks();

			// No presence is published before the library reports `ready`.
			if (!DiscordRpc.IsReady) {
				RetryRpcConnection();
				return;
			}

			// Pushed on demand by a callback, once RunCallbacks has returned.
			if (!_presencePending)
				return;

			_presencePending = false;
			UpdateDetails(_lastUser, CurrentSession());
		}

		/// <summary>Restarts the connection (library stays loaded) after a long silence.</summary>
		private void RetryRpcConnection() {
			if (Time.unscaledTime < _nextRpcAttempt)
				return;

			_nextRpcAttempt = Time.unscaledTime + RPC_RETRY_INTERVAL;

			try {
				DiscordRpc.Shutdown();
				InitializeRpc();

				if (_rpcRetryLogged)
					_coreAPI.LoggerAPI.LogDebug("Discord RPC is still not connected: connection restarted.");
				else {
					_rpcRetryLogged = true;
					_coreAPI.LoggerAPI.Log("Discord RPC is not connected (is the Discord client running?): connection restarted.");
				}
			} catch (Exception e) {
				_coreAPI?.LoggerAPI?.LogError($"Could not restart the Discord RPC connection: {e.Message}");
			}
		}

		private string ToDisplay(ref DiscordRpc.DiscordUser user)
			=> $"{user.username}{(user.discriminator == "0" ? "" : $"#{user.discriminator}")}";

		private void OnRequest(ref DiscordRpc.DiscordUser user) {
			_coreAPI.LoggerAPI.LogDebug($"Friend request from {ToDisplay(ref user)} ({user.userId})");
		}

		private void OnSpectate(string secret) {
			_coreAPI.LoggerAPI.LogDebug($"Spectate request from {secret}");
		}

		private void OnReady(ref DiscordRpc.DiscordUser user) {
			if (!_isInitialized || !DiscordRpc.IsInitialized)
				return;

			_coreAPI.LoggerAPI.LogDebug($"Connected to Discord as {ToDisplay(ref user)} ({user.userId})");
			_isReady = true;
			_rpcRetryLogged = false; // a later disconnection is worth reporting again

			// Runs inside Discord_RunCallbacks: the presence must be pushed from OnUpdateMain.
			_presencePending = true;
		}

		private void OnJoin(string secret) {
			_coreAPI.LoggerAPI.LogDebug($"Join request from {secret}");
		}

		private void OnError(int code, string message) {
			_coreAPI.LoggerAPI.LogError($"Discord RPC Error {code}: {message}");
		}

		private void OnDisconnected(int code, string message) {
			_coreAPI.LoggerAPI.LogWarning($"Disconnected from Discord RPC {code}: {message}");
			_isReady = false;
		}

		/// <summary>Second line of the presence: the session title (the party is rendered by Discord).</summary>
		private static string State(ISession session) {
			if (session == null)
				return "In Menu";

			var title = session.GetTitle()?.Trim();
			return string.IsNullOrEmpty(title) ? "In Session" : title;
		}

		private void UpdateDetails(IUser user, ISession session) {
			if (!_isReady || !_isInitialized || !DiscordRpc.IsInitialized)
				return;


			var thumbnail = user?.Thumbnail ?? "";
			var display   = user?.Display ?? "";

			// Party: player count and instance capacity, both from the session.
			var players  = PlayerCount(session);
			var capacity = session?.GetCapacity() ?? 0;

			if (_presenceStartedAt == 0)
				_presenceStartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

			var presence = new DiscordRpc.RichPresence {
				#if UNITY_EDITOR
				details = "VR Game Development",
				state   = Application.isEditor && !Application.isPlaying ? "In Editor" : State(session),
				#else
				details = "Playing Nox",
				state = State(session),
				#endif
				largeImageKey = string.IsNullOrEmpty(thumbnail)
					? "default"
					: thumbnail,
				largeImageText = string.IsNullOrEmpty(display)
					? "Not logged"
					: display,
				smallImageKey = string.IsNullOrEmpty(thumbnail)
					? ""
					: "default",
				startTimestamp = _presenceStartedAt,
				partyId        = PartyId(session),
				instance       = session != null,
				partyMax       = capacity,
				partySize      = players
			};

			// Don't rewrite an identical presence (each write can desync the IPC pipe).
			if (_lastPresence != null && SamePresence(presence, _lastPresence))
				return;

			_lastPresence = presence;
			DiscordRpc.UpdatePresence(presence);
		}

		/// <summary>The last presence pushed, to skip identical writes.</summary>
		private DiscordRpc.RichPresence _lastPresence;

		/// <summary>Field-by-field comparison (start timestamp included: a new session must be pushed).</summary>
		private static bool SamePresence(DiscordRpc.RichPresence a, DiscordRpc.RichPresence b)
			=> a.details        == b.details
			&& a.state          == b.state
			&& a.startTimestamp == b.startTimestamp
			&& a.largeImageKey  == b.largeImageKey
			&& a.largeImageText == b.largeImageText
			&& a.smallImageKey  == b.smallImageKey
			&& a.smallImageText == b.smallImageText
			&& a.partyId        == b.partyId
			&& a.partySize      == b.partySize
			&& a.partyMax       == b.partyMax
			&& a.instance       == b.instance;

		public void OnDisposeMain() {
			_isReady       = false;
			_isInitialized = false;
			_lastPresence  = null;

			foreach (var sub in _events)
				_coreAPI.EventAPI.Unsubscribe(sub);
			_events = Array.Empty<EventSubscription>();

			DiscordRpc.Dispose();

			_lastUser     = null;
			_presenceStartedAt = 0;
			_coreAPI      = null;
		}
	}

}
