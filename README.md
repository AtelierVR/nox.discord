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

* `DiscordSdk.SetPresence(...)` publishes an `Activity` built from the current session:
  `details`, `state`, the Nox profile picture, the elapsed timer, up to two buttons and the party
  (`partyId` = session instance, `partySize`, `partyMax` = session capacity). The large image is
  the Nox profile picture, or the `default` art asset of the application when there is no user.
  The small image is the same `default` asset, with the `Nox` label, and it is left empty when
  `default` already fills the large slot.
* The activity **type** is Discord's own `ActivityTypes`: a Nox tag `category_<name>` (for example
  `usr:category_cinema`) carried by the instance, then by the world, selects it. `Categories`
  (`nox.worlds/CCK`) knows `cinema`, `concert`, `game`, `chill`, `creative`, `roleplay` and
  `event`; `cinema` maps to `Watching`, `concert` to `Listening`, `game` to `Competing`, and
  everything else to `Playing`. Tags are parsed with `Nox.CCK.Network.Tag` (`prefix:value`, prefixes
  `adm`, `dft`, `usr`, `sys`, `ups`, value limited to `a-z0-9_`). The `details` line shows the
  category display name, and Discord displays that line in the member list
  (`StatusDisplayType.Details`).
* The `state` line carries the session title and the `private` marker: a session with a password
  (relay) or an instance carrying a `private` / `prive` / `password` tag is flagged. Without a
  session category the `details` line says `Playing Nox`, and the editor idle presence says `In Editor`.
* While the editor is idle, `details` describes the asset being worked on. `nox.assets` exposes a
  single current descriptor through `AssetDescriptorTracker` (`Current` +
  `OnSelected(IAssetDescriptor)`), fed by the selection, the hierarchy and the scene openings;
  `Runtime/EditorWork.cs` listens to it (out of Play mode) and builds the label key from the
  descriptor `Kind` (`presence.editor.<kind>`, `presence.editor.other` when the translation or the
  kind is missing). The labels come from the mod language pack
  (`Assets/nox.discord/lang.asset`, `en-US` and `fr-FR`), registered in `OnInitializeMain` and
  removed in `OnDisposeMain`; without a loaded pack the English literals are used.
* Rich presence works without an account link: on desktop the SDK relays it to the running
  Discord client through the application id (same behaviour as the old `discord-rpc` build).
* `DiscordSdk.Link()` runs the OAuth (PKCE) flow, stores the access/refresh tokens in the config
  (`discord.access_token`, `discord.refresh_token`, `discord.token_expires_at`) and connects the
  client, which unlocks the Social SDK features (friends list, activity invites, lobbies).
  `DiscordSdk.Unlink()` revokes the local state.
* A restored token is refreshed on startup and on `SetTokenExpirationCallback`.

### Buttons

The buttons are read from `discord.presence.buttons` in the Nox config, as an array of
`{ "label": "...", "url": "..." }` (Discord keeps the first two valid entries, `http`/`https`
only). When the key is absent the presence carries a single `Open Nox` button pointing to
`https://nox.hactazia.fr/`. While the editor is idle (no play mode) the presence is the editor
one and carries a single `Open` button pointing to `https://github.com/AtelierVR`.

```json
{
  "discord": {
    "presence": {
      "buttons": [
        { "label": "Open Nox", "url": "https://nox.hactazia.fr/" },
        { "label": "Discord", "url": "https://discord.gg/..." }
      ]
    }
  }
}
```

> The tokens are stored in clear text in the Nox config file. Treat that file as a secret.

## Removed

The `discord-rpc` native plugins (`Plugins/{windows,linux,macos}/discord-rpc.*`), the
`Runtime/DiscordRpc.cs` P/Invoke wrapper and the manual `RunCallbacks` pump are gone: the Social
SDK plugin dispatches its callbacks on the Unity main thread by itself
(`NativeMethods.UseSynchronizationContext`).
