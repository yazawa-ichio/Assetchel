using System.Text;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>
	/// 標準のインスペクターは参照の一覧を書き換えられるので使わない。全部を出すと目録が大きいときに重いので、
	/// バンドルは開いているものと閉じ待ち、ファイルは取得の途中のものだけを出す。
	/// </summary>
	[CustomEditor(typeof(RuntimeAssetchel))]
	sealed class RuntimeAssetchelEditor : UnityEditor.Editor
	{
		bool m_ShowPackages = true;
		bool m_ShowBundles = true;
		bool m_ShowDownloads = true;
		bool m_ShowAssets;
		bool m_ShowLeases;
		readonly StringBuilder m_Text = new StringBuilder();

		public override bool RequiresConstantRepaint() => Application.isPlaying;

		public override void OnInspectorGUI()
		{
			var component = (RuntimeAssetchel)target;
			var runtime = component.Runtime;
			if (runtime == null || !ReferenceEquals(runtime, AssetLoader.CurrentRuntime))
			{
				EditorGUILayout.HelpBox("Assetchel is not running.", MessageType.Info);
				return;
			}

			EditorGUILayout.LabelField("Open bundles", runtime.OpenBundleCount.ToString());
			EditorGUILayout.LabelField("Leases", runtime.Owners.LeaseCount.ToString());
			EditorGUILayout.LabelField("Unloading", AssetLoader.UnloadingCount.ToString());
			EditorGUILayout.LabelField("Bundles opened / downloaded", $"{runtime.BundlesOpened} / {runtime.BundlesDownloaded}");
			EditorGUILayout.LabelField("Assets read", runtime.AssetsRead.ToString());

			m_ShowPackages = EditorGUILayout.Foldout(m_ShowPackages, "Packages", true);
			if (m_ShowPackages)
			{
				EditorGUI.indentLevel++;
				foreach (var package in runtime.Registry.Packages)
				{
					EditorGUILayout.LabelField(package.Name, package.CatalogHash ?? "");
				}
				EditorGUI.indentLevel--;
			}

			m_ShowBundles = EditorGUILayout.Foldout(m_ShowBundles, "Bundles (open or waiting to close)", true);
			if (m_ShowBundles)
			{
				EditorGUI.indentLevel++;
				foreach (var file in runtime.AllFiles())
				{
					if (file is BundleState bundle && bundle.Status >= BundleStatus.Opening)
					{
						var state = bundle.InCloseWait ? $"{bundle.Status}, waiting to close" : bundle.Status.ToString();
						EditorGUILayout.LabelField(bundle.Info.Name, $"{state} / refs {bundle.RefCount}");
					}
				}
				EditorGUI.indentLevel--;
			}

			m_ShowDownloads = EditorGUILayout.Foldout(m_ShowDownloads, "Downloads", true);
			if (m_ShowDownloads)
			{
				EditorGUI.indentLevel++;
				foreach (var file in runtime.AllFiles())
				{
					if (file.Status == BundleStatus.Downloading || file.Queued || file.AwaitingAnswer)
					{
						var state = file.Status == BundleStatus.Downloading ? "downloading" : file.Queued ? "queued" : "waiting for an answer";
						EditorGUILayout.LabelField(file.Label, $"{state} / {AssetchelRuntime.ReceivedBytes(file)} of {file.Bytes} bytes");
					}
				}
				EditorGUI.indentLevel--;
			}

			m_ShowAssets = EditorGUILayout.Foldout(m_ShowAssets, $"Loaded assets ({component.Assets.Count})", true);
			if (m_ShowAssets)
			{
				EditorGUI.indentLevel++;
				using (new EditorGUI.DisabledScope(true))
				{
					foreach (var asset in component.Assets)
					{
						if (asset != null)
						{
							EditorGUILayout.ObjectField(asset, typeof(Object), false);
						}
					}
				}
				EditorGUI.indentLevel--;
			}

			m_ShowLeases = EditorGUILayout.Foldout(m_ShowLeases, "Leases by owner", true);
			if (m_ShowLeases)
			{
				m_Text.Clear();
				runtime.Owners.Describe(m_Text);
				EditorGUILayout.HelpBox(m_Text.Length > 0 ? m_Text.ToString() : "None", MessageType.None);
			}
		}
	}
}