using System;
using UnityEngine.TestTools;

namespace Assetchel.Tests
{
	/// <summary>テストの前に、Assetchel の試験用の出力が無いか古ければ焼く。焼けなければ失敗にする。</summary>
	public sealed class AssetchelFixtureSetup : IPrebuildSetup
	{
		public void Setup()
		{
#if UNITY_EDITOR
			// 組み立ては Editor のアセンブリにあり、このアセンブリ（Player でも動く）からは参照できないので名前で呼ぶ
			var fixture = Type.GetType("Assetchel.Testing.Editor.AssetchelFixture, Assetchel.Testing.Editor", true);
			fixture.GetMethod("EnsureDevelopment").Invoke(null, null);
#endif
		}
	}
}