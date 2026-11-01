namespace Assetchel.Editor
{
	/// <summary><see cref="AssetchelKeyMode.Custom"/> で使う。引数無しのコンストラクタが要る。</summary>
	public interface IAssetchelKeyRule
	{
		/// <summary>null を返したアセットはキーを持たない。<paramref name="assetPath"/> は読み分けの印を取り除く前のパス。</summary>
		string GetKey(string assetPath, string ruleFolder);
	}
}