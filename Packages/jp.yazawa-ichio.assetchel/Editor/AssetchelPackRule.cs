using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>
	/// 置いたフォルダとその下に効く。アセットに近いフォルダの規則が勝つ。同じフォルダに全体設定の規則もあるとビルドのエラーになる。
	/// </summary>
	[CreateAssetMenu(menuName = "Assetchel/Pack Rule", fileName = "AssetchelPackRule")]
	public sealed class AssetchelPackRule : ScriptableObject
	{
		public AssetchelPackRuleData Rule = new AssetchelPackRuleData();
	}
}