using System;
#if DISCORD_SOCIAL_SDK_EXISTS
using Discord.Sdk;
#endif
using Nox.CCK.Mods.Cores;
using Nox.CCK.Utils;
using UnityEngine.Events;
#if DISCORD_SOCIAL_SDK_EXISTS
using UnityEngine.LowLevel;
#endif

namespace Nox.Discord {

	/// <summary>
	/// Thin wrapper around the Discord Social SDK (<c>Discord.Sdk</c>): owns the <c>Client</c>, the
	/// optional account-linking flow and the rich presence writes.
	/// <para>
	/// Without a linked account the client is never connected: the presence is written straight to the
	/// local Discord desktop client (documented behaviour of <c>UpdateRichPresence</c>). With a linked
	/// account the client connects and the presence is written once the status is <c>Ready</c>.
	/// </para>
	/// <para>
	/// The SDK's own PlayerLoop pump is removed and replaced by <see cref="Tick"/>, so the callbacks
	/// always run on the Unity main thread, once per frame, and are drained on shutdown.
	/// </para>
	/// </summary>
	public static class DiscordSdk {
		public const ulong APPLICATION_ID = 1353926096487190618UL;

		private const string REFRESH_TOKEN_KEY = "discord.refresh_token";
		private const string ACCESS_TOKEN_KEY = "discord.access_token";
		private const string TOKEN_EXPIRY_KEY = "discord.token_expires_at";
		private const int MAX_BUTTONS = 2;

		private static IMainModCoreAPI _api;
		private static bool _alive;
		private static int _mainThreadId;
		private static bool _inTick;

		/// <summary>Hash of the last presence pushed, <c>null</c> when nothing was pushed yet.</summary>
		private static int? _lastPresenceHash;

		/// <summary>Type of the last presence pushed: Discord keeps one activity per type.</summary>
#if DISCORD_SOCIAL_SDK_EXISTS
		private static ActivityTypes? _pushedType;
#else
		private static int? _pushedType;
#endif

		/// <summary>Set once the SDK reports <c>Client.Status.Ready</c> (a live connection).</summary>
		public static bool IsReady { get; private set; }

		/// <summary>Set when an OAuth token is stored, whether or not the connection is up.</summary>
		public static bool IsLinked { get; private set; }

		/// <summary>
		/// Raised on the Unity main thread when the presence can (again) be written: each time the SDK
		/// becomes ready, when the account gets unlinked and when the local Discord client opens (the
		/// presence then goes to it).
		/// </summary>
		public static readonly UnityEvent Ready = new();

#if DISCORD_SOCIAL_SDK_EXISTS
		private static Client _client;
		private static string _codeVerifier;
		private static bool _linking;
		private static bool _refreshing;

		/// <summary>Poll of the local Discord desktop client (the SDK has no open/close event for it).</summary>
		private const long PROBE_INTERVAL_MS = 3000;
		private const long PROBE_TIMEOUT_MS = 15000;
		private static bool _probing;
		private static long _probeSentAt;
		private static long _nextProbeAt;
		private static bool? _desktopRunning;
#endif

		public static void Initialize(IMainModCoreAPI api) {
			_api = api;
			_alive = true;
			_mainThreadId = Environment.CurrentManagedThreadId;
			_lastPresenceHash = null;
			_pushedType = null;
#if DISCORD_SOCIAL_SDK_EXISTS
			_probing = false;
			_nextProbeAt = 0;
			_desktopRunning = null;
#endif

			IsLinked = !string.IsNullOrEmpty(Config.Load().Get(REFRESH_TOKEN_KEY, string.Empty));
#if DISCORD_SOCIAL_SDK_EXISTS
			// The client always exists: without a linked account it is never connected and the
			// presence goes to the local Discord desktop client.
			EnsureClient();
			if (IsLinked)
				RefreshToken();
#else
			Warn("The Discord Social SDK is not installed (package com.discord.partnersdk): Discord integration is disabled.");
#endif
		}

