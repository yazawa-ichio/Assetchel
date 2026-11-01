using UnityEditor;

namespace Assetchel.Editor
{
	/// <summary>既定で <see cref="AssetLoader.EditorHook"/> に差し込む。アプリが自分のものを差し込んでいれば置き換えない。</summary>
	public sealed class AssetchelEditorHook : IAssetchelEditorHook
	{
		AssetchelSettings m_Settings;

		[InitializeOnLoadMethod]
		static void Install()
		{
			AssetLoader.EditorHook ??= new AssetchelEditorHook();
		}

		public bool UseAssetDatabaseInPlayMode => AssetchelUserSettings.instance.PlayModeUsesAssetDatabase;

		public bool ReadsBuilt(string package)
		{
			if (m_Settings == null)
			{
				m_Settings = AssetchelSettings.Find();
				if (m_Settings == null)
				{
					return false;
				}
			}
			foreach (var definition in m_Settings.Packages)
			{
				if (definition.Name == package)
				{
					return definition.ReadsBuiltInEditor;
				}
			}
			return false;
		}
	}
}