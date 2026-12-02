using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Assetchel.Logger;
using UnityEngine;

namespace Assetchel
{
	// 目録の JSON の形式は Documentation~/catalog-format.md

	[Serializable]
	internal sealed class CatalogData
	{
		public const int CurrentFormat = 3;

		public int Format;
		public string Package;
		public string Set;
		public string UnityVersion;
		public BundleData[] Bundles = Array.Empty<BundleData>();
		public DependencySetData[] DependencySets = Array.Empty<DependencySetData>();
		public EntryData[] Entries = Array.Empty<EntryData>();
		public RawData[] Raws = Array.Empty<RawData>();
		public DependencyData[] DependsOn = Array.Empty<DependencyData>();

		public const string BundleExtension = ".bundle";

		/// <summary>ビルドが書くときと、実行時に引くときで同じものを使う。</summary>
		public static string FileNameOf(string name, string hash, string extension)
		{
			return name + "_" + hash + extension;
		}

		public static CatalogData Parse(string text)
		{
			var data = JsonUtility.FromJson<CatalogData>(text);
			if (data == null || string.IsNullOrEmpty(data.Package))
			{
				throw new FormatException("Cannot parse the catalog");
			}
			if (data.Format != CurrentFormat)
			{
				throw new FormatException($"Unsupported catalog format {data.Format} (expected {CurrentFormat})");
			}
			return data;
		}
	}

	[Serializable]
	internal sealed class BundleData
	{
		public string Name;
		public string Hash;
		public long Bytes;

		/// <summary><see cref="CatalogData.DependencySets"/> の番号。依存が無ければ -1。</summary>
		public int DependencySet = -1;

		public bool Scene;
		public bool Encrypted;

		public uint Crc;
	}

	/// <summary>
	/// 番号は <see cref="CatalogData.Bundles"/> の添字で、その数から先は <see cref="CatalogData.DependsOn"/> のバンドルを並びのとおりに続けて数える。
	/// </summary>
	[Serializable]
	internal sealed class DependencySetData
	{
		public int[] Bundles = Array.Empty<int>();
	}

	[Serializable]
	internal sealed class EntryData
	{
		public string Key;
		public string Guid;
		public string AssetName;
		public string Type;

		/// <summary><see cref="DependencySetData"/> と同じ数え方。</summary>
		public int Bundle;
		public string[] Variants = Array.Empty<string>();
	}

	[Serializable]
	internal sealed class RawData
	{
		public string Key;
		public string FileName;
		public string Hash;
		public long Bytes;
		public bool Encrypted;
		public string[] Variants = Array.Empty<string>();
	}

	[Serializable]
	internal sealed class DependencyData
	{
		public string Package;
		public BundleRefData[] Bundles = Array.Empty<BundleRefData>();
	}

	[Serializable]
	internal sealed class BundleRefData
	{
		public string Name;
		public string Hash;
	}

	internal sealed class BundleInfo
	{
		public int Index;
		public string Name;
		/// <summary>目録には書かず、名前とハッシュから使うたびに作る。</summary>
		public string FileName => CatalogData.FileNameOf(Name, Hash, CatalogData.BundleExtension);
		public string Hash;
		public long Bytes;
		public bool Scene;
		public bool Encrypted;
		public uint Crc;
		public string Package;

		/// <summary>自分は含まない。同じ依存の組を持つバンドルで共有する。</summary>
		public BundleInfo[] Dependencies;

		/// <summary>先頭は自分。読み込みのたびに配列を作らないよう、初めて使うときに作って持つ。</summary>
		public BundleState[] States;
	}

	internal sealed class EntryInfo
	{
		public string Key;

#if UNITY_EDITOR
		public string Guid;
#endif

		/// <summary>Editor ではアセットのパスとしても使う。</summary>
		public string AssetName;

		/// <summary>表示用。</summary>
		public string Type;

		public BundleInfo Bundle;
		public string[] Variants;
		public string Package;
	}

	internal sealed class RawInfo
	{
		public string Key;
		public string FileName;
		public string Hash;
		public long Bytes;
		public bool Encrypted;
		public string[] Variants;
		public string Package;
	}

