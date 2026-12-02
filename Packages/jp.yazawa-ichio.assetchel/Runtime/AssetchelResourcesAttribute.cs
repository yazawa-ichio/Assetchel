using System;

namespace Assetchel
{
	/// <summary>
	/// この <see cref="AssetRef{T}"/> には、Resources から読むキーだけを指定する。バンドルの準備が済む前に読むもの
	/// （起動直後のエラーダイアログなど）に付ける。Editor のインスペクターが、ほかのものを指定したときに警告する。
	/// 実行時の読み込みには影響しない。
	/// </summary>
	[AttributeUsage(AttributeTargets.Field)]
	public sealed class AssetchelResourcesAttribute : Attribute
	{
	}
}