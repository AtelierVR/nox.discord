using System;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Utils;
#if DISCORD_SOCIAL_SDK_EXISTS
using Discord.Sdk;
#endif

namespace Nox.Discord {

	/// <summary>
	/// Thin wrapper around the Discord Social SDK (<c>Discord.Sdk</c>): owns the <c>Client</c>, the
	/// account-linking flow and the rich presence writes. All the native plumbing (callback pump,
	/// threads) is handled by the SDK's Unity plugin.
	/// </summary>
	public static class DiscordSdk {
		public const ulong APPLICATION_ID = 1353926096487190618UL;

		private const string REFRESH_TOKEN_KEY = "discord.refresh_token";
		private const string ACCESS_TOKEN_KEY = "discord.access_token";
		private const string TOKEN_EXPIRY_KEY = "discord.token_expires_at";

		private static IMainModCoreAPI _api;
		private static bool _alive;

		/// <summary>Hash of the last presence pushed, <c>null</c> when nothing was pushed yet.</summary>
		private static int? _lastPresenceHash;

		/// <summary>Set once the SDK reports <c>Client.Status.Ready</c> (a live connection).</summary>
		public static bool IsReady { get; private set; }

		/// <summary>Set when an OAuth token is stored, whether or not the connection is up.</summary>
		public static bool IsLinked { get; private set; }

		/// <summary>Raised on the Unity main thread each time the SDK becomes ready.</summary>
		public static event Action Ready;

#if DISCORD_SOCIAL_SDK_EXISTS
		private static Client _client;
		private static string _codeVerifier;
		private static bool _linking;
#endif

		public static void Initialize(IMainModCoreAPI api) {
			_api = api;
			_alive = true;
			_lastPresenceHash = null;
#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client == null) {
				_client = new Client();
				_client.SetApplicationId(APPLICATION_ID);
				_client.SetStatusChangedCallback(OnStatusChanged);
				_client.SetTokenExpirationCallback(OnTokenExpired);
			}

			IsLinked = !string.IsNullOrEmpty(Config.Load().Get(REFRESH_TOKEN_KEY, string.Empty));
			if (IsLinked)
				RefreshToken();
			else
				Log("No Discord account linked: rich presence is published through the local Discord client.");
#else
			Warn("The Discord Social SDK is not installed (package com.discord.partnersdk): Discord integration is disabled.");
#endif
		}

		public static void Shutdown() {
			_alive = false;
			IsReady = false;
			_lastPresenceHash = null;
#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client == null)
				return;

			try {
				_client.ClearRichPresence();
				_client.Disconnect();
				_client.Dispose();
			} catch (Exception e) {
				Warn($"Could not release the Discord client cleanly: {e.Message}");
			}

			_client = null;
#endif
		}

		/// <summary>Starts the OAuth flow (opens the Discord overlay or a browser once).</summary>
		public static void Link() {
#if DISCORD_SOCIAL_SDK_EXISTS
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

		/// <summary>Forgets the stored tokens and closes the connection.</summary>
		public static void Unlink() {
#if DISCORD_SOCIAL_SDK_EXISTS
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

			var config = Config.Load();
			config.Remove(ACCESS_TOKEN_KEY);
			config.Remove(REFRESH_TOKEN_KEY);
			config.Remove(TOKEN_EXPIRY_KEY);
			config.Save();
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
			int partyMax
		) {
			if (!_alive)
				return;

			var hash = PresenceHash(details, state, largeImage, largeText, smallImage, smallText,
				startTimestampMs, partyId, partySize, partyMax);

			// Don't rewrite an identical presence: the SDK round-trips every write to Discord.
			if (_lastPresenceHash == hash)
				return;
			_lastPresenceHash = hash;

#if DISCORD_SOCIAL_SDK_EXISTS
			if (_client == null)
				return;

			using var activity = new Activity();
			activity.SetType(ActivityTypes.Playing);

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
				_client.UpdateRichPresence(activity, OnPresenceUpdated);
			} catch (Exception e) {
				Error($"Could not update the Discord rich presence: {e.Message}");
			}
#endif
		}

		public static void ClearPresence() {
			_lastPresenceHash = null;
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
			int partyMax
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
				return hash;
			}
		}

		/// <summary>String hash rotated by <paramref name="shift"/> so two fields never cancel out.</summary>
		private static int HashOf(string value, int shift) {
			if (value == null)
				return 0;

			unchecked {
				var hash = value.GetHashCode();
				return (hash << shift) | (int)((uint)hash >> (32 - shift));
			}
		}

#if DISCORD_SOCIAL_SDK_EXISTS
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
					Ready?.Invoke();
				} catch (Exception e) {
					Error(e);
				}
			}
		}

		private static void OnPresenceUpdated(ClientResult result) {
			if (!result.Successful())
				Error($"Could not update the Discord rich presence: {result.Error()}.");
		}

		private static void OnAuthorizeResult(ClientResult result, string code, string redirectUri) {
			if (!result.Successful() || string.IsNullOrEmpty(code)) {
				_linking = false;
				Error($"Discord authorization failed: {result.Error()}.");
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

			if (!result.Successful() || string.IsNullOrEmpty(accessToken)) {
				Error($"Could not obtain a Discord token: {result.Error()}.");
				return;
			}

			StoreTokens(accessToken, refreshToken, expiresIn);
			_client.UpdateToken(tokenType, accessToken, OnTokenUpdated);
		}

		private static void OnTokenUpdated(ClientResult result) {
			if (!result.Successful()) {
				Error($"Could not hand the Discord token to the SDK: {result.Error()}.");
				return;
			}

			_client.Connect();
		}

		private static void OnTokenExpired() {
			Log("The Discord token expired: refreshing it.");
			RefreshToken();
		}

		private static void RefreshToken() {
			var refreshToken = Config.Load().Get(REFRESH_TOKEN_KEY, string.Empty);
			if (string.IsNullOrEmpty(refreshToken) || _client == null) {
				IsLinked = false;
				return;
			}

			try {
				_client.RefreshToken(APPLICATION_ID, refreshToken, OnTokenReceived);
			} catch (Exception e) {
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