	internal sealed class PackageInfo
	{
		public string Name;
		public string CatalogHash;

		/// <summary>読んだ目録は表を作った後に手放すので、要るものだけを持つ。</summary>
		public DependencyData[] DependsOn;

		public readonly List<BundleInfo> Bundles = new List<BundleInfo>();
		public readonly List<EntryInfo> Entries = new List<EntryInfo>();
		public readonly List<RawInfo> Raws = new List<RawInfo>();
	}

	/// <summary>依存するパッケージのバンドルが、表のものと名前かハッシュで合わない。片方の目録が古い。</summary>
	internal sealed class DependencyMismatchException : InvalidOperationException
	{
		public DependencyMismatchException(string message)
			: base(message)
		{
		}
	}

	/// <summary>表に足す前のパッケージ。<see cref="CatalogRegistry.Prepare"/> で作り、<see cref="CatalogRegistry.Commit"/> で足す。</summary>
	internal sealed class PreparedPackage
	{
		public PackageInfo Package;
		public readonly Dictionary<string, BundleInfo> BundlesByName = new Dictionary<string, BundleInfo>(StringComparer.Ordinal);
		public readonly Dictionary<string, List<EntryInfo>> Entries = new Dictionary<string, List<EntryInfo>>(StringComparer.Ordinal);
		public readonly Dictionary<string, List<RawInfo>> Raws = new Dictionary<string, List<RawInfo>>(StringComparer.Ordinal);

		/// <summary>ほかのパッケージのバンドルの仮のもの。目録の番号の順。</summary>
		public readonly List<BundleInfo> External = new List<BundleInfo>();

		public readonly List<BundleInfo[]> SetsWithExternal = new List<BundleInfo[]>();
		public readonly List<EntryInfo> EntriesWithExternal = new List<EntryInfo>();
		public bool Committed;
	}

	/// <summary>
	/// 依存はビルド時に平らに展開してあるので、ここでは名前を引き当てるだけで辿らない。
	/// </summary>
	internal sealed class CatalogRegistry
	{
		readonly List<BundleInfo> m_Bundles = new List<BundleInfo>();
		readonly Dictionary<string, BundleInfo> m_BundlesByName = new Dictionary<string, BundleInfo>(StringComparer.Ordinal);
		readonly Dictionary<string, List<EntryInfo>> m_Entries = new Dictionary<string, List<EntryInfo>>(StringComparer.Ordinal);
#if UNITY_EDITOR
		readonly Dictionary<string, EntryInfo> m_EntriesByGuid = new Dictionary<string, EntryInfo>(StringComparer.Ordinal);
#endif
		readonly Dictionary<string, List<RawInfo>> m_Raws = new Dictionary<string, List<RawInfo>>(StringComparer.Ordinal);
		readonly Dictionary<string, PackageInfo> m_Packages = new Dictionary<string, PackageInfo>(StringComparer.Ordinal);

		public IReadOnlyList<BundleInfo> Bundles => m_Bundles;
		public IEnumerable<PackageInfo> Packages => m_Packages.Values;

		/// <summary>目録が使えないキー（Resources から読むもの）。null なら無し。</summary>
		public ResourceRegistry Reserved { get; set; }

		void RequireNotReserved(string key)
		{
			if (Reserved != null && Reserved.Contains(key))
			{
				throw new InvalidOperationException($"Key conflicts with a Resources key: {key}");
			}
		}

		public bool TryGetPackage(string name, out PackageInfo package)
		{
			return m_Packages.TryGetValue(name, out package);
		}

		public bool TryGetBundle(string name, out BundleInfo bundle)
		{
			return m_BundlesByName.TryGetValue(name, out bundle);
		}

		public PackageInfo Add(CatalogData data, string catalogHash)
		{
			return Commit(Prepare(data, catalogHash));
		}

