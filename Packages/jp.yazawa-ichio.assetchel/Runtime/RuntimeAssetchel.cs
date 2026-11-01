using System.Collections.Generic;
using UnityEngine;

namespace Assetchel
{
	/// <summary>
	/// 読み込んだアセットへの参照を持ち、利用側が参照を持つ前に <c>Resources.UnloadUnusedAssets</c> で片付けられないようにする。
	/// Editor ではインスペクターで今の読み込みの状態を見られる。
	/// </summary>
	[AddComponentMenu("")]
	public sealed class RuntimeAssetchel : MonoBehaviour
	{
		[SerializeField]
		internal List<Object> Assets = new List<Object>();

		internal AssetchelRuntime Runtime;

		internal static RuntimeAssetchel Create(AssetchelRuntime runtime)
		{
			var gameObject = new GameObject(nameof(RuntimeAssetchel));
			DontDestroyOnLoad(gameObject);
			var component = gameObject.AddComponent<RuntimeAssetchel>();
			component.Runtime = runtime;
			return component;
		}
	}
}