		private static void EnsureClient() {
#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client != null)
				return;

			// The first access to NativeMethods (inside the Client constructor) registers the SDK's own
			// PlayerLoop pump: it must be removed AFTER the client exists, or both pumps would run.
			_client = new Client();
			SuspendPump();

			_client.SetApplicationId(APPLICATION_ID);
			_client.SetStatusChangedCallback(OnStatusChanged);
			_client.SetTokenExpirationCallback(OnTokenExpired);
#endif
		}

		public static void Tick() {
#if DISCORD_SOCIAL_SDK_EXISTS
			if (!_alive || _client == null || _inTick)
				return;

			if (Environment.CurrentManagedThreadId != _mainThreadId) {
				Error("DiscordSdk.Tick() must be called on the thread that called Initialize().");
				return;
			}

			_inTick = true;
			try {
				NativeMethods.Discord_RunCallbacks();
				ProbeDesktop();
			} catch (Exception e) {
				Error($"Discord callback pump failed: {e.Message}");
			} finally {
				_inTick = false;
			}
#endif
		}

		/// <summary>Removes the SDK's own pump from the PlayerLoop (idempotent). Returns whether it was there.</summary>
		private static bool SuspendPump() {
#if DISCORD_SOCIAL_SDK_EXISTS
			var loop = PlayerLoop.GetCurrentPlayerLoop();
			var subsystems = loop.subSystemList;
			if (subsystems == null)
				return false;

			var index = Array.FindIndex(subsystems, system => system.type == typeof(NativeMethods));
			if (index < 0)
				return false;

			var trimmed = new PlayerLoopSystem[subsystems.Length - 1];
			Array.Copy(subsystems, 0, trimmed, 0, index);
			Array.Copy(subsystems, index + 1, trimmed, index, subsystems.Length - index - 1);
			loop.subSystemList = trimmed;
			PlayerLoop.SetPlayerLoop(loop);
			return true;
#else
			return false;
#endif
		}

		public static void Shutdown() {
			_alive = false; // the callbacks below become no-ops
			IsReady = false;
			_lastPresenceHash = null;
			_pushedType = null;
#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client == null)
				return;

			try {
				_client.ClearRichPresence();
				_client.Disconnect();

				// Drain the pending native callbacks while the managed side is still alive.
				for (var i = 0; i < 5; i++)
					NativeMethods.Discord_RunCallbacks();

				_client.Dispose();
			} catch (Exception e) {
				Warn($"Could not release the Discord client cleanly: {e.Message}");
			}

			_client = null;
			_linking = false;
			_refreshing = false;
			_probing = false;
			_desktopRunning = null;
#endif
		}

		/// <summary>Starts the OAuth flow (opens the Discord overlay or a browser once).</summary>
		public static void Link() {
#if DISCORD_SOCIAL_SDK_EXISTS
			EnsureClient();

			if (_client == null || _linking || IsLinked)
				return;

			_linking = true;
			try {
				using var verifier = _client.CreateAuthorizationCodeVerifier();
				_codeVerifier = verifier.Verifier();

				using var challenge = verifier.Challenge();
				using var args = new AuthorizationArgs();
				args.SetClientId(APPLICATION_ID);
				args.SetScopes(Client.GetDefaultPresenceScopes());
				args.SetCodeChallenge(challenge);
				_client.Authorize(args, OnAuthorizeResult);
			} catch (Exception e) {
				_linking = false;
				Error($"Could not start the Discord authorization flow: {e.Message}");
			}
#else
			Warn("Cannot link a Discord account: the Discord Social SDK is not installed.");
#endif
		}

		/// <summary>
		/// Forgets the stored tokens and closes the connection. The presence keeps working through the
		/// local Discord client.
		/// </summary>
		public static void Unlink() {
#if DISCORD_SOCIAL_SDK_EXISTS
			_linking = false;
			_refreshing = false;

			if (_client != null) {
				try {
					_client.ClearRichPresence();
					_client.Disconnect();
				} catch (Exception) {
					// The connection is being torn down anyway.
				}
			}
#endif
			IsLinked = false;
			IsReady = false;
			_lastPresenceHash = null;
			_pushedType = null;

			var config = Config.Load();
			config.Remove(ACCESS_TOKEN_KEY);
			config.Remove(REFRESH_TOKEN_KEY);
			config.Remove(TOKEN_EXPIRY_KEY);
			config.Save();

#if DISCORD_SOCIAL_SDK_EXISTS
			// The presence can now be written to the local client: let the owner push it again.
			if (_alive && _client != null) {
				try {
					Ready.Invoke();
				} catch (Exception e) {
					Error(e);
				}
			}
#endif
		}

