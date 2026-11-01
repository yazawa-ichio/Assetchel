using UnityEditor;

namespace Assetchel.Editor
{
	/// <summary>ユーザーごとの設定。リポジトリでは共有しない。</summary>
	[FilePath("UserSettings/AssetchelUserSettings.asset", FilePathAttribute.Location.ProjectFolder)]
	public sealed class AssetchelUserSettings : ScriptableSingleton<AssetchelUserSettings>
	{
		/// <summary>既定の <see cref="IAssetchelEditorHook"/> が使う。</summary>
		public bool PlayModeUsesAssetDatabase = true;

		public void SetPlayModeUsesAssetDatabase(bool value)
		{
			PlayModeUsesAssetDatabase = value;
			Save(true);
		}

		/// <summary>ユーザーごとの設定なので Project Settings ではなく Preferences に置く。</summary>
		[SettingsProvider]
		static SettingsProvider CreateProvider()
		{
			return new SettingsProvider("Preferences/Assetchel", SettingsScope.User)
			{
				guiHandler = _ =>
				{
					var settings = instance;
					var label = new UnityEngine.GUIContent("Play Mode Uses AssetDatabase",
						"Load project assets from the AssetDatabase in Play mode instead of the built bundles.");
					var value = EditorGUILayout.Toggle(label, settings.PlayModeUsesAssetDatabase);
					if (value != settings.PlayModeUsesAssetDatabase)
					{
						settings.SetPlayModeUsesAssetDatabase(value);
					}
				},
				keywords = new[] { "Assetchel", "AssetDatabase", "Play Mode" },
			};
		}
	}
}