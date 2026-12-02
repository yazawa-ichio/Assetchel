using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>
	/// 焼かずに計画から作るので、自動バンドルのパッケージは焼いた結果（出力先の <c>layout.txt</c>）と細部で違うことがある。
	/// </summary>
	internal sealed class AssetchelLayoutWindow : EditorWindow
	{
		internal sealed class Row
		{
			public string Asset;
			public string Rule;
			public string Bundle;
			public string Package;
			public string Key;
		}

		const float RowHeight = 18;
		static readonly string[] s_Headers = { "Asset", "Rule", "Bundle", "Package", "Key" };

		[SerializeField]
		int m_Set;

		[SerializeField]
		string m_Filter = "";

		List<Row> m_Rows = new List<Row>();
		List<Row> m_Shown = new List<Row>();
		string m_Message;
		Vector2 m_Scroll;

		[MenuItem("Window/Assetchel/Layout")]
		static void Open()
		{
			GetWindow<AssetchelLayoutWindow>("Assetchel Layout");
		}

		internal static List<Row> Collect(AssetchelSettings settings, string set, out string problem)
		{
			problem = null;
			var plan = AssetchelBuildPlan.Create(settings, set);
			try
			{
				var dependencies = plan.EstimateBundleDependencies();
				AssetchelBuilder.AssignPackages(plan, name => dependencies[name], AssetchelBuilder.PackageGraph.From(settings));
			}
			catch (InvalidOperationException error)
			{
				problem = error.Message;
			}

			var rows = new List<Row>();
			foreach (var asset in plan.Explicit.OrderBy(a => a.Path, StringComparer.Ordinal))
			{
				rows.Add(new Row
				{
					Asset = asset.Path,
					Rule = asset.Rule.Folder + (asset.Rule.Origin == AssetchelBuildPlan.SettingsOrigin ? "" : " (rule asset)"),
					Bundle = asset.Bundle,
					Package = plan.Bundles[asset.Bundle].Package ?? "?",
					Key = asset.Key == null ? "" : asset.Key + (asset.Variants.Length > 0 ? " [" + string.Join(",", asset.Variants) + "]" : ""),
				});
			}
			foreach (var pair in plan.Dependencies.OrderBy(p => p.Key, StringComparer.Ordinal))
			{
				rows.Add(new Row
				{
					Asset = pair.Key,
					Rule = "(dependency)",
					Bundle = pair.Value,
					Package = plan.Bundles[pair.Value].Package ?? "?",
					Key = "",
				});
			}
			foreach (var asset in plan.Resources.OrderBy(a => a.Path, StringComparer.Ordinal))
			{
				rows.Add(new Row
				{
					Asset = asset.Path,
					Rule = asset.Rule.Folder + (asset.Rule.Origin == AssetchelBuildPlan.SettingsOrigin ? "" : " (rule asset)"),
					Bundle = "",
					Package = AssetchelBuildPlan.ResourcesPackage,
					Key = asset.Key == null ? "" : asset.Key + (asset.Variants.Length > 0 ? " [" + string.Join(",", asset.Variants) + "]" : ""),
				});
			}
			if (plan.Warnings.Count > 0)
			{
				problem = string.Join("\n", (problem == null ? Array.Empty<string>() : new[] { problem }).Concat(plan.Warnings));
			}
			return rows;
		}

		void OnGUI()
		{
			var settings = AssetchelSettings.Find();
			if (settings == null)
			{
				EditorGUILayout.HelpBox("AssetchelSettings not found. Create one from Assets/Create/Assetchel/Settings.", MessageType.Info);
				return;
			}

			using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
			{
				m_Set = Mathf.Clamp(m_Set, 0, Math.Max(0, settings.BuildSets.Length - 1));
				m_Set = EditorGUILayout.Popup(m_Set, settings.BuildSets, EditorStyles.toolbarPopup, GUILayout.Width(120));
				if (GUILayout.Button("Plan", EditorStyles.toolbarButton, GUILayout.Width(80)) && settings.BuildSets.Length > 0)
				{
					Refresh(settings, settings.BuildSets[m_Set]);
				}
				GUILayout.FlexibleSpace();
				EditorGUI.BeginChangeCheck();
				m_Filter = EditorGUILayout.TextField(m_Filter, EditorStyles.toolbarSearchField, GUILayout.Width(240));
				if (EditorGUI.EndChangeCheck())
				{
					ApplyFilter();
				}
			}
			if (!string.IsNullOrEmpty(m_Message))
			{
				EditorGUILayout.HelpBox(m_Message, MessageType.Warning);
			}
			EditorGUILayout.LabelField($"{m_Shown.Count} / {m_Rows.Count}");

			var widths = ColumnWidths();
			DrawRow(GUILayoutUtility.GetRect(position.width, RowHeight), widths, s_Headers, EditorStyles.boldLabel);

			// 件数が多いので、見えている行だけを描く
			var view = GUILayoutUtility.GetRect(0, 0, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
			var content = new Rect(0, 0, view.width - 16, m_Shown.Count * RowHeight);
			m_Scroll = GUI.BeginScrollView(view, m_Scroll, content);
			var first = Mathf.Max(0, (int)(m_Scroll.y / RowHeight));
			var last = Mathf.Min(m_Shown.Count, first + (int)(view.height / RowHeight) + 2);
			for (var i = first; i < last; i++)
			{
				var row = m_Shown[i];
				var rect = new Rect(0, i * RowHeight, content.width, RowHeight);
				if (Event.current.type == EventType.MouseDown && Event.current.clickCount == 2 && rect.Contains(Event.current.mousePosition))
				{
					EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(row.Asset));
				}
				DrawRow(rect, widths, new[] { row.Asset, row.Rule, row.Bundle, row.Package, row.Key }, EditorStyles.label);
			}
			GUI.EndScrollView();
		}

		void Refresh(AssetchelSettings settings, string set)
		{
			try
			{
				m_Rows = Collect(settings, set, out m_Message);
			}
			catch (Exception error)
			{
				m_Rows = new List<Row>();
				m_Message = error.Message;
			}
			ApplyFilter();
		}

		void ApplyFilter()
		{
			m_Shown = string.IsNullOrEmpty(m_Filter)
				? m_Rows
				: m_Rows.Where(r => Contains(r.Asset) || Contains(r.Bundle) || Contains(r.Key) || Contains(r.Package)).ToList();

			bool Contains(string text) => text.IndexOf(m_Filter, StringComparison.OrdinalIgnoreCase) >= 0;
		}

		float[] ColumnWidths()
		{
			var width = position.width - 20;
			return new[] { width * 0.36f, width * 0.2f, width * 0.2f, width * 0.08f, width * 0.16f };
		}

		static void DrawRow(Rect rect, float[] widths, string[] cells, GUIStyle style)
		{
			var x = rect.x;
			for (var i = 0; i < cells.Length; i++)
			{
				GUI.Label(new Rect(x, rect.y, widths[i] - 4, rect.height), cells[i], style);
				x += widths[i];
			}
		}
	}
}