		/// <summary>
		/// 表を読まないので、どのスレッドで呼んでもよい。ほかのパッケージとの検査は <see cref="Commit"/> で行う。
		/// </summary>
		public static PreparedPackage Prepare(CatalogData data, string catalogHash)
		{
			var package = new PackageInfo
			{
				Name = data.Package,
				CatalogHash = catalogHash,
				DependsOn = data.DependsOn ?? Array.Empty<DependencyData>(),
			};
			var prepared = new PreparedPackage { Package = package };
			foreach (var source in data.Bundles)
			{
				var bundle = new BundleInfo
				{
					Name = source.Name,
					Hash = source.Hash,
					Bytes = source.Bytes,
					Scene = source.Scene,
					Encrypted = source.Encrypted,
					Crc = source.Crc,
					Package = data.Package,
				};
				if (!prepared.BundlesByName.TryAdd(bundle.Name, bundle))
				{
					throw new InvalidOperationException($"Bundle name is duplicated in the catalog: {bundle.Name}");
				}
				package.Bundles.Add(bundle);
			}
			// ほかのパッケージのバンドルは、名前と使うハッシュだけの仮のものを置き、Commit で表のものに差し替える
			foreach (var dependency in package.DependsOn)
			{
				foreach (var used in dependency.Bundles)
				{
					prepared.External.Add(new BundleInfo { Name = used.Name, Hash = used.Hash, Package = dependency.Package });
				}
			}
			bool TryResolve(int number, out BundleInfo bundle)
			{
				var index = number - package.Bundles.Count;
				bundle = number >= 0 && number < package.Bundles.Count ? package.Bundles[number]
					: index >= 0 && index < prepared.External.Count ? prepared.External[index]
					: null;
				return bundle != null;
			}
			var sets = new BundleInfo[data.DependencySets.Length][];
			for (var i = 0; i < sets.Length; i++)
			{
				var numbers = data.DependencySets[i].Bundles ?? Array.Empty<int>();
				var set = new BundleInfo[numbers.Length];
				var external = false;
				for (var j = 0; j < numbers.Length; j++)
				{
					if (!TryResolve(numbers[j], out set[j]))
					{
						throw new InvalidOperationException($"Bundle number is out of range: dependency set {i} -> {numbers[j]}");
					}
					external |= set[j].Package != package.Name;
				}
				sets[i] = set;
				if (external)
				{
					prepared.SetsWithExternal.Add(set);
				}
			}
			for (var i = 0; i < data.Bundles.Length; i++)
			{
				var set = data.Bundles[i].DependencySet;
				if (set >= sets.Length)
				{
					throw new InvalidOperationException($"Dependency set is out of range: {data.Bundles[i].Name} -> {set}");
				}
				package.Bundles[i].Dependencies = set < 0 ? Array.Empty<BundleInfo>() : sets[set];
			}

			// 型名と読み分けの印は同じ文字列が多いので、1 つにまとめて持つ
			var strings = new Dictionary<string, string>(StringComparer.Ordinal);
			string Share(string text)
			{
				if (text == null)
				{
					return null;
				}
				if (!strings.TryGetValue(text, out var shared))
				{
					strings.Add(text, shared = text);
				}
				return shared;
			}
			string[] ShareAll(string[] texts)
			{
				if (texts == null || texts.Length == 0)
				{
					return Array.Empty<string>();
				}
				for (var i = 0; i < texts.Length; i++)
				{
					texts[i] = Share(texts[i]);
				}
				return texts;
			}
			foreach (var source in data.Entries)
			{
				if (!TryResolve(source.Bundle, out var entryBundle))
				{
					throw new InvalidOperationException($"Bundle number is out of range: {source.Key} -> {source.Bundle}");
				}
				var entry = new EntryInfo
				{
					Key = source.Key,
#if UNITY_EDITOR
					Guid = source.Guid,
#endif
					AssetName = source.AssetName,
					Type = Share(source.Type),
					Bundle = entryBundle,
					Variants = ShareAll(source.Variants),
					Package = data.Package,
				};
				if (entry.Bundle.Package != package.Name)
				{
					prepared.EntriesWithExternal.Add(entry);
				}
				package.Entries.Add(entry);
				if (!prepared.Entries.TryGetValue(entry.Key, out var list))
				{
					prepared.Entries.Add(entry.Key, list = new List<EntryInfo>(1));
				}
				list.Add(entry);
			}
			foreach (var source in data.Raws)
			{
				var raw = new RawInfo
				{
					Key = source.Key,
					FileName = source.FileName,
					Hash = source.Hash,
					Bytes = source.Bytes,
					Encrypted = source.Encrypted,
					Variants = ShareAll(source.Variants),
					Package = data.Package,
				};
				package.Raws.Add(raw);
				if (!prepared.Raws.TryGetValue(raw.Key, out var list))
				{
					prepared.Raws.Add(raw.Key, list = new List<RawInfo>(1));
				}
				list.Add(raw);
			}
			return prepared;
		}

