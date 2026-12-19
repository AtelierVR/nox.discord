using System;
using Cysharp.Threading.Tasks;
#if DISCORD_SOCIAL_SDK_EXISTS
using Discord.Sdk;
#endif
using Nox.CCK.Language;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Events;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Network;
using Nox.CCK.Sessions;
using Nox.CCK.Utils;
using Nox.CCK.Worlds;
using Nox.Instances;
using Nox.Players;
using Nox.Sessions;
using Nox.Users;
using Nox.Worlds;
using UnityEngine;

namespace Nox.Discord {

	public class Main : IMainModInitializer {
		private static IMainModCoreAPI _coreAPI;

		private bool _isInitialized;

		private LanguagePack _language;

		private static IUserAPI UserAPI
			=> _coreAPI.ModAPI
				.GetMod("users")
				?.GetInstance<IUserAPI>();

		private static ISessionAPI SessionAPI
			=> _coreAPI.ModAPI
				.GetMod("sessions")
				?.GetInstance<ISessionAPI>();

		private static IInstanceAPI InstanceAPI
			=> _coreAPI?.ModAPI
				?.GetMod("instances")
				?.GetInstance<IInstanceAPI>();

		private static IWorldAPI WorldAPI
			=> _coreAPI?.ModAPI
				?.GetMod("worlds")
				?.GetInstance<IWorldAPI>();

		private EventSubscription[] _events = Array.Empty<EventSubscription>();

		private const string PASSWORD_KEY = "password";
		private const string BUTTONS_KEY  = "discord.presence.buttons";
		private const string GITHUB_URL   = "https://github.com/AtelierVR";
		private const string SMALL_IMAGE  = "default";

		private static readonly PresenceButton[] DefaultButtons = {
			new() { Label = "Open Nox", Url = "https://nox.hactazia.fr/" }
		};

		private static readonly PresenceButton[] EditorButtons = {
			new() { Label = "Open", Url = GITHUB_URL }
		};

		private IUser _lastUser;

		/// <summary>Unix milliseconds of the current presence start (stable: it drives the elapsed timer).</summary>
		private long _presenceStartedAt;

		private Categories _category         = Categories.None;
		private Identifier _categoryInstance = Identifier.Invalid;
		private Identifier _categoryWorld    = Identifier.Invalid;
		private bool       _privateTag;

