# nox.discord

Discord Rich Presence built on the [Discord Social SDK](https://docs.discord.com/developers/discord-social-sdk/getting-started/using-unity).

## Requirements

The Discord Social SDK is **not** redistributable, so it is not vendored here:

1. Enable the Discord Social SDK for the application in the [Developer Portal](https://discord.com/developers/applications)
   (`Discord Social SDK > Getting Started`, then `Downloads`).
2. Download `DiscordSocialSdk-UnityPlugin-X.X.X.zip` and unzip it into `Packages/`
   (the folder must be named `com.discord.partnersdk`).
3. In the `OAuth2` tab of the application, enable **Public Client** and add the redirect
   `http://127.0.0.1/callback`.

When the package is present, Unity exposes the `com.discord.partnersdk` version define and
`Nox.Discord` compiles with `DISCORD_SOCIAL_SDK_EXISTS`; otherwise the mod is inert (the
assembly definition also references `Discord.Sdk`, so install the SDK before adding the mod).

## Behaviour

* `DiscordSdk.SetPresence(...)` publishes an `Activity` (type `Playing`) built from the current
  session: `details`, `state`, the player thumbnail / display name, the elapsed timer and the
  party (`partyId` = session instance, `partySize`, `partyMax` = session capacity).
* Rich presence works without an account link: on desktop the SDK relays it to the running
  Discord client through the application id (same behaviour as the old `discord-rpc` build).
* `DiscordSdk.Link()` runs the OAuth (PKCE) flow, stores the access/refresh tokens in the config
  (`discord.access_token`, `discord.refresh_token`, `discord.token_expires_at`) and connects the
  client, which unlocks the Social SDK features (friends list, activity invites, lobbies).
  `DiscordSdk.Unlink()` revokes the local state.
* A restored token is refreshed on startup and on `SetTokenExpirationCallback`.

> The tokens are stored in clear text in the Nox config file. Treat that file as a secret.

## Removed

The `discord-rpc` native plugins (`Plugins/{windows,linux,macos}/discord-rpc.*`), the
`Runtime/DiscordRpc.cs` P/Invoke wrapper and the manual `RunCallbacks` pump are gone: the Social
SDK plugin dispatches its callbacks on the Unity main thread by itself
(`NativeMethods.UseSynchronizationContext`).
