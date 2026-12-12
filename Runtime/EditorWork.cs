#if UNITY_EDITOR
using Nox.Assets;
using Nox.CCK.Language;
using UnityEditor;
using UnityEngine.Events;

namespace Nox.Discord {
	internal static class EditorWork {
		private const string PREFIX = "presence.editor.";
		private const string OTHER  = PREFIX + "other";

		internal static readonly UnityEvent Changed = new();

		internal static string Key { get; private set; } = OTHER;

		private static bool _started;

		internal static void Start() {
			if (_started)
				return;

			_started = true;
			AssetDescriptorTracker.OnSelected.AddListener(OnDescriptorSelected);
			EditorApplication.playModeStateChanged += OnPlayModeChanged;
			Refresh();
		}

		internal static void Stop() {
			if (!_started)
				return;

			_started = false;
			AssetDescriptorTracker.OnSelected.RemoveListener(OnDescriptorSelected);
			EditorApplication.playModeStateChanged -= OnPlayModeChanged;
		}

		private static void OnDescriptorSelected(IAssetDescriptor<IAssetModule> descriptor)
			=> Refresh();

		private static void OnPlayModeChanged(PlayModeStateChange state)
			=> Refresh();

		private static void Refresh() {
			if (EditorApplication.isPlaying)
				return;

			var key = KeyOfDescriptor(AssetDescriptorTracker.Current);
			if (key == Key)
				return;

			Key = key;
			Changed.Invoke();
		}

		private static string KeyOfDescriptor(IAssetDescriptor<IAssetModule> descriptor) {
			if (descriptor == null || string.IsNullOrEmpty(descriptor.Kind))
				return OTHER;

			var key = PREFIX + descriptor.Kind;
			return LanguageManager.GetInPacks(key) == null
				? OTHER
				: key;
		}
	}
}
#endif
