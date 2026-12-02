using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;

namespace Assetchel.Editor
{
	internal sealed class EditorEntry
	{
		public string Key;
		public string Guid;
		public string Package;
		public string[] Variants;

		/// <summary>焼いた目録にしか無ければ null。</summary>
		public string ProjectPath;

		/// <summary>焼いた目録のものは null で、型の名前だけを持つ。</summary>
		public Type Type;
		public string TypeName;
	}

	/// <summary>
	/// 依存は辿らないので、費用は規則が当たる範囲に比例する。全部のセットを合わせて持ち、ビルドセットで分けた同じキーは
	/// 両方を持つ。そのときは規則のフォルダーの名前の順で先のものを引く。
	/// </summary>
	internal sealed class AssetchelEditorIndex
	{
		readonly Dictionary<string, List<PlannedAsset>> m_ProjectByKey = new Dictionary<string, List<PlannedAsset>>(StringComparer.Ordinal);
		readonly Dictionary<string, PlannedAsset> m_ProjectByGuid = new Dictionary<string, PlannedAsset>(StringComparer.Ordinal);
		readonly CatalogRegistry m_Built;
		List<EditorEntry> m_Entries;
		Dictionary<string, EditorEntry> m_EntriesByGuid;
		HashSet<string> m_Keys;

		AssetchelEditorIndex(CatalogRegistry built)
		{
			m_Built = built;
		}

		public static AssetchelEditorIndex Create(AssetchelSettings settings, CatalogRegistry built)
		{
			if (settings == null)
			{
				throw new InvalidOperationException("AssetchelSettings not found. Create one from Assets/Create/Assetchel/Settings.");
			}
			var index = new AssetchelEditorIndex(built);
			var plan = AssetchelBuildPlan.CreateExplicit(settings, null);
			foreach (var asset in plan.Explicit.Concat(plan.Resources).Where(a => a.Key != null))
			{
				if (!index.m_ProjectByKey.TryGetValue(asset.Key, out var list))
				{
					index.m_ProjectByKey[asset.Key] = list = new List<PlannedAsset>();
				}
				list.Add(asset);
				index.m_ProjectByGuid[AssetDatabase.AssetPathToGUID(asset.Path)] = asset;
			}
			return index;
		}

		public bool TryGetProject(string key, Dictionary<string, string> variants, out PlannedAsset asset)
		{
			asset = null;
			return m_ProjectByKey.TryGetValue(key, out var candidates)
				&& (asset = CatalogRegistry.Select(candidates, variants, a => a.Variants)) != null;
		}

		/// <summary>プロジェクトの規則で、Resources から読むキーか。読み分けのどれか 1 つでも Resources なら true。</summary>
		public bool IsResources(string key)
		{
			return !string.IsNullOrEmpty(key) && m_ProjectByKey.TryGetValue(key, out var assets) && assets.Any(a => a.ResourcePath != null);
		}

		public bool TryGetKey(string guid, out string key)
		{
			key = null;
			if (string.IsNullOrEmpty(guid))
			{
				return false;
			}
			if (m_ProjectByGuid.TryGetValue(guid, out var asset))
			{
				key = asset.Key;
				return true;
			}
			return m_Built != null && m_Built.TryGetKeyByGuid(guid, out key);
		}

		public IReadOnlyList<EditorEntry> Entries
		{
			get
			{
				CollectEntries();
				return m_Entries;
			}
		}

		public bool TryGetEntry(string guid, out EditorEntry entry)
		{
			entry = null;
			CollectEntries();
			return !string.IsNullOrEmpty(guid) && m_EntriesByGuid.TryGetValue(guid, out entry);
		}

		public bool HasKey(string key)
		{
			CollectEntries();
			return !string.IsNullOrEmpty(key) && m_Keys.Contains(key);
		}

		public bool TryGetBuiltOnly(string key, out EditorEntry entry)
		{
			CollectEntries();
			entry = m_Entries.FirstOrDefault(e => e.Key == key && e.ProjectPath == null);
			return entry != null && !m_ProjectByKey.ContainsKey(key);
		}

		void CollectEntries()
		{
			if (m_Entries != null)
			{
				return;
			}
			m_Entries = new List<EditorEntry>();
			m_EntriesByGuid = new Dictionary<string, EditorEntry>(StringComparer.Ordinal);
			m_Keys = new HashSet<string>(StringComparer.Ordinal);
			foreach (var pair in m_ProjectByGuid)
			{
				var asset = pair.Value;
				var type = AssetDatabase.GetMainAssetTypeAtPath(asset.Path);
				Add(new EditorEntry
				{
					Key = asset.Key,
					Guid = pair.Key,
					Package = asset.ResourcePath != null ? AssetchelBuildPlan.ResourcesPackage : asset.Rule.Data.Package,
					Variants = asset.Variants,
					ProjectPath = asset.Path,
					Type = type,
					TypeName = type?.Name,
				});
			}
			if (m_Built != null)
			{
				foreach (var package in m_Built.Packages)
				{
					foreach (var entry in package.Entries)
					{
						if (string.IsNullOrEmpty(entry.Guid) || m_EntriesByGuid.ContainsKey(entry.Guid))
						{
							continue;
						}
						Add(new EditorEntry
						{
							Key = entry.Key,
							Guid = entry.Guid,
							Package = package.Name,
							Variants = entry.Variants ?? Array.Empty<string>(),
							TypeName = entry.Type,
						});
					}
				}
			}
			m_Entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

			void Add(EditorEntry entry)
			{
				m_Entries.Add(entry);
				m_EntriesByGuid[entry.Guid] = entry;
				m_Keys.Add(entry.Key);
			}
		}
	}
}