using Assetchel;
using UnityEngine;

namespace Assetchel.Tests
{
	/// <summary>インスペクタの試験用。</summary>
	public sealed class AssetRefHolder : ScriptableObject
	{
		public AssetRef<TextAsset> Text;

		[AssetchelResources]
		public AssetRef<TextAsset> BootText;
	}
}