		public void OnInitializeMain(IMainModCoreAPI api) {
			_coreAPI = api;

			DiscordSdk.Initialize(api);
			DiscordSdk.Ready.AddListener(OnDiscordReady);

			_language = api.AssetAPI.GetAsset<LanguagePack>("lang.asset");
			LanguageManager.AddPack(_language);

			#if UNITY_EDITOR
			EditorWork.Changed.AddListener(OnEditorWorkChanged);
			EditorWork.Start();
			#endif

			_isInitialized     = true;
			_lastUser          = null;
			_presenceStartedAt = 0;
			_category          = Categories.None;
			_categoryInstance  = Identifier.Invalid;
			_categoryWorld     = Identifier.Invalid;
			_privateTag        = false;

			_events = new[] {
				api.EventAPI.Subscribe("user_fetch", OnUserUpdateEvent),
				api.EventAPI.Subscribe("session_current_changed", OnChangeUpdateEvent),
				api.EventAPI.Subscribe("session_updated", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_joined", OnSessionChanged),
				api.EventAPI.Subscribe("session_player_left", OnSessionChanged)
			};

			UpdatePresence(_lastUser, CurrentSession());
		}

		public void OnUpdateMain()
			=> DiscordSdk.Tick();

		/// <summary>Pushes the presence again once the SDK is connected (a disconnected write is dropped).</summary>
		private void OnDiscordReady() {
			if (!_isInitialized)
				return;

			UpdatePresence(_lastUser, CurrentSession());
		}

		#if UNITY_EDITOR
		private void OnEditorWorkChanged()
			=> UpdatePresence(_lastUser, CurrentSession());
		#endif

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
		private string State(ISession session) {
			if (session == null)
				return "In Menu";

			var title = session.GetTitle()?.Trim();
			var state = string.IsNullOrEmpty(title) ? "In Session" : title;
			return IsPrivate(session) ? state + " · private" : state;
		}

		private bool IsPrivate(ISession session)
			=> _privateTag || HasPassword(session);

		private static bool HasPassword(ISession session)
			=> session != null
			&& session.TryGetProperty<string>(Serializer.Hash(PASSWORD_KEY), out var password)
			&& !string.IsNullOrEmpty(password);

		private static bool HasPrivateTag(string[] tags) {
			if (tags == null)
				return false;

			foreach (var tag in tags) {
				if (string.IsNullOrWhiteSpace(tag))
					continue;

				var value = tag.Trim().ToLowerInvariant();
				if (value == "private" || value == "prive" || value == "privé" || value == PASSWORD_KEY)
					return true;
			}

			return false;
		}

		private static PresenceButton[] Buttons()
			=> Application.isEditor && !Application.isPlaying
			? EditorButtons
			: Config.Load().Get(BUTTONS_KEY, DefaultButtons);

		private void EnsureCategory(ISession session) {
			var instance = session?.GetInstance() ?? Identifier.Invalid;
			var world    = session?.GetWorld() ?? Identifier.Invalid;

			if (instance.Equals(_categoryInstance) && world.Equals(_categoryWorld))
				return;

			_categoryInstance = instance;
			_categoryWorld    = world;
			_category         = Categories.None;
			_privateTag       = false;

			ResolveCategoryAsync(instance, world).Forget();
		}

		private async UniTaskVoid ResolveCategoryAsync(Identifier instance, Identifier world) {
			var category   = Categories.None;
			var privateTag = false;

			try {
				var instanceAPI = InstanceAPI;
				if (instance.IsValid() && instanceAPI != null) {
					var data   = await instanceAPI.Fetch(instance);
					category   = Categories.From(data?.Tags);
					privateTag = HasPrivateTag(data?.Tags);
				}

				if (category == Categories.None) {
					var worldAPI = WorldAPI;
					if (world.IsValid() && worldAPI != null) {
						var data = await worldAPI.Fetch(world);
						category = Categories.From(data?.Tags);
					}
				}
			} catch (Exception e) {
				Warn($"Could not resolve the presence category of {instance}: {e.Message}");
			}

			if (!_isInitialized || _coreAPI == null)
				return;

			var current = CurrentSession();
			if (current == null || !current.GetInstance().Equals(instance))
				return;

			_category   = category;
			_privateTag = privateTag;
			UpdatePresence(_lastUser, current);
		}

		private static void Warn(string message)
			=> _coreAPI?.LoggerAPI?.LogWarning(message);

#if DISCORD_SOCIAL_SDK_EXISTS
		private static ActivityTypes ActivityOf(Categories category) {
			if (category == Categories.Cinema)
				return ActivityTypes.Watching;
			if (category == Categories.Concert)
				return ActivityTypes.Listening;
			if (category == Categories.Game)
				return ActivityTypes.Competing;

			return ActivityTypes.Playing;
		}
#else
		private static int ActivityOf(Categories category) => 0;
#endif

		private string Localized(string key, string fallback)
			=> _language == null ? fallback : new Language(key).Resolve();

		private void UpdatePresence(IUser user, ISession session) {
			if (!_isInitialized)
				return;

			var thumbnail = user?.Thumbnail ?? "";
			var display   = user?.Display ?? "";

			// Party: player count and instance capacity, both from the session.
			var players  = PlayerCount(session);
			var capacity = session?.GetCapacity() ?? 0;

			EnsureCategory(session);

			if (_presenceStartedAt == 0)
				_presenceStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

			var details = _category != Categories.None ? _category.Display : Localized("presence.playing", "Playing Nox");
			var state   = Application.isEditor && !Application.isPlaying
				? Localized("presence.in_editor", "In Editor")
				: State(session);

			#if UNITY_EDITOR
			if (_category == Categories.None && Application.isEditor && !Application.isPlaying)
				details = Localized(EditorWork.Key, "Making something");
			#endif

			var largeImage = IsImageUrl(thumbnail) ? thumbnail : SMALL_IMAGE;
			var largeText  = largeImage != SMALL_IMAGE && !string.IsNullOrEmpty(display) ? display : "";

			var smallImage = largeImage == SMALL_IMAGE ? "" : SMALL_IMAGE;
			var smallText  = smallImage.Length > 0 ? "Nox" : "";

			DiscordSdk.SetPresence(
				details: details,
				state: state,
				largeImage: largeImage,
				largeText: largeText,
				smallImage: smallImage,
				smallText: smallText,
				startTimestampMs: _presenceStartedAt,
				partyId: PartyId(session),
				partySize: players,
				partyMax: capacity,
				type: ActivityOf(_category),
				buttons: Buttons()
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

			DiscordSdk.Ready.RemoveListener(OnDiscordReady);

			foreach (var sub in _events)
				_coreAPI.EventAPI.Unsubscribe(sub);
			_events = Array.Empty<EventSubscription>();

			LanguageManager.RemovePack(_language);
			_language = null;

			#if UNITY_EDITOR
			EditorWork.Changed.RemoveListener(OnEditorWorkChanged);
			EditorWork.Stop();
			#endif

			DiscordSdk.Shutdown();

			_lastUser          = null;
			_presenceStartedAt = 0;
			_category          = Categories.None;
			_categoryInstance  = Identifier.Invalid;
			_categoryWorld     = Identifier.Invalid;
			_privateTag        = false;
			_coreAPI           = null;
		}
	}
}
