using System;
using Assetchel;

namespace Assetchel.Tests
{
	/// <summary>テストの間だけ、Editor での読み方の指定を差し替える。Player では何もしない。</summary>
	internal static class AssetchelTestHook
	{
#if UNITY_EDITOR
		sealed class Hook : IAssetchelEditorHook
		{
			public bool UseAssetDatabase;
			public string[] BuiltPackages;

			public bool UseAssetDatabaseInPlayMode => UseAssetDatabase;
			public bool ReadsBuilt(string package) => Array.IndexOf(BuiltPackages, package) >= 0;
		}

		static IAssetchelEditorHook s_Saved;
		static bool s_Replaced;
#endif

		/// <summary>差し替える。初期化の前に呼ぶ。</summary>
		public static void Use(bool useAssetDatabase, params string[] builtPackages)
		{
#if UNITY_EDITOR
			if (!s_Replaced)
			{
				s_Saved = AssetLoader.EditorHook;
				s_Replaced = true;
			}
			AssetLoader.EditorHook = new Hook { UseAssetDatabase = useAssetDatabase, BuiltPackages = builtPackages };
#endif
		}

		/// <summary>差し替えを戻す。読み分けと Resources の表は終了しても残るので、ここで捨てる。</summary>
		public static void Restore()
		{
			AssetLoader.ResetResources();
#if UNITY_EDITOR
			if (s_Replaced)
			{
				AssetLoader.EditorHook = s_Saved;
				s_Saved = null;
				s_Replaced = false;
			}
#endif
		}
	}
}