using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Assetchel.Editor
{
	internal sealed class RuleSource
	{
		public string Folder;
		public AssetchelPackRuleData Data;

		/// <summary>全体設定なら <see cref="AssetchelBuildPlan.SettingsOrigin"/>、規則アセットならそのパス。</summary>
		public string Origin;
	}

	internal sealed class PlannedAsset
	{
		public string Path;
		public RuleSource Rule;
		public string Bundle;
		public string Key;
		public string[] Variants = Array.Empty<string>();

		/// <summary>Resources から読むものなら、Resources からのパス（拡張子なし）。バンドルに入れるものなら null。</summary>
		public string ResourcePath;
	}

	internal sealed class PlannedBundle
	{
		public string Name;

		/// <summary>名前の元。名前は英数字以外を落とすので、元が違えば同じ名前でも別物。</summary>
		public string Source;
		public readonly List<string> Assets = new List<string>();
		public bool Scene;

		/// <summary>規則で詰めたバンドルか。false なら自動バンドルかシェーダーのバンドル。</summary>
		public bool Explicit;

		public RuleSource Rule;
		public string Package;
		public bool Encrypted;
	}

	/// <summary>キーの重なりを見るための、エントリか生データの 1 つ。</summary>
	internal readonly struct KeyedItem
	{
		public readonly string Package;
		public readonly string Key;
		public readonly string[] Variants;

		/// <summary>メッセージに出す元のパス。</summary>
		public readonly string Source;
		public readonly bool Raw;

		public KeyedItem(string package, string key, string[] variants, string source, bool raw)
		{
			Package = package;
			Key = key;
			Variants = variants ?? Array.Empty<string>();
			Source = source;
			Raw = raw;
		}
	}

	/// <summary>依存も必ずちょうど 1 つのバンドルに割り当てる。焼くときに暗黙に複製される余地を無くすため。</summary>
	internal sealed class AssetchelBuildPlan
	{
		public const string ShaderBundleName = "shaders";
		public const string SettingsOrigin = "Settings";

		/// <summary>キーの検査と一覧で、Resources から読むものを示すパッケージの名前。実際のパッケージではない。</summary>
		public const string ResourcesPackage = "(resources)";

		public readonly Dictionary<string, PlannedBundle> Bundles = new Dictionary<string, PlannedBundle>(StringComparer.Ordinal);
		public readonly List<PlannedAsset> Explicit = new List<PlannedAsset>();
		public readonly Dictionary<string, string> Dependencies = new Dictionary<string, string>(StringComparer.Ordinal);
		public readonly List<RuleSource> Rules = new List<RuleSource>();

		/// <summary>Resources の規則が当たったアセット。バンドルには入れない。</summary>
		public readonly List<PlannedAsset> Resources = new List<PlannedAsset>();

		/// <summary>ビルドは止めないが、知らせること（Player とバンドルに同じアセットが入るなど）。</summary>
		public readonly List<string> Warnings = new List<string>();

		public static AssetchelBuildPlan Create(AssetchelSettings settings, string set)
		{
			var plan = CreateExplicit(settings, set);
			var explicitPaths = new HashSet<string>(plan.Explicit.Select(a => a.Path), StringComparer.Ordinal);
			var warned = new HashSet<string>(StringComparer.Ordinal);
			foreach (var asset in plan.Explicit.Where(a => IsInResources(a.Path)))
			{
				warned.Add(asset.Path);
				plan.Warnings.Add($"{asset.Path} is in a Resources folder and is also put in the bundle {asset.Bundle}. "
					+ "The player and the bundle each get a copy. Use a Resources rule, or move it out of the Resources folder.");
			}

			var shaders = new List<string>();
			foreach (var bundle in plan.Bundles.Values.Where(b => b.Explicit).ToArray())
			{
				foreach (var path in AssetDatabase.GetDependencies(bundle.Assets.ToArray(), true))
				{
					if (explicitPaths.Contains(path) || plan.Dependencies.ContainsKey(path) || IsExcluded(path))
					{
						continue;
					}
					if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
					{
						continue;
					}
					// バンドルは Player の中のアセットを参照できないので、依存として入れるしかない
					if (IsInResources(path) && warned.Add(path))
					{
						plan.Warnings.Add($"{path} is in a Resources folder and is used by the bundle {bundle.Name}. "
							+ "It is also put in a bundle, so the player and the bundle each get a copy.");
					}
					var type = AssetDatabase.GetMainAssetTypeAtPath(path);
					if (settings.ShaderBundle && type == typeof(Shader))
					{
						// つながりを見てから分けるので、後でまとめて割り当てる
						shaders.Add(path);
						plan.Dependencies.Add(path, null);
						continue;
					}
					var (name, source) = AutoBundleName(settings.AutoBundle, path);
					plan.GetOrAdd(name, source).Assets.Add(path);
					plan.Dependencies.Add(path, name);
				}
			}
			var groups = (settings.ShaderGroups ?? Array.Empty<AssetchelShaderGroup>())
				.Where(g => g.Folder != null)
				.Select(g => (Folder: AssetDatabase.GetAssetPath(g.Folder), Name: string.IsNullOrEmpty(g.Name) ? AssetDatabase.GetAssetPath(g.Folder) : g.Name))
				.OrderByDescending(g => g.Folder.Length)
				.ToArray();
			string GroupOf(string path)
			{
				foreach (var (folder, name) in groups)
				{
					if (path.StartsWith(folder + "/", StringComparison.Ordinal))
					{
						return ShaderBundleName + "_" + Sanitize(name);
					}
				}
				return ShaderBundleName;
			}
			var assigned = GroupShaders(shaders, path => AssetDatabase.LoadAssetAtPath<Shader>(path)?.name,
				path => path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) ? File.ReadAllText(path) : null, GroupOf);
			foreach (var path in shaders)
			{
				var name = assigned[path];
				plan.GetOrAdd(name, name).Assets.Add(path);
				plan.Dependencies[path] = name;
			}

			// Player に入るものは、バンドルのアセットを参照すると Player の側にも複製される
			var bundleOf = plan.Explicit.ToDictionary(a => a.Path, a => a.Bundle, StringComparer.Ordinal);
			foreach (var asset in plan.Resources)
			{
				foreach (var path in AssetDatabase.GetDependencies(asset.Path, true))
				{
					if (!bundleOf.TryGetValue(path, out var bundle) && !plan.Dependencies.TryGetValue(path, out bundle))
					{
						continue;
					}
					if (path != asset.Path && bundle != null && warned.Add(path))
					{
						plan.Warnings.Add($"{path} is used by the Resources asset {asset.Path} and is also in the bundle {bundle}. "
							+ "The player and the bundle each get a copy.");
					}
				}
			}
			return plan;
		}

		/// <summary>
		/// <c>Resources</c> フォルダーより下か。Editor フォルダーの下のものは Player に入らないので除く。
		/// </summary>
		internal static bool IsInResources(string path)
		{
			return (TryResourcePath(path, out _, out var nested) || nested) && !path.Contains("/Editor/");
		}

		/// <summary>
		/// アセットのパスから、Resources からのパス（拡張子なし）を求める。<c>Resources</c> フォルダーが入れ子なら
		/// <paramref name="nested"/> を true にして false を返す（どちらのパスで読めるかを決められないため）。
		/// </summary>
		internal static bool TryResourcePath(string path, out string resourcePath, out bool nested)
		{
			resourcePath = null;
			nested = false;
			var segments = path.Split('/');
			var found = -1;
			for (var i = 0; i < segments.Length - 1; i++)
			{
				if (segments[i] == "Resources")
				{
					if (found >= 0)
					{
						nested = true;
						return false;
					}
					found = i;
				}
			}
			if (found < 0)
			{
				return false;
			}
			var relative = string.Join("/", segments, found + 1, segments.Length - found - 1);
			var extension = Path.GetExtension(relative);
			resourcePath = extension.Length > 0 ? relative.Substring(0, relative.Length - extension.Length) : relative;
			return true;
		}

		static readonly Regex s_ShaderReference = new Regex(
			@"\b(?:Fallback\s+""(?<name>[^""]+)""|UsePass\s+""(?<name>[^""/]+)/|Dependency\s+""[^""]*""\s*=\s*""(?<name>[^""]+)"")",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		internal static IEnumerable<string> ReferencedShaders(string source)
		{
			foreach (Match match in s_ShaderReference.Matches(source ?? ""))
			{
				yield return match.Groups["name"].Value;
			}
		}

		/// <summary>
		/// 名前でつながったシェーダーは同じバンドルにまとめる。つながりの先が <paramref name="paths"/> に無ければ見ない
		/// （組み込みシェーダーなど）。
		/// </summary>
		internal static Dictionary<string, string> GroupShaders(
			IReadOnlyList<string> paths, Func<string, string> nameOf, Func<string, string> sourceOf, Func<string, string> groupOf)
		{
			var parent = new Dictionary<string, string>(StringComparer.Ordinal);
			var byName = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var path in paths)
			{
				parent[path] = path;
				var name = nameOf(path);
				if (!string.IsNullOrEmpty(name))
				{
					byName[name] = path;
				}
			}
			string Find(string path)
			{
				while (parent[path] != path)
				{
					path = parent[path] = parent[parent[path]];
				}
				return path;
			}
			foreach (var path in paths)
			{
				foreach (var name in ReferencedShaders(sourceOf(path)))
				{
					if (byName.TryGetValue(name, out var other))
					{
						var (a, b) = (Find(path), Find(other));
						if (a != b)
						{
							parent[a] = b;
						}
					}
				}
			}
			var bundles = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var component in paths.GroupBy(Find))
			{
				var groups = component.Select(groupOf).Distinct(StringComparer.Ordinal).OrderBy(g => g, StringComparer.Ordinal).ToArray();
				if (groups.Length > 1)
				{
					Debug.Log($"Assetchel: shaders linked by Fallback/UsePass/Dependency span {string.Join(", ", groups)}. "
						+ $"They are put together in {groups[0]}: {string.Join(", ", component)}");
				}
				foreach (var path in component)
				{
					bundles[path] = groups[0];
				}
			}
			return bundles;
		}

		/// <summary>依存は辿らない。<paramref name="set"/> が null なら全部のセット。</summary>
		public static AssetchelBuildPlan CreateExplicit(AssetchelSettings settings, string set)
		{
			var plan = new AssetchelBuildPlan();
			var rules = CollectRules(settings);
			plan.Rules.AddRange(rules.Values);

			var explicitPaths = new HashSet<string>(StringComparer.Ordinal);
			var patterns = new Dictionary<RuleSource, Regex>();
			foreach (var rule in rules.Values.OrderBy(r => r.Folder, StringComparer.Ordinal))
			{
				if (rule.Data.Storage == AssetchelStorage.Resources)
				{
					CheckResourcesRule(rule);
				}
				foreach (var guid in AssetDatabase.FindAssets("", new[] { rule.Folder }))
				{
					var path = AssetDatabase.GUIDToAssetPath(guid);
					if (!explicitPaths.Add(path))
					{
						continue;
					}
					if (IsExcluded(path) || !IsTarget(settings, rule, path, patterns) || Governing(rules, path) != rule)
					{
						explicitPaths.Remove(path);
						continue;
					}
					if (set != null && rule.Data.BuildSets.Length > 0 && Array.IndexOf(rule.Data.BuildSets, set) < 0)
					{
						explicitPaths.Remove(path);
						continue;
					}
					if (rule.Data.Storage == AssetchelStorage.Resources)
					{
						plan.Resources.Add(PlanResource(settings, rule, path));
						continue;
					}
					var isScene = path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
					var (bundleName, source) = ExplicitBundleName(rule, path, isScene);
					var bundle = plan.GetOrAdd(bundleName, source);
					// 合流させると、パッケージと暗号化が後の規則のものに黙って変わる
					if (bundle.Rule != null && bundle.Rule != rule)
					{
						throw new InvalidOperationException(
							$"Bundle name conflict: the rules for {bundle.Rule.Folder} ({bundle.Rule.Origin}) and {rule.Folder} ({rule.Origin}) "
							+ $"both put assets in '{bundleName}' ({source}). Change the grouping or move one of them.");
					}
					bundle.Explicit = true;
					bundle.Scene = isScene;
					bundle.Rule = rule;
					bundle.Assets.Add(path);

					var asset = new PlannedAsset { Path = path, Rule = rule, Bundle = bundleName };
					MakeKey(settings, rule, path, asset);
					plan.Explicit.Add(asset);
				}
			}

			if (plan.Resources.Count > 0)
			{
				CheckResourcePaths(plan.Resources);
			}
			// Resources から読むものは、どのセットで焼いた目録と一緒に使われても重ならないよう、全部のセットに含める
			if (set != null)
			{
				CheckKeys(KeyedItems(plan.Explicit.Concat(plan.Resources)), set);
			}
			else
			{
				// 焼くのはセットごとなので、セットで分けた同じキーは重複にしない
				foreach (var each in SetsOf(settings, plan.Rules))
				{
					CheckKeys(KeyedItems(plan.Explicit.Where(a => InSet(a.Rule.Data.BuildSets, each)).Concat(plan.Resources)), each);
				}
			}
			return plan;
		}

		/// <summary>まとめ方・ビルドセット・パッケージ・暗号化は Resources では意味を持たないので、既定のままにさせる。</summary>
		static void CheckResourcesRule(RuleSource rule)
		{
			var data = rule.Data;
			var problems = new List<string>();
			if (data.Grouping != AssetchelGrouping.Folder)
			{
				problems.Add("Grouping must be Folder");
			}
			if (data.BuildSets != null && data.BuildSets.Length > 0)
			{
				problems.Add("BuildSets must be empty (Resources are in every player)");
			}
			if (!string.IsNullOrEmpty(data.Package) && data.Package != "base")
			{
				problems.Add("Package must be base");
			}
			if (data.Encryption != AssetchelEncryption.Default)
			{
				problems.Add("Encryption must be Default");
			}
			if (data.Key == AssetchelKeyMode.None)
			{
				problems.Add("Key must not be None (Resources assets are loaded only by key)");
			}
			if (problems.Count > 0)
			{
				throw new InvalidOperationException(
					$"Invalid Resources rule for {rule.Folder} ({rule.Origin}): {string.Join(", ", problems)}");
			}
		}

		static PlannedAsset PlanResource(AssetchelSettings settings, RuleSource rule, string path)
		{
			if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException($"Scenes cannot be loaded from Resources: {path} (rule {rule.Folder}, {rule.Origin})");
			}
			if (!TryResourcePath(path, out var resourcePath, out var nested))
			{
				throw new InvalidOperationException(nested
					? $"Nested Resources folders are not supported: {path} (rule {rule.Folder}, {rule.Origin})"
					: $"Not in a Resources folder: {path} (rule {rule.Folder}, {rule.Origin}). A Resources rule applies only to assets in Resources folders.");
			}
			var asset = new PlannedAsset { Path = path, Rule = rule, ResourcePath = resourcePath };
			MakeKey(settings, rule, path, asset);
			return asset;
		}

		/// <summary>
		/// Resources は全部の <c>Resources</c> フォルダーが 1 つの名前空間になり、拡張子も付かない。同じパスで同じ型のものがあると、
		/// どちらが読まれるか決まらないので止める。
		/// </summary>
		static void CheckResourcePaths(List<PlannedAsset> resources)
		{
			var byPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
			foreach (var path in AssetDatabase.GetAllAssetPaths())
			{
				// 全部のアセットを見るので、Resources の下に無いものは分けずに飛ばす
				if (!path.Contains("/Resources/") || path.Contains("/Editor/") || path.StartsWith(AssetchelResourcesList.Folder + "/", StringComparison.Ordinal)
					|| !TryResourcePath(path, out var resourcePath, out _))
				{
					continue;
				}
				if (!byPath.TryGetValue(resourcePath, out var list))
				{
					byPath[resourcePath] = list = new List<string>();
				}
				list.Add(path);
			}
			// 実行時は、このパスにあるものを一覧として読む
			foreach (var pair in byPath)
			{
				if (string.Equals(pair.Key, ResourceRegistry.ListPath, StringComparison.OrdinalIgnoreCase))
				{
					throw new InvalidOperationException($"The Resources path '{pair.Key}' is reserved by Assetchel: {pair.Value[0]}");
				}
			}
			foreach (var asset in resources)
			{
				var type = AssetDatabase.GetMainAssetTypeAtPath(asset.Path);
				foreach (var other in byPath[asset.ResourcePath])
				{
					if (other != asset.Path && !AssetDatabase.IsValidFolder(other) && AssetDatabase.GetMainAssetTypeAtPath(other) == type)
					{
						throw new InvalidOperationException(
							$"Resources path conflict: {asset.Path} and {other} are both '{asset.ResourcePath}' ({type?.Name}). Rename or move one of them.");
					}
				}
			}
		}

		/// <summary>どのセットも無ければ null を 1 つ返す（全部を 1 つとして見る）。</summary>
		static IEnumerable<string> SetsOf(AssetchelSettings settings, IEnumerable<RuleSource> rules)
		{
			var sets = new SortedSet<string>(settings.BuildSets ?? Array.Empty<string>(), StringComparer.Ordinal);
			foreach (var rule in rules)
			{
				sets.UnionWith(rule.Data.BuildSets ?? Array.Empty<string>());
			}
			return sets.Count > 0 ? (IEnumerable<string>)sets : new string[] { null };
		}

		static bool InSet(string[] sets, string set)
		{
			return set == null || sets == null || sets.Length == 0 || Array.IndexOf(sets, set) >= 0;
		}

		internal static IEnumerable<KeyedItem> KeyedItems(IEnumerable<PlannedAsset> assets)
		{
			return assets.Where(a => a.Key != null)
				.Select(a => new KeyedItem(a.ResourcePath != null ? ResourcesPackage : a.Rule.Data.Package, a.Key, a.Variants, a.Path, false));
		}

		/// <summary>
		/// 実行時が目録を足すときの検査に合わせる。ほかのパッケージとはバリアントに関係なくキーを重ねられない。
		/// エントリと生データは別々に引くので、同じパッケージの中なら同じキーを持ってよい。
		/// </summary>
		internal static void CheckKeys(IEnumerable<KeyedItem> items, string set)
		{
			var where = set != null ? ", set " + set : "";
			var owners = new Dictionary<string, KeyedItem>(StringComparer.Ordinal);
			var exact = new Dictionary<string, KeyedItem>(StringComparer.Ordinal);
			foreach (var item in items)
			{
				if (!owners.TryGetValue(item.Key, out var owner))
				{
					owners.Add(item.Key, item);
				}
				else if (!string.Equals(owner.Package, item.Package, StringComparison.Ordinal))
				{
					throw new InvalidOperationException(
						$"Key conflicts with another package: {item.Key} ({owner.Package}: {owner.Source} / {item.Package}: {item.Source}{where})");
				}
				var variants = string.Join(",", item.Variants ?? Array.Empty<string>());
				var id = (item.Raw ? "raw|" : "entry|") + item.Key + "|" + variants;
				if (exact.TryGetValue(id, out var other))
				{
					var text = variants.Length > 0 ? " [" + variants + "]" : "";
					throw new InvalidOperationException($"Duplicate key: {item.Key}{text} ({other.Source} / {item.Source}{where})");
				}
				exact.Add(id, item);
			}
		}

		/// <summary>アセットの依存から見積もるので、焼いた結果の依存とは細部で違うことがある。</summary>
		public Dictionary<string, string[]> EstimateBundleDependencies()
		{
			var owner = new Dictionary<string, string>(Dependencies, StringComparer.Ordinal);
			foreach (var asset in Explicit)
			{
				owner[asset.Path] = asset.Bundle;
			}
			var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
			foreach (var bundle in Bundles.Values)
			{
				var names = new SortedSet<string>(StringComparer.Ordinal);
				foreach (var path in AssetDatabase.GetDependencies(bundle.Assets.ToArray(), true))
				{
					if (owner.TryGetValue(path, out var name) && name != bundle.Name)
					{
						names.Add(name);
					}
				}
				result.Add(bundle.Name, names.ToArray());
			}
			return result;
		}

		internal PlannedBundle GetOrAdd(string name, string source)
		{
			if (!Bundles.TryGetValue(name, out var bundle))
			{
				Bundles[name] = bundle = new PlannedBundle { Name = name, Source = source };
			}
			else if (!string.Equals(bundle.Source, source, StringComparison.Ordinal))
			{
				throw new InvalidOperationException(
					$"Bundle name conflict: '{bundle.Source}' and '{source}' both become '{name}'. "
					+ "Names keep only lowercase letters and digits, so rename one of them.");
			}
			return bundle;
		}

		/// <summary>アセットを探さずに、Resources の規則があるかだけを見る。</summary>
		internal static bool HasResourcesRules(AssetchelSettings settings)
		{
			return CollectRules(settings).Values.Any(r => r.Data.Storage == AssetchelStorage.Resources);
		}

		static Dictionary<string, RuleSource> CollectRules(AssetchelSettings settings)
		{
			var rules = new Dictionary<string, RuleSource>(StringComparer.OrdinalIgnoreCase);
			void Add(string folder, AssetchelPackRuleData data, string origin)
			{
				if (rules.TryGetValue(folder, out var existing))
				{
					throw new InvalidOperationException($"Two rules for the same folder: {folder} ({existing.Origin} / {origin})");
				}
				rules.Add(folder, new RuleSource { Folder = folder, Data = data ?? new AssetchelPackRuleData(), Origin = origin });
			}

			foreach (var rule in settings.Rules)
			{
				var folder = rule.Folder != null ? AssetDatabase.GetAssetPath(rule.Folder) : null;
				if (string.IsNullOrEmpty(folder) || !AssetDatabase.IsValidFolder(folder))
				{
					throw new InvalidOperationException("A rule in the settings has an empty or non-folder entry");
				}
				Add(folder, rule.Rule, SettingsOrigin);
			}
			foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(AssetchelPackRule)))
			{
				var path = AssetDatabase.GUIDToAssetPath(guid);
				var asset = AssetDatabase.LoadAssetAtPath<AssetchelPackRule>(path);
				if (asset != null)
				{
					Add(Path.GetDirectoryName(path).Replace('\\', '/'), asset.Rule, path);
				}
			}
			return rules;
		}

		static RuleSource Governing(Dictionary<string, RuleSource> rules, string path)
		{
			var folder = Path.GetDirectoryName(path)?.Replace('\\', '/');
			while (!string.IsNullOrEmpty(folder))
			{
				if (rules.TryGetValue(folder, out var rule))
				{
					return rule;
				}
				folder = Path.GetDirectoryName(folder)?.Replace('\\', '/');
			}
			return null;
		}

		static readonly string[] s_ExcludedExtensions = { ".cs", ".asmdef", ".asmref", ".dll", ".rsp", ".meta" };

		static bool IsExcluded(string path)
		{
			if (AssetDatabase.IsValidFolder(path) || path.Contains("/Editor/"))
			{
				return true;
			}
			var extension = Path.GetExtension(path);
			if (s_ExcludedExtensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase)))
			{
				return true;
			}
			var type = AssetDatabase.GetMainAssetTypeAtPath(path);
			return type == typeof(AssetchelPackRule) || type == typeof(AssetchelSettings) || type == null;
		}

		internal static bool IsTarget(AssetchelSettings settings, RuleSource rule, string path, Dictionary<RuleSource, Regex> patterns)
		{
			var extension = Path.GetExtension(path);
			if (Ignores(settings.IgnoreExtensions, extension) || Ignores(rule.Data.IgnoreExtensions, extension))
			{
				return false;
			}
			if (!patterns.TryGetValue(rule, out var pattern))
			{
				patterns.Add(rule, pattern = PatternOf(rule));
			}
			return pattern == null || pattern.IsMatch(path.Substring(rule.Folder.Length).TrimStart('/'));
		}

		static bool Ignores(string[] extensions, string extension)
		{
			return extensions != null && extensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase));
		}

		static Regex PatternOf(RuleSource rule)
		{
			var lines = new List<string>();
			var source = rule.Data.Patterns ?? Array.Empty<string>();
			for (var i = 0; i < source.Length; i++)
			{
				if (string.IsNullOrWhiteSpace(source[i]))
				{
					continue;
				}
				try
				{
					_ = new Regex(source[i], RegexOptions.CultureInvariant);
				}
				catch (ArgumentException exception)
				{
					throw new InvalidOperationException(
						$"Invalid pattern in the rule for {rule.Folder} ({rule.Origin}), line {i + 1}: {source[i]} ({exception.Message})");
				}
				lines.Add("(?:" + source[i] + ")");
			}
			return lines.Count == 0 ? null : new Regex(string.Join("|", lines), RegexOptions.CultureInvariant);
		}

		static (string Name, string Source) ExplicitBundleName(RuleSource rule, string path, bool isScene)
		{
			string source;
			string name;
			switch (rule.Data.Grouping)
			{
				case AssetchelGrouping.Subfolder:
					var relative = path.Substring(rule.Folder.Length).TrimStart('/');
					var slash = relative.IndexOf('/');
					source = slash < 0 ? rule.Folder : rule.Folder + "/" + relative.Substring(0, slash);
					name = slash < 0 ? Sanitize(rule.Folder) : Sanitize(rule.Folder) + "__" + Sanitize(relative.Substring(0, slash));
					break;
				case AssetchelGrouping.Asset:
					source = Path.ChangeExtension(path, null);
					name = Sanitize(source);
					break;
				default:
					source = rule.Folder;
					name = Sanitize(rule.Folder);
					break;
			}
			// Unity はシーンと普通のアセットを同じバンドルに入れられない
			return isScene ? (name + "__scenes", source + " (scenes)") : (name, source);
		}

		static (string Name, string Source) AutoBundleName(AssetchelAutoBundle mode, string path)
		{
			switch (mode)
			{
				case AssetchelAutoBundle.Folder:
					var folder = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
					return ("auto_" + Sanitize(folder), "auto:" + folder);
				case AssetchelAutoBundle.Single:
					return ("auto_shared", "auto_shared");
				default:
					var guid = AssetDatabase.AssetPathToGUID(path);
					return ("auto_" + guid, "auto:" + guid);
			}
		}

		public static string Sanitize(string text)
		{
			var builder = new StringBuilder(text.Length);
			foreach (var c in text.ToLowerInvariant())
			{
				builder.Append(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' ? c : '_');
			}
			return builder.ToString();
		}

		static void MakeKey(AssetchelSettings settings, RuleSource rule, string path, PlannedAsset asset)
		{
			var (key, variants) = MakeKey(settings, rule.Data.Key, rule.Data.CustomKeyRule, rule.Folder, path);
			asset.Key = key;
			asset.Variants = variants;
		}

		public static (string Key, string[] Variants) MakeKey(
			AssetchelSettings settings, AssetchelKeyMode mode, string customRule, string folder, string path)
		{
			if (mode == AssetchelKeyMode.None)
			{
				return (null, Array.Empty<string>());
			}
			var relative = path.Substring(folder.Length).TrimStart('/');
			var segments = relative.Split('/').ToList();
			var name = Path.GetFileNameWithoutExtension(segments[segments.Count - 1]);
			segments.RemoveAt(segments.Count - 1);
			var variants = new List<string>();
			foreach (var variant in settings.Variants)
			{
				if (variant.Detection == AssetchelVariantDetection.FolderName)
				{
					for (var i = 0; i < segments.Count; i++)
					{
						if (Array.IndexOf(variant.Values, segments[i]) >= 0)
						{
							variants.Add(variant.Name + "=" + segments[i]);
							segments.RemoveAt(i);
							break;
						}
					}
				}
				else
				{
					foreach (var value in variant.Values)
					{
						if (name.EndsWith("@" + value, StringComparison.Ordinal))
						{
							variants.Add(variant.Name + "=" + value);
							name = name.Substring(0, name.Length - value.Length - 1);
							break;
						}
					}
				}
			}

			string key;
			switch (mode)
			{
				case AssetchelKeyMode.FileName:
					key = name;
					break;
				case AssetchelKeyMode.RelativePath:
					segments.Add(name);
					key = string.Join("/", segments);
					break;
				default:
					var type = Type.GetType(customRule ?? "");
					if (type == null || !typeof(IAssetchelKeyRule).IsAssignableFrom(type))
					{
						throw new InvalidOperationException("Custom key rule type not found: " + customRule);
					}
					key = ((IAssetchelKeyRule)Activator.CreateInstance(type)).GetKey(path, folder);
					break;
			}
			variants.Sort(StringComparer.Ordinal);
			return (key, variants.ToArray());
		}
	}
}