		/// <summary>
		/// ほかのパッケージとの検査に失敗したら、表を変えずに例外を投げる。メインスレッドで呼ぶ。
		/// </summary>
		public PackageInfo Commit(PreparedPackage prepared)
		{
			var package = prepared.Package;
			if (prepared.Committed || m_Packages.ContainsKey(package.Name))
			{
				throw new InvalidOperationException("Package is already added: " + package.Name);
			}
			foreach (var dependency in package.DependsOn)
			{
				if (!m_Packages.ContainsKey(dependency.Package))
				{
					throw new InvalidOperationException($"Dependency package is not added: {package.Name} -> {dependency.Package}");
				}
			}
			var resolved = new Dictionary<BundleInfo, BundleInfo>(prepared.External.Count);
			foreach (var used in prepared.External)
			{
				if (!m_BundlesByName.TryGetValue(used.Name, out var current) || current.Package != used.Package)
				{
					throw new DependencyMismatchException($"Dependency bundle is missing: {package.Name} -> {used.Package}/{used.Name}");
				}
				if (!string.Equals(current.Hash, used.Hash, StringComparison.Ordinal))
				{
					throw new DependencyMismatchException($"Dependency package version mismatch. {package.Name} and {used.Package} are built from different versions: {used.Name}");
				}
				resolved.Add(used, current);
			}
			foreach (var bundle in package.Bundles)
			{
				if (m_BundlesByName.ContainsKey(bundle.Name))
				{
					throw new InvalidOperationException($"Bundle name conflicts with another package: {bundle.Name}");
				}
			}
			foreach (var key in prepared.Entries.Keys.Concat(prepared.Raws.Keys))
			{
				if (m_Entries.ContainsKey(key) || m_Raws.ContainsKey(key))
				{
					throw new InvalidOperationException($"Key conflicts with another package: {key}");
				}
				RequireNotReserved(key);
			}

			// 検査は全部済んでいるので、ここから先で失敗して表に残骸を残すことはない
			foreach (var set in prepared.SetsWithExternal)
			{
				for (var i = 0; i < set.Length; i++)
				{
					if (resolved.TryGetValue(set[i], out var current))
					{
						set[i] = current;
					}
				}
			}
			foreach (var entry in prepared.EntriesWithExternal)
			{
				entry.Bundle = resolved[entry.Bundle];
			}
			foreach (var bundle in package.Bundles)
			{
				bundle.Index = m_Bundles.Count;
				m_Bundles.Add(bundle);
				m_BundlesByName.Add(bundle.Name, bundle);
			}
			foreach (var pair in prepared.Entries)
			{
				m_Entries.Add(pair.Key, pair.Value);
			}
#if UNITY_EDITOR
			foreach (var entry in package.Entries)
			{
				if (!string.IsNullOrEmpty(entry.Guid))
				{
					m_EntriesByGuid[entry.Guid] = entry;
				}
			}
#endif
			foreach (var pair in prepared.Raws)
			{
				m_Raws.Add(pair.Key, pair.Value);
			}
			m_Packages.Add(package.Name, package);
			prepared.Committed = true;
			return package;
		}

