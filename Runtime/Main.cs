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

		private bool _isInitialized;

		private static IUserAPI UserAPI
			=> _coreAPI.ModAPI
				.GetMod("users")
				?.GetInstance<IUserAPI>();

		private static ISessionAPI SessionAPI
			=> _coreAPI.ModAPI
				.GetMod("sessions")
				?.GetInstance<ISessionAPI>();

		private EventSubscription[] _events = Array.Empty<EventSubscription>();

		private IUser _lastUser;

		/// <summary>Unix milliseconds of the current presence start (stable: it drives the elapsed timer).</summary>
		private long _presenceStartedAt;

		public void OnInitializeMain(IMainModCoreAPI api) {
			_coreAPI = api;

			DiscordSdk.Initialize(api);
			DiscordSdk.Ready += OnDiscordReady;

			_isInitialized     = true;
			_lastUser          = null;
			_presenceStartedAt = 0;

			_events = new[] {
				api.EventAPI.Subscribe("user_fetch", OnUserUpdateEvent),
				api.EventAPI.Subscribe("session_current_changed", OnChangeUpdateEvent),
				api.EventAPI.Subscribe("session_updated", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_joined", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_left", OnSessionChanged)
			};

			UpdatePresence(_lastUser, CurrentSession());
		}

		/// <summary>Pushes the presence again once the SDK is connected (a disconnected write is dropped).</summary>
		private void OnDiscordReady() {
			if (!_isInitialized)
				return;

			UpdatePresence(_lastUser, CurrentSession());
		}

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
			UpdatePresence(_lastUser, CurrentSession());
		}

		private void OnChangeUpdateEvent(EventData context) {
			if (!context.TryGet<ISession>(0, out var session))
				return;
			if (session == null)
				return;
			if (SessionAPI == null || !SessionAPI.TryGet(SessionAPI.Current, out var current) || !current.GetInstance().Equals(session.GetInstance()))
				return;
			_presenceStartedAt = 0; // new session: restart the elapsed timer
			UpdatePresence(_lastUser, current);
		}

		/// <summary>Only refresh when the change concerns the session we display.</summary>
		private void OnSessionChanged(EventData context) {
			if (context == null || !context.TryGet<ISession>(0, out var session) || session == null)
				return;

			var current = CurrentSession();
			if (current == null || current.Id != session.Id)
				return;

			UpdatePresence(_lastUser, current);
		}

		/// <summary>Second line of the presence: the session title (the party is rendered by Discord).</summary>
		private static string State(ISession session) {
			if (session == null)
				return "In Menu";

			var title = session.GetTitle()?.Trim();
			return string.IsNullOrEmpty(title) ? "In Session" : title;
		}

		private void UpdatePresence(IUser user, ISession session) {
			if (!_isInitialized)
				return;

			var thumbnail = user?.Thumbnail ?? "";
			var display   = user?.Display ?? "";

			// Party: player count and instance capacity, both from the session.
			var players  = PlayerCount(session);
			var capacity = session?.GetCapacity() ?? 0;

			if (_presenceStartedAt == 0)
				_presenceStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

			#if UNITY_EDITOR
			var details = "VR Game Development";
			var state   = Application.isEditor && !Application.isPlaying ? "In Editor" : State(session);
			#else
			var details = "Playing Nox";
			var state   = State(session);
			#endif

			var largeImage = IsImageUrl(thumbnail) ? thumbnail : "";
			var largeText  = largeImage.Length > 0 && !string.IsNullOrEmpty(display) ? display : "";

			DiscordSdk.SetPresence(
				details: details,
				state: state,
				largeImage: largeImage,
				largeText: largeText,
				smallImage: "",
				smallText: "",
				startTimestampMs: _presenceStartedAt,
				partyId: PartyId(session),
				partySize: players,
				partyMax: capacity
			);
		}

		/// <summary>
		/// Whether the thumbnail can be used as an activity image. Discord only fetches absolute http(s)
		/// URLs, and an unknown asset key makes the whole image blank instead of falling back to the
		/// application icon, so anything else is dropped.
		/// </summary>
		private static bool IsImageUrl(string value)
			=> !string.IsNullOrEmpty(value)
			&& Uri.TryCreate(value, UriKind.Absolute, out var uri)
			&& (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

		public void OnDisposeMain() {
			_isInitialized = false;

			DiscordSdk.Ready -= OnDiscordReady;

			foreach (var sub in _events)
				_coreAPI.EventAPI.Unsubscribe(sub);
			_events = Array.Empty<EventSubscription>();

			DiscordSdk.Shutdown();

			_lastUser          = null;
			_presenceStartedAt = 0;
			_coreAPI           = null;
		}
	}

}
