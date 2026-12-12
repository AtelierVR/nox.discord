using System;

namespace Nox.Discord {

	public sealed class PresenceButton {
		public string Label { get; set; }
		public string Url { get; set; }

		public bool IsValid()
			=> !string.IsNullOrEmpty(Label)
				&& Uri.TryCreate(Url, UriKind.Absolute, out var uri)
				&& (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
	}
}
