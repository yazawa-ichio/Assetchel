using System;
using UnityEngine;

namespace Assetchel
{
	/// <summary>
	/// 実行時の設定の既定値。プラットフォームごとに上書きできる。
	/// <see cref="AssetchelSetup.Tuning"/> を渡した場合はそちらが優先する。
	/// </summary>
	[CreateAssetMenu(menuName = "Assetchel/Runtime Config", fileName = "AssetchelRuntimeConfig")]
	public sealed class AssetchelRuntimeConfig : ScriptableObject
	{
		[Serializable]
		public sealed class PlatformOverride
		{
			public RuntimePlatform Platform;
			public AssetchelTuning Tuning = new AssetchelTuning();
		}

		public AssetchelTuning Default = new AssetchelTuning();
		public PlatformOverride[] Overrides = Array.Empty<PlatformOverride>();

		/// <summary>そのプラットフォームの値を写して返す。上書きが無ければ既定値。</summary>
		public AssetchelTuning Resolve(RuntimePlatform platform)
		{
			foreach (var item in Overrides)
			{
				if (item.Platform == platform && item.Tuning != null)
				{
					return item.Tuning.Clone();
				}
			}
			return (Default ?? new AssetchelTuning()).Clone();
		}

		public AssetchelTuning Resolve()
		{
			return Resolve(Application.platform);
		}

#if UNITY_EDITOR
		void OnValidate()
		{
			// インスペクターで空の配列に足した要素は、フィールドの初期値ではなく 0 で埋まる。そのままでは同時数が 0 で何も読めない
			foreach (var item in Overrides ?? Array.Empty<PlatformOverride>())
			{
				if (item != null && (item.Tuning == null || IsZeroFilled(item.Tuning)))
				{
					item.Tuning = (Default ?? new AssetchelTuning()).Clone();
				}
			}
		}

		static bool IsZeroFilled(AssetchelTuning tuning)
		{
			return tuning.DownloadConcurrency == 0 && tuning.OpenConcurrency == 0 && tuning.ReadConcurrency == 0 && tuning.UnloadConcurrency == 0;
		}
#endif
	}
}