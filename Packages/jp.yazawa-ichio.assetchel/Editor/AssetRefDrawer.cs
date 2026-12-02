using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>エントリが多くても選べるよう、メニューではなく検索できる窓で選ばせる。</summary>
	[CustomPropertyDrawer(typeof(AssetRef<>))]
	[CustomPropertyDrawer(typeof(SceneRef))]
	internal sealed class AssetRefDrawer : PropertyDrawer
	{
		const float ButtonWidth = 20;
		const float FixWidth = 48;

		enum Problem
		{
			None,
			NoIndex,
			NotEntry,
			StaleKey,
			MissingKey,
			NotResources,
		}

		/// <summary>フィールドに <see cref="AssetchelResourcesAttribute"/> が付いているか。</summary>
		bool ResourcesOnly => fieldInfo != null && fieldInfo.IsDefined(typeof(AssetchelResourcesAttribute), true);

		public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
		{
			var line = EditorGUIUtility.singleLineHeight;
			return Check(property, ResourcesOnly, out _) != Problem.None ? line * 2 + EditorGUIUtility.standardVerticalSpacing : line;
		}

		public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
		{
			var keyProperty = property.FindPropertyRelative("m_Key");
			var guidProperty = property.FindPropertyRelative("m_EditorGuid");
			var type = AssetType();
			var line = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
			var field = new Rect(line.x, line.y, line.width - ButtonWidth - 2, line.height);
			var button = new Rect(line.xMax - ButtonWidth, line.y, ButtonWidth, line.height);

			EditorGUI.BeginProperty(position, label, property);
			var guid = guidProperty.stringValue;
			var path = string.IsNullOrEmpty(guid) ? null : AssetDatabase.GUIDToAssetPath(guid);
			var current = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath(path, type);
			var index = TryIndex(out var error);
			if (current == null && index != null && index.TryGetBuiltOnly(keyProperty.stringValue, out var built))
			{
				var content = EditorGUI.PrefixLabel(field, label);
				using (new EditorGUI.DisabledScope(true))
				{
					EditorGUI.TextField(content, $"{built.Key} (built: {built.Package})");
				}
			}
			else
			{
				EditorGUI.BeginChangeCheck();
				var selected = EditorGUI.ObjectField(field, label, current, type, false);
				if (EditorGUI.EndChangeCheck())
				{
					if (selected != null && index == null)
					{
						// キーを決められないまま GUID だけを書くと、実行時に読めない参照が黙って残る
						Debug.LogError("Assetchel: the reference was not changed because the key cannot be resolved without the index: " + error);
					}
					else
					{
						var selectedGuid = selected == null ? "" : AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(selected));
						guidProperty.stringValue = selectedGuid;
						keyProperty.stringValue = index != null && index.TryGetKey(selectedGuid, out var key) ? key : "";
					}
				}
			}
			if (GUI.Button(button, "▾", EditorStyles.miniButton))
			{
				ShowDropdown(button, keyProperty, guidProperty, type, index, error);
			}

			var problem = Check(property, ResourcesOnly, out var message);
			if (problem != Problem.None)
			{
				var box = EditorGUI.IndentedRect(new Rect(position.x, line.yMax + EditorGUIUtility.standardVerticalSpacing, position.width, line.height));
				if (problem == Problem.StaleKey)
				{
					var fix = new Rect(box.xMax - FixWidth, box.y, FixWidth, box.height);
					box.width -= FixWidth + 2;
					if (GUI.Button(fix, "Fix") && index != null && index.TryGetKey(guidProperty.stringValue, out var key))
					{
						keyProperty.stringValue = key;
					}
				}
				EditorGUI.HelpBox(box, message, problem == Problem.NoIndex ? MessageType.Error : MessageType.Warning);
			}
			EditorGUI.EndProperty();
		}

		static Problem Check(SerializedProperty property, bool resourcesOnly, out string message)
		{
			message = null;
			// 値が空でも出す。索引が無いと、ドラッグで選んでもキーを書けない
			var index = TryIndex(out var error);
			if (index == null)
			{
				message = "Assetchel index error: " + error;
				return Problem.NoIndex;
			}
			var key = property.FindPropertyRelative("m_Key").stringValue;
			var guid = property.FindPropertyRelative("m_EditorGuid").stringValue;
			if (string.IsNullOrEmpty(key) && string.IsNullOrEmpty(guid))
			{
				return Problem.None;
			}
			if (!string.IsNullOrEmpty(guid))
			{
				if (!index.TryGetKey(guid, out var current))
				{
					message = "Not a public entry. No keyed rule covers this asset, so it cannot be loaded at runtime.";
					return Problem.NotEntry;
				}
				if (current != key)
				{
					message = $"The key changed: '{key}' -> '{current}'.";
					return Problem.StaleKey;
				}
				return CheckResources(index, key, resourcesOnly, out message);
			}
			if (!index.HasKey(key))
			{
				message = $"Key not found: '{key}'.";
				return Problem.MissingKey;
			}
			return CheckResources(index, key, resourcesOnly, out message);
		}

		static Problem CheckResources(AssetchelEditorIndex index, string key, bool resourcesOnly, out string message)
		{
			message = null;
			if (!resourcesOnly || index.IsResources(key))
			{
				return Problem.None;
			}
			message = "Not a Resources entry. This field is marked [AssetchelResources], so it may be loaded before the bundles are ready.";
			return Problem.NotResources;
		}

		Type AssetType()
		{
			var type = fieldInfo.FieldType;
			if (type.IsArray)
			{
				type = type.GetElementType();
			}
			else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
			{
				type = type.GetGenericArguments()[0];
			}
			return type == typeof(SceneRef) ? typeof(SceneAsset) : type.GetGenericArguments()[0];
		}

		static readonly AdvancedDropdownState s_DropdownState = new AdvancedDropdownState();

		static void ShowDropdown(Rect button, SerializedProperty key, SerializedProperty guid, Type type, AssetchelEditorIndex index, string error)
		{
			var entries = index != null ? Candidates(index.Entries, type) : new List<EditorEntry>();
			var dropdown = new EntryDropdown(s_DropdownState, entries, index == null ? error ?? "No index" : null,
				entry => Assign(key, guid, entry?.Key ?? "", entry?.Guid ?? ""));
			dropdown.Show(button);
		}

		internal static List<EditorEntry> Candidates(IEnumerable<EditorEntry> entries, Type type)
		{
			var names = TypeNames(type);
			return entries.Where(entry => Accepts(entry, type, names)).ToList();
		}

		/// <summary>Sprite として取り込んだテクスチャは、主アセットが Texture2D で Sprite はサブアセットにある。</summary>
		static bool Accepts(EditorEntry entry, Type type, HashSet<string> names)
		{
			if (entry.Type != null)
			{
				return type.IsAssignableFrom(entry.Type) || type == typeof(Sprite) && entry.Type == typeof(Texture2D) && HasSprite(entry.ProjectPath);
			}
			// 焼いた目録には主アセットの型名しか無く、Sprite を含むかは分からないので候補に出す。違えば読むときに失敗する
			return names.Contains(entry.TypeName ?? "") || type == typeof(Sprite) && entry.TypeName == nameof(Texture2D);
		}

		static bool HasSprite(string path)
		{
			return !string.IsNullOrEmpty(path) && AssetDatabase.LoadAllAssetRepresentationsAtPath(path).Any(asset => asset is Sprite);
		}

		/// <summary>葉にはキー全体を出す。検索がキー全体に当たるように。</summary>
		sealed class EntryDropdown : AdvancedDropdown
		{
			readonly List<EditorEntry> m_Entries;
			readonly string m_Error;
			readonly Action<EditorEntry> m_Selected;

			public EntryDropdown(AdvancedDropdownState state, List<EditorEntry> entries, string error, Action<EditorEntry> selected)
				: base(state)
			{
				m_Entries = entries;
				m_Error = error;
				m_Selected = selected;
				minimumSize = new Vector2(320, 400);
			}

			protected override AdvancedDropdownItem BuildRoot()
			{
				var root = new AdvancedDropdownItem("Assetchel entries");
				root.AddChild(new EntryItem("None", null));
				if (m_Error != null)
				{
					root.AddChild(new AdvancedDropdownItem(m_Error) { enabled = false });
					return root;
				}
				var folders = new Dictionary<string, AdvancedDropdownItem>(StringComparer.Ordinal);
				foreach (var entry in m_Entries)
				{
					var parent = root;
					var slash = entry.Key.LastIndexOf('/');
					if (slash > 0)
					{
						parent = Folder(root, folders, entry.Key.Substring(0, slash));
					}
					var text = entry.Key;
					if (entry.Variants.Length > 0)
					{
						text += " [" + string.Join(",", entry.Variants) + "]";
					}
					if (entry.ProjectPath == null)
					{
						text += " (built: " + entry.Package + ")";
					}
					else if (entry.Package == AssetchelBuildPlan.ResourcesPackage)
					{
						text += " (resources)";
					}
					parent.AddChild(new EntryItem(text, entry));
				}
				return root;
			}

			static AdvancedDropdownItem Folder(AdvancedDropdownItem root, Dictionary<string, AdvancedDropdownItem> folders, string path)
			{
				if (folders.TryGetValue(path, out var folder))
				{
					return folder;
				}
				var slash = path.LastIndexOf('/');
				var parent = slash > 0 ? Folder(root, folders, path.Substring(0, slash)) : root;
				folder = new AdvancedDropdownItem(slash > 0 ? path.Substring(slash + 1) : path);
				parent.AddChild(folder);
				folders.Add(path, folder);
				return folder;
			}

			protected override void ItemSelected(AdvancedDropdownItem item)
			{
				if (item is EntryItem entry)
				{
					m_Selected(entry.Entry);
				}
			}
		}

		sealed class EntryItem : AdvancedDropdownItem
		{
			public readonly EditorEntry Entry;

			public EntryItem(string name, EditorEntry entry)
				: base(name)
			{
				Entry = entry;
			}
		}

		static void Assign(SerializedProperty key, SerializedProperty guid, string keyValue, string guidValue)
		{
			key.serializedObject.Update();
			key.stringValue = keyValue;
			guid.stringValue = guidValue;
			key.serializedObject.ApplyModifiedProperties();
		}

		/// <summary>焼いた目録の型の名前は短い名前なので、派生型の名前も合わせて比べる。</summary>
		static HashSet<string> TypeNames(Type type)
		{
			var names = new HashSet<string>(StringComparer.Ordinal) { type.Name };
			foreach (var derived in TypeCache.GetTypesDerivedFrom(type))
			{
				names.Add(derived.Name);
			}
			return names;
		}

		static AssetchelEditorIndex TryIndex(out string error)
		{
			error = null;
			try
			{
				return AssetchelEditor.Index;
			}
			catch (Exception exception)
			{
				error = exception.Message;
				return null;
			}
		}
	}
}