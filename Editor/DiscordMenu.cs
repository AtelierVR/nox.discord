using UnityEditor;
using UnityEngine;

namespace Nox.Discord.Editor {

	public static class DiscordMenu {
		[MenuItem("Nox/Discord/Link Account")]
		public static void Link()
			=> DiscordSdk.Link();

		[MenuItem("Nox/Discord/Unlink Account")]
		public static void Unlink()
			=> DiscordSdk.Unlink();

		[MenuItem("Nox/Discord/Status")]
		public static void Status()
			=> Debug.Log($"[nox.discord] linked={DiscordSdk.IsLinked} ready={DiscordSdk.IsReady}");
	}

}