		/// <summary>
		/// Publishes a rich presence. Field names and meaning mirror the Social SDK <c>Activity</c>:
		/// <paramref name="details"/> is the first text line, <paramref name="state"/> the second one and
		/// the party renders as « name (current of max) ».
		/// </summary>
		public static void SetPresence(
			string details,
			string state,
			string largeImage,
			string largeText,
			string smallImage,
			string smallText,
			long startTimestampMs,
			string partyId,
			int partySize,
			int partyMax,
#if DISCORD_SOCIAL_SDK_EXISTS
			ActivityTypes type = ActivityTypes.Playing,
#else
			int type = 0,
#endif
			PresenceButton[] buttons = null
		) {
			if (!_alive)
				return;

			var hash = PresenceHash(details, state, largeImage, largeText, smallImage, smallText,
				startTimestampMs, partyId, partySize, partyMax, type, buttons);

			// Don't rewrite an identical presence: the SDK round-trips every write to Discord.
			if (_lastPresenceHash == hash)
				return;
			_lastPresenceHash = hash;

#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client == null)
				return;

			// Not linked: the client is never connected, the write goes to the local Discord client.
			// Linked: wait for Ready, otherwise the connection would clear the presence.
			if (IsLinked && !IsReady) {
				_lastPresenceHash = null;
				return;
			}

			using var activity = new Activity();
			activity.SetType(type);
			activity.SetStatusDisplayType(StatusDisplayTypes.Details);

			if (!string.IsNullOrEmpty(details))
				activity.SetDetails(details);
			if (!string.IsNullOrEmpty(state))
				activity.SetState(state);

			using (var assets = new ActivityAssets()) {
				if (!string.IsNullOrEmpty(largeImage))
					assets.SetLargeImage(largeImage);
				if (!string.IsNullOrEmpty(largeText))
					assets.SetLargeText(largeText);
				if (!string.IsNullOrEmpty(smallImage))
					assets.SetSmallImage(smallImage);
				if (!string.IsNullOrEmpty(smallText))
					assets.SetSmallText(smallText);
				activity.SetAssets(assets);
			}

			if (startTimestampMs > 0) {
				using var timestamps = new ActivityTimestamps();
				timestamps.SetStart((ulong)startTimestampMs);
				activity.SetTimestamps(timestamps);
			}

			// A party id shorter than 2 characters is rejected by Discord: no party is shown then.
			if (!string.IsNullOrEmpty(partyId) && partyId.Length >= 2) {
				using var party = new ActivityParty();
				party.SetId(partyId);
				party.SetCurrentSize(partySize > 0 ? partySize : 1);
				party.SetMaxSize(partyMax > 0 ? partyMax : 0);
				activity.SetParty(party);
			}

			try {
				if (_pushedType.HasValue && _pushedType.Value != type)
					_client.ClearRichPresence();
				_pushedType = type;

				Log($"Pushing presence: type={type}, details='{details}', state='{state}', party='{partyId}' {partySize}/{partyMax}, image='{largeImage}', buttons={buttons?.Length ?? 0}, linked={IsLinked}.");
				AddButtons(activity, buttons);
				_client.UpdateRichPresence(activity, OnPresenceUpdated);
			} catch (Exception e) {
				Error($"Could not update the Discord rich presence: {e.Message}");
			}
#endif
		}

		public static void ClearPresence() {
			_lastPresenceHash = null;
			_pushedType = null;
#if DISCORD_SOCIAL_SDK_EXISTS
			try {
				_client?.ClearRichPresence();
			} catch (Exception e) {
				Warn($"Could not clear the Discord rich presence: {e.Message}");
			}
#endif
		}