		/// <summary>
		/// パッケージを入れ替えた後の組み合わせで、全部を足せるかを確かめる。表は変えない。
		/// </summary>
		public void CheckReplace(IReadOnlyCollection<PreparedPackage> replacements)
		{
			var byName = new Dictionary<string, PreparedPackage>(StringComparer.Ordinal);
			foreach (var replacement in replacements)
			{
				byName.Add(replacement.Package.Name, replacement);
			}
			var bundleOwners = new Dictionary<string, string>(StringComparer.Ordinal);
			var keyOwners = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var replacement in replacements)
			{
				var name = replacement.Package.Name;
				foreach (var dependency in replacement.Package.DependsOn)
				{
					var inReplacement = byName.TryGetValue(dependency.Package, out var other);
					if (!inReplacement && !m_Packages.ContainsKey(dependency.Package))
					{
						throw new InvalidOperationException($"Dependency package is not added: {name} -> {dependency.Package}");
					}
					foreach (var used in dependency.Bundles)
					{
						BundleInfo current;
						var found = inReplacement
							? other.BundlesByName.TryGetValue(used.Name, out current)
							: m_BundlesByName.TryGetValue(used.Name, out current) && current.Package == dependency.Package;
						if (!found)
						{
							throw new InvalidOperationException($"Dependency bundle is missing: {name} -> {dependency.Package}/{used.Name}");
						}
						if (!string.Equals(current.Hash, used.Hash, StringComparison.Ordinal))
						{
							throw new InvalidOperationException($"Dependency package version mismatch. {dependency.Package} needs an update: {used.Name}");
						}
					}
				}
				foreach (var bundle in replacement.Package.Bundles)
				{
					if (m_BundlesByName.TryGetValue(bundle.Name, out var current) && !byName.ContainsKey(current.Package)
						|| !bundleOwners.TryAdd(bundle.Name, name))
					{
						throw new InvalidOperationException($"Bundle name conflicts with another package: {bundle.Name}");
					}
				}
				foreach (var key in replacement.Entries.Keys.Concat(replacement.Raws.Keys))
				{
					if (m_Entries.TryGetValue(key, out var entries) && !byName.ContainsKey(entries[0].Package)
						|| m_Raws.TryGetValue(key, out var raws) && !byName.ContainsKey(raws[0].Package)
						|| !keyOwners.TryAdd(key, name) && keyOwners[key] != name)
					{
						throw new InvalidOperationException($"Key conflicts with another package: {key}");
					}
					RequireNotReserved(key);
				}
			}
		}

		/// <summary>
		/// 依存先のパッケージを更新した後、古い情報を指したままにしないために呼ぶ。
		/// </summary>
		public void Relink(PackageInfo package)
		{
			foreach (var bundle in package.Bundles)
			{
				// 組は共有しているので、同じ配列を何度か直すことがある
				var dependencies = bundle.Dependencies;
				for (var i = 0; i < dependencies.Length; i++)
				{
					if (m_BundlesByName.TryGetValue(dependencies[i].Name, out var current))
					{
						dependencies[i] = current;
					}
				}
				bundle.States = null;
			}
		}

		/// <summary>外せるかの判断は呼ぶ側で済ませておく。</summary>
		public void Remove(PackageInfo package)
		{
			foreach (var entry in package.Entries)
			{
				m_Entries.Remove(entry.Key);
#if UNITY_EDITOR
				if (!string.IsNullOrEmpty(entry.Guid))
				{
					m_EntriesByGuid.Remove(entry.Guid);
				}
#endif
			}
			foreach (var raw in package.Raws)
			{
				m_Raws.Remove(raw.Key);
			}
			foreach (var bundle in package.Bundles)
			{
				m_BundlesByName.Remove(bundle.Name);
				// 添字は状態の表と共有しているので、詰めずに空ける
				m_Bundles[bundle.Index] = null;
			}
			m_Packages.Remove(package.Name);
		}

		public bool IsDependedOn(string package)
		{
			foreach (var other in m_Packages.Values)
			{
				foreach (var dependency in other.DependsOn)
				{
					if (dependency.Package == package)
					{
						return true;
					}
				}
			}
			return false;
		}

		public bool TryResolve(string key, Dictionary<string, string> variants, out EntryInfo entry)
		{
			entry = null;
			return m_Entries.TryGetValue(key, out var candidates) && (entry = Select(candidates, variants, s_EntryVariants)) != null;
		}

