using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>既定の出力先（<see cref="AssetchelBuilder.OutputFor"/>）に残している世代を見て、消したり、今の世代を書き出したりする。</summary>
	internal sealed class AssetchelBuildsWindow : EditorWindow
	{
		[SerializeField]
		int m_Set;

		[SerializeField]
		BuildTarget m_Target;

		[SerializeField]
		bool m_HasTarget;

		AssetchelBuildRecord[] m_Builds = Array.Empty<AssetchelBuildRecord>();
		string m_Output;
		string m_Message;
		Vector2 m_Scroll;

		[MenuItem("Window/Assetchel/Builds")]
		static void Open()
		{
			GetWindow<AssetchelBuildsWindow>("Assetchel Builds");
		}

		void OnEnable()
		{
			if (!m_HasTarget)
			{
				m_Target = EditorUserBuildSettings.activeBuildTarget;
				m_HasTarget = true;
			}
			Reload(AssetchelSettings.Find());
		}

		void Reload(AssetchelSettings settings)
		{
			m_Builds = Array.Empty<AssetchelBuildRecord>();
			m_Output = null;
			m_Message = null;
			if (settings == null || settings.BuildSets.Length == 0)
			{
				return;
			}
			m_Set = Mathf.Clamp(m_Set, 0, settings.BuildSets.Length - 1);
			m_Output = AssetchelBuilder.OutputFor(settings, settings.BuildSets[m_Set], m_Target);
			try
			{
				m_Builds = AssetchelBuilder.ReadBuilds(m_Output);
			}
			catch (Exception error)
			{
				m_Message = error.Message;
			}
		}

		/// <summary>出力先を変えたあとは、描きかけの並びが合わなくなるので、描き直す。</summary>
		void Run(AssetchelSettings settings, Action action)
		{
			try
			{
				action();
				Reload(settings);
			}
			catch (Exception error)
			{
				Reload(settings);
				m_Message = error.Message;
			}
			GUIUtility.ExitGUI();
		}

		void OnGUI()
		{
			var settings = AssetchelSettings.Find();
			if (settings == null)
			{
				EditorGUILayout.HelpBox("AssetchelSettings not found. Create one from Assets/Create/Assetchel/Settings.", MessageType.Info);
				return;
			}
			if (settings.BuildSets.Length == 0)
			{
				EditorGUILayout.HelpBox("No build sets in AssetchelSettings.", MessageType.Info);
				return;
			}

			using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
			{
				EditorGUI.BeginChangeCheck();
				m_Set = EditorGUILayout.Popup(Mathf.Clamp(m_Set, 0, settings.BuildSets.Length - 1), settings.BuildSets, EditorStyles.toolbarPopup, GUILayout.Width(140));
				m_Target = (BuildTarget)EditorGUILayout.EnumPopup(m_Target, EditorStyles.toolbarPopup, GUILayout.Width(180));
				if (EditorGUI.EndChangeCheck())
				{
					Reload(settings);
				}
				GUILayout.FlexibleSpace();
				if (GUILayout.Button("Reload", EditorStyles.toolbarButton))
				{
					Reload(settings);
				}
				using (new EditorGUI.DisabledScope(m_Builds.Length == 0))
				{
					if (GUILayout.Button($"Compact (keep {settings.HistoryCount} + current)", EditorStyles.toolbarButton))
					{
						Run(settings, () => AssetchelBuilder.Compact(m_Output, settings.HistoryCount));
					}
					if (GUILayout.Button("Export Current...", EditorStyles.toolbarButton))
					{
						var destination = EditorUtility.SaveFolderPanel("Export the current build", Application.streamingAssetsPath, "");
						if (!string.IsNullOrEmpty(destination))
						{
							Run(settings, () =>
							{
								AssetchelBuilder.ExportCurrent(m_Output, destination);
								AssetDatabase.Refresh();
							});
						}
					}
				}
			}

			EditorGUILayout.LabelField(m_Output, EditorStyles.miniLabel);
			if (m_Message != null)
			{
				EditorGUILayout.HelpBox(m_Message, MessageType.Error);
			}
			if (m_Builds.Length == 0)
			{
				EditorGUILayout.HelpBox("No builds in this folder.", MessageType.Info);
				return;
			}

			m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
			for (var i = m_Builds.Length - 1; i >= 0; i--)
			{
				var build = m_Builds[i];
				using (new EditorGUILayout.HorizontalScope())
				{
					var current = i == m_Builds.Length - 1;
					EditorGUILayout.LabelField(build.Id + (current ? "  (current)" : ""), current ? EditorStyles.boldLabel : EditorStyles.label, GUILayout.Width(200));
					EditorGUILayout.LabelField(string.Join("  ", build.Versions.Select(pair => pair.Key + "=" + pair.Value.Substring(0, Math.Min(8, pair.Value.Length)))));
					using (new EditorGUI.DisabledScope(m_Builds.Length == 1))
					{
						var message = current && i > 0
							? $"Remove {build.Id} and go back to {m_Builds[i - 1].Id}?"
							: $"Remove {build.Id}?";
						if (GUILayout.Button("Remove", GUILayout.Width(70))
							&& EditorUtility.DisplayDialog("Remove the build", message + "\nFiles used only by this build are deleted.", "Remove", "Cancel"))
						{
							Run(settings, () => AssetchelBuilder.RemoveBuild(m_Output, build.Id));
						}
					}
				}
			}
			EditorGUILayout.EndScrollView();
		}
	}
}