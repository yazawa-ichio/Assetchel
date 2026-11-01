#if UNITY_EDITOR
namespace Assetchel
{
	/// <summary>
	/// Editor だけで効く読み方の指定。<see cref="AssetLoader.EditorHook"/> に差し込む。
	/// 実行時は、初期化のときに差し込まれていたものを終わるまで使う。
	/// </summary>
	public interface IAssetchelEditorHook
	{
		/// <summary>Play モードで、焼いたものではなく AssetDatabase から読むか。Play モード外では常に AssetDatabase から読む。</summary>
		bool UseAssetDatabaseInPlayMode { get; }

		/// <summary>AssetDatabase から読むときでも、焼いたものから読むパッケージか。</summary>
		bool ReadsBuilt(string package);
	}
}
#endif