		public bool TryResolveRaw(string key, Dictionary<string, string> variants, out RawInfo raw)
		{
			raw = null;
			return m_Raws.TryGetValue(key, out var candidates) && (raw = Select(candidates, variants, s_RawVariants)) != null;
		}

		static readonly Func<EntryInfo, string[]> s_EntryVariants = e => e.Variants;
		static readonly Func<RawInfo, string[]> s_RawVariants = r => r.Variants;

#if UNITY_EDITOR
		/// <summary>読み分けは呼ぶ側で <see cref="TryResolve"/> し直す。</summary>
		public bool TryGetKeyByGuid(string guid, out string key)
		{
			key = null;
			if (string.IsNullOrEmpty(guid) || !m_EntriesByGuid.TryGetValue(guid, out var entry))
			{
				return false;
			}
			key = entry.Key;
			return true;
		}
#endif

		/// <summary>
		/// 全部の印が今の値と合うもののうち、合った数が最大のもの。無ければ印の無いもの。
		/// 読み込みのたびに通るので、印（<c>名前=値</c>）を切り出さずに比べる。
		/// </summary>
		internal static T Select<T>(List<T> candidates, Dictionary<string, string> variants, Func<T, string[]> marksOf) where T : class
		{
			if (candidates.Count == 1 && marksOf(candidates[0]).Length == 0)
			{
				return candidates[0];
			}
			T best = null;
			var bestMatched = -1;
			T fallback = null;
			foreach (var candidate in candidates)
			{
				var marks = marksOf(candidate);
				if (marks.Length == 0)
				{
					fallback ??= candidate;
					continue;
				}
				var matched = 0;
				foreach (var mark in marks)
				{
					if (!Matches(mark, variants))
					{
						matched = -1;
						break;
					}
					matched++;
				}
				if (matched > bestMatched)
				{
					best = candidate;
					bestMatched = matched;
				}
			}
			return best ?? fallback;
		}

