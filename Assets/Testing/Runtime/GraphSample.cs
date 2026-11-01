using Assetchel;
using Assetchel.Graph;
using UnityEngine;

namespace Assetchel.Testing
{
	/// <summary>AssetGraph のテスト用。読んだら、参照とキーで指したものを続けて読ませる。</summary>
	public sealed class GraphSample : ScriptableObject, IAssetDependencies
	{
		public AssetRef<GraphSample>[] Next = new AssetRef<GraphSample>[0];
		public string[] TextKeys = new string[0];

		public void RegisterDependencies(AssetGraphLoader loader)
		{
			foreach (var next in Next)
			{
				loader.Add(next);
			}
			foreach (var key in TextKeys)
			{
				loader.Add<TextAsset>(key);
			}
		}
	}
}