		/// <summary>
		/// XOR mix of the presence fields, used to skip an identical write. Each field is shifted by a
		/// different amount before the XOR so the parameter order changes the result (a plain XOR is
		/// commutative). The hash is only compared within this process, so the per-process string hash
		/// seed does not matter.
		/// </summary>
		private static int PresenceHash(
			string details,
			string state,
			string largeImage,
			string largeText,
			string smallImage,
			string smallText,
			long startTimestampMs,
			string partyId,
			int partySize,
			int partyMax,
#if DISCORD_SOCIAL_SDK_EXISTS
			ActivityTypes type,
#else
			int type,
#endif
			PresenceButton[] buttons
		) {
			unchecked {
				var hash = 0;
				hash ^= HashOf(details, 0);
				hash ^= HashOf(state, 3);
				hash ^= HashOf(largeImage, 7);
				hash ^= HashOf(largeText, 11);
				hash ^= HashOf(smallImage, 13);
				hash ^= HashOf(smallText, 17);
				hash ^= (int)(startTimestampMs ^ (startTimestampMs >> 32));
				hash ^= HashOf(partyId, 19);
				hash ^= partySize << 5;
				hash ^= partyMax;
				hash ^= (int)type << 1;
				hash ^= HashOfButtons(buttons);
				return hash;
			}
		}

		private static int HashOfButtons(PresenceButton[] buttons) {
			if (buttons == null)
				return 0;

			unchecked {
				var hash = 0;
				foreach (var button in buttons) {
					if (button == null)
						continue;
					hash ^= HashOf(button.Label, 23);
					hash ^= HashOf(button.Url, 29);
				}

				return hash;
			}
		}

		/// <summary>String hash rotated by <paramref name="shift"/> so two fields never cancel out.</summary>
		private static int HashOf(string value, int shift) {
			if (value == null)
				return 0;

			unchecked {
				var hash = value.GetHashCode();
				return shift == 0 ? hash : (hash << shift) | (int)((uint)hash >> (32 - shift));
			}
		}

#if DISCORD_SOCIAL_SDK_EXISTS
		private static void AddButtons(Activity activity, PresenceButton[] buttons) {
			if (buttons == null)
				return;

			var added = 0;
			foreach (var button in buttons) {
				if (added == MAX_BUTTONS)
					break;
				if (button == null || !button.IsValid())
					continue;

				using var activityButton = new ActivityButton();
				activityButton.SetLabel(button.Label);
				activityButton.SetUrl(button.Url);
				activity.AddButton(activityButton);
				added++;
			}
		}

		/// <summary>Asks the SDK, every few seconds, whether the local Discord desktop client is reachable.</summary>
		private static void ProbeDesktop() {
			var now = Environment.TickCount64;

			if (_probing) {
				if (now - _probeSentAt < PROBE_TIMEOUT_MS)
					return;
				_probing = false; // the answer never came: ask again
			}

			if (now < _nextProbeAt)
				return;

			_probing = true;
			_probeSentAt = now;
			_nextProbeAt = now + PROBE_INTERVAL_MS;

			try {
				_client.GetDiscordClientConnectedUser(APPLICATION_ID, OnDesktopProbe);
			} catch (Exception e) {
				_probing = false;
				Warn($"Could not probe the Discord desktop client: {e.Message}");
			}
		}

		private static void OnDesktopProbe(ClientResult result, UserHandle user) {
			_probing = false;
			if (!_alive)
				return;

			var running = result.Successful() && user != null;
			var name    = running ? user.Username() : null;
			user?.Dispose();

			if (_desktopRunning == running)
				return;

			var first = _desktopRunning == null;
			_desktopRunning = running;

			if (running) {
				Log($"Discord opened: desktop client detected (user: {name}).");
				// A presence written to a closed (or previous) Discord is lost: write it again.
				if (!IsLinked) {
					_lastPresenceHash = null;
					try {
						Ready.Invoke();
					} catch (Exception e) {
						Error(e);
					}
				}
			} else if (first) {
				Log($"Discord is not running (or unreachable): {Describe(result)}.");
			} else {
				Log("Discord closed: desktop client no longer reachable.");
				_lastPresenceHash = null;
			}
		}

		/// <summary>Every field of a failed result: <c>Error()</c> alone is often empty.</summary>
		private static string Describe(ClientResult result)
			=> $"type={result.Type()}, status={result.Status()}, code={result.ErrorCode()}, error='{result.Error()}', body='{result.ResponseBody()}'";

