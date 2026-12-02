using System;
using System.Collections.Generic;
using UnityEngine;

namespace Assetchel
{
	// 一覧の JSON の形式は Documentation~/catalog-format.md

	/// <summary>Resources から読むアセットの一覧。Player のビルドの前に作って Resources に置く。</summary>
	[Serializable]
	internal sealed class ResourceListData
	{
		public const int CurrentFormat = 1;

		public int Format;
		public ResourceEntryData[] Entries = Array.Empty<ResourceEntryData>();

		public static ResourceListData Parse(string text)
		{
			var data = JsonUtility.FromJson<ResourceListData>(text);
			if (data == null)
			{
				throw new FormatException("Cannot parse the Resources list");
			}
			if (data.Format != CurrentFormat)
			{
				throw new FormatException($"Unsupported Resources list format {data.Format} (expected {CurrentFormat})");
			}
			return data;
		}
	}

	[Serializable]
	internal sealed class ResourceEntryData
	{
		public string Key;
		public string Guid;

		/// <summary>Resources からのパス。拡張子は付けない。</summary>
		public string Path;

		/// <summary>主アセットの型名（名前空間を含まない短い名前）。</summary>
		public string Type;
		public string[] Variants = Array.Empty<string>();
	}

	/// <summary>キーから Resources のパスを引く表。読み分けの選び方は目録と同じ。</summary>
	internal sealed class ResourceRegistry
	{
		/// <summary>一覧を置く Resources からのパス。</summary>
		public const string ListPath = "assetchel_resources";

		static readonly Func<ResourceEntryData, string[]> s_Variants = e => e.Variants ?? Array.Empty<string>();

		readonly Dictionary<string, List<ResourceEntryData>> m_Entries = new Dictionary<string, List<ResourceEntryData>>(StringComparer.Ordinal);

		public static readonly ResourceRegistry Empty = new ResourceRegistry(new ResourceListData());

		public ResourceRegistry(ResourceListData data)
		{
			foreach (var entry in data.Entries ?? Array.Empty<ResourceEntryData>())
			{
				if (string.IsNullOrEmpty(entry.Key))
				{
					continue;
				}
				if (!m_Entries.TryGetValue(entry.Key, out var list))
				{
					m_Entries[entry.Key] = list = new List<ResourceEntryData>();
				}
				list.Add(entry);
			}
		}

		public int Count => m_Entries.Count;

		public bool Contains(string key) => key != null && m_Entries.ContainsKey(key);

		public bool TryResolve(string key, Dictionary<string, string> variants, out ResourceEntryData entry)
		{
			entry = null;
			return key != null && m_Entries.TryGetValue(key, out var candidates)
				&& (entry = CatalogRegistry.Select(candidates, variants, s_Variants)) != null;
		}

		/// <summary>Player では Resources の一覧を読む。無ければ空（Resources の規則が無いプロジェクト）。</summary>
		public static ResourceRegistry LoadFromResources()
		{
			var asset = Resources.Load<TextAsset>(ListPath);
			if (asset == null)
			{
				return Empty;
			}
			try
			{
				return new ResourceRegistry(ResourceListData.Parse(asset.text));
			}
			finally
			{
				Resources.UnloadAsset(asset);
			}
		}
	}
}