		static bool Matches(string mark, Dictionary<string, string> variants)
		{
			if (variants == null)
			{
				return false;
			}
			foreach (var pair in variants)
			{
				var name = pair.Key;
				var value = pair.Value;
				if (mark.Length == name.Length + 1 + value.Length
					&& mark[name.Length] == '='
					&& string.CompareOrdinal(mark, 0, name, 0, name.Length) == 0
					&& string.CompareOrdinal(mark, name.Length + 1, value, 0, value.Length) == 0)
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>無ければ null。</summary>
		public static (CatalogData Data, string Hash) ReadLocal(string root, string package)
		{
			if (string.IsNullOrEmpty(root))
			{
				return (null, null);
			}
			var versionPath = Path.Combine(root, package + ".version");
			if (!File.Exists(versionPath))
			{
				return (null, null);
			}
			var hash = File.ReadAllText(versionPath).Trim();
			var catalogPath = Path.Combine(root, CatalogFileName(package, hash));
			if (!File.Exists(catalogPath))
			{
				return (null, null);
			}
			return (CatalogData.Parse(File.ReadAllText(catalogPath)), hash);
		}

		public static string CatalogFileName(string package, string hash)
		{
			return package + "_" + hash + ".json";
		}

		/// <summary>版をまとめて切り替えるときの記録。</summary>
		public const string SwitchFileName = "assetchel_switch.txt";

		/// <summary>
		/// ビルドが出力に書く。同梱の置き場を列挙できないとき（Android の StreamingAssets は APK の中）に読む。
		/// </summary>
		public const string FilesListName = "assetchel_files.txt";

		/// <summary>手元の目録を使ったアプリの版の記録。</summary>
		public const string AppFileName = "assetchel_app.txt";

		/// <summary>
		/// 手元の目録と版を捨て、同梱の目録で始め直す。取得済みのバンドルと生データは名前にハッシュを含み、新しい目録でも使えるので残す。
		/// </summary>
		/// <param name="app">今のアプリの版。null なら比べない（Editor）。</param>
		public static void ForgetIfAppChanged(string root, string app)
		{
			if (string.IsNullOrEmpty(root) || app == null)
			{
				return;
			}
			try
			{
				Directory.CreateDirectory(root);
			}
			catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
			{
				// 置き場を作れなければ、捨てる目録も無い。目録を置けないことは、置くときに保存のエラーとして伝える
				Log.Warning("cannot create the cache folder: {0}", exception.Message);
				return;
			}
			var record = Path.Combine(root, AppFileName);
			if (File.Exists(record) && File.ReadAllText(record) == app)
			{
				return;
			}
			foreach (var version in Directory.GetFiles(root, "*.version"))
			{
				var package = Path.GetFileNameWithoutExtension(version);
				var catalog = Path.Combine(root, CatalogFileName(package, File.ReadAllText(version).Trim()));
				if (File.Exists(catalog))
				{
					File.Delete(catalog);
				}
				File.Delete(version);
			}
			var unfinished = Path.Combine(root, SwitchFileName);
			if (File.Exists(unfinished))
			{
				File.Delete(unfinished);
			}
			WriteReplacing(record, app);
		}

		/// <summary>
		/// 先に全部の版を記録に書いてから各 <c>.version</c> を書くので、途中で落ちても次の起動で <see cref="FinishSwitch"/> が書き終える。
		/// </summary>
		public static void WriteVersions(string root, IReadOnlyList<(string Package, string Hash)> versions)
		{
			Directory.CreateDirectory(root);
			var record = Path.Combine(root, SwitchFileName);
			// 前の切り替えが書き終わらずに記録が残っていれば、それも含めて書く。置き換えると、その分の版が失われる
			var merged = ReadSwitch(record).Where(v => versions.All(n => n.Package != v.Package)).ToList();
			merged.AddRange(versions);
			var text = new StringBuilder();
			foreach (var (package, hash) in merged)
			{
				text.Append(package).Append('=').Append(hash).Append('\n');
			}
			WriteReplacing(record, text.ToString());
			WriteEachVersion(root, merged);
			File.Delete(record);
		}

		static List<(string Package, string Hash)> ReadSwitch(string record)
		{
			var versions = new List<(string Package, string Hash)>();
			if (!File.Exists(record))
			{
				return versions;
			}
			foreach (var line in File.ReadAllLines(record))
			{
				var separator = line.IndexOf('=');
				if (separator > 0)
				{
					versions.Add((line.Substring(0, separator), line.Substring(separator + 1).Trim()));
				}
			}
			return versions;
		}

		/// <summary>初期化で目録を読む前に呼ぶ。</summary>
		public static void FinishSwitch(string root)
		{
			if (string.IsNullOrEmpty(root))
			{
				return;
			}
			var record = Path.Combine(root, SwitchFileName);
			if (!File.Exists(record))
			{
				return;
			}
			WriteEachVersion(root, ReadSwitch(record));
			File.Delete(record);
		}

		static void WriteEachVersion(string root, IReadOnlyList<(string Package, string Hash)> versions)
		{
			foreach (var (package, hash) in versions)
			{
				WriteReplacing(Path.Combine(root, package + ".version"), hash);
			}
		}

		/// <summary>壊れた目録の版の記録を消す。消せなければそのままにする（次の起動でまた読んで、また消そうとする）。</summary>
		public static void ForgetCached(string root, string package)
		{
			try
			{
				var version = Path.Combine(root, package + ".version");
				if (File.Exists(version))
				{
					File.Delete(version);
				}
			}
			catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
			{
			}
		}

		/// <summary>書きかけの中身が正しい名前で残らないよう、一時ファイルに書き切ってから置き換える。</summary>
		internal static void WriteReplacing(string path, string text)
		{
			var temp = path + ".tmp";
			using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
			{
				var bytes = new UTF8Encoding(false).GetBytes(text);
				stream.Write(bytes, 0, bytes.Length);
				// 電源が落ちても、置き換えた後の名前で中身が空のまま残らないよう、ディスクまで書いてから置き換える
				stream.Flush(true);
			}
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			File.Move(temp, path);
		}
	}
}