		private static void OnStatusChanged(Client.Status status, Client.Error error, int errorCode) {
			if (!_alive)
				return;

			IsReady = status == Client.Status.Ready;

			if (error != Client.Error.None) {
				Error($"Discord SDK error: {error} ({errorCode}).");
			} else
				Log($"Discord SDK status: {status}.");

			if (IsReady) {
				// A presence written while disconnected is dropped by the reconnect: push it again.
				_lastPresenceHash = null;
				try {
					Ready.Invoke();
				} catch (Exception e) {
					Error(e);
				}
			}
		}

		private static void OnPresenceUpdated(ClientResult result) {
			if (!_alive)
				return;

			if (result.Successful())
				Log("Discord rich presence updated.");
			else
				Error($"Could not update the Discord rich presence: {Describe(result)}.");
		}

		private static void OnAuthorizeResult(ClientResult result, string code, string redirectUri) {
			if (!_alive || _client == null) {
				_linking = false;
				return;
			}

			if (!result.Successful() || string.IsNullOrEmpty(code)) {
				_linking = false;
				Error($"Discord authorization failed: {Describe(result)}.");
				return;
			}

			_client.GetToken(APPLICATION_ID, code, _codeVerifier, redirectUri, OnTokenReceived);
		}

		private static void OnTokenReceived(
			ClientResult result,
			string accessToken,
			string refreshToken,
			AuthorizationTokenType tokenType,
			int expiresIn,
			string scope
		) {
			_linking = false;
			_refreshing = false;

			if (!_alive || _client == null)
				return;

			if (!result.Successful() || string.IsNullOrEmpty(accessToken)) {
				Error($"Could not obtain a Discord token: {Describe(result)}.");

				// 400/401: the token is rejected for good (revoked, expired, rotated): forget it
				// instead of failing again at every launch. The presence falls back to the local client.
				if (result.Status() == HttpStatusCode.BadRequest || result.Status() == HttpStatusCode.Unauthorized)
					Unlink();
				return;
			}

			StoreTokens(accessToken, refreshToken, expiresIn);
			_client.UpdateToken(tokenType, accessToken, OnTokenUpdated);
		}

		private static void OnTokenUpdated(ClientResult result) {
			if (!_alive || _client == null)
				return;

			if (!result.Successful()) {
				Error($"Could not hand the Discord token to the SDK: {Describe(result)}.");
				return;
			}

			_client.Connect();
		}

		private static void OnTokenExpired() {
			if (!_alive)
				return;

			Log("The Discord token expired: refreshing it.");
			RefreshToken();
		}

		private static void RefreshToken() {
			// One refresh at a time: Discord rotates the refresh token, a second concurrent
			// request would be rejected (invalid_grant).
			if (_refreshing)
				return;

			var refreshToken = Config.Load().Get(REFRESH_TOKEN_KEY, string.Empty);
			if (string.IsNullOrEmpty(refreshToken) || _client == null) {
				IsLinked = false;
				return;
			}

			_refreshing = true;
			try {
				_client.RefreshToken(APPLICATION_ID, refreshToken, OnTokenReceived);
			} catch (Exception e) {
				_refreshing = false;
				IsLinked = false;
				Error($"Could not refresh the Discord token: {e.Message}");
			}
		}

		private static void StoreTokens(string accessToken, string refreshToken, int expiresIn) {
			var config = Config.Load();
			config.Set(ACCESS_TOKEN_KEY, accessToken);
			if (!string.IsNullOrEmpty(refreshToken))
				config.Set(REFRESH_TOKEN_KEY, refreshToken);
			config.Set(TOKEN_EXPIRY_KEY, DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeSeconds());
			config.Save();

			IsLinked = true;
		}
#endif

		private static void Log(string message)
			=> _api?.LoggerAPI?.LogDebug(message);

		private static void Warn(string message)
			=> _api?.LoggerAPI?.LogWarning(message);

		private static void Error(string message)
			=> _api?.LoggerAPI?.LogError(message);

		private static void Error(Exception e)
			=> _api?.LoggerAPI?.LogException(e);
	}
}
