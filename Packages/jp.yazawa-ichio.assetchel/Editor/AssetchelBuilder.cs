using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Build.Pipeline;
using UnityEditor.Build.Pipeline.Interfaces;
using UnityEditor.Build.Pipeline.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Assetchel.Editor
{
	public sealed class AssetchelBuildResult
	{
		public string Set;
		public string OutputPath;
		public int BundleCount;
		public long TotalBytes;
		public double Seconds;
		public string[] Packages;

		/// <summary>この世代の名前（<see cref="AssetchelBuildRecord.Id"/>）。</summary>
		public string BuildId;

		/// <summary>置く前の出力に無かったファイルと、中身の変わった版のファイルの名前。配信の差分。</summary>
		public string[] ChangedFiles = Array.Empty<string>();
	}

	/// <summary>出力先に残している世代の 1 つ。</summary>
	public sealed class AssetchelBuildRecord
	{
		internal AssetchelBuildRecord(string id, IReadOnlyDictionary<string, string> versions)
		{
			Id = id;
			Versions = versions;
		}

		/// <summary>焼いた日時（UTC の yyyyMMdd-HHmmss）。同じ秒に焼いたものには <c>-1</c> から番号を付ける。</summary>
		public string Id { get; }

		/// <summary>パッケージの名前から、目録のハッシュ。</summary>
		public IReadOnlyDictionary<string, string> Versions { get; }
	}

	/// <summary>null の項目は設定に従う。</summary>
	public sealed class AssetchelBuildOptions
	{
		/// <summary>絶対パスか、プロジェクト直下からの相対。</summary>
		public string Output;
		public int? HistoryCount;
	}

	/// <summary>焼く処理の並び（Scriptable Build Pipeline のタスク）。<see cref="AssetchelBuilder.ConfiguringTasks"/> で組み替える。</summary>
	public sealed class AssetchelBuildTasks
	{
		internal AssetchelBuildTasks(AssetchelSettings settings, string set, BuildTarget target)
		{
			Settings = settings;
			Set = set;
			Target = target;
		}

		public AssetchelSettings Settings { get; }
		public string Set { get; }
		public BuildTarget Target { get; }
		public List<IBuildTask> Tasks { get; } = new List<IBuildTask>();

		/// <summary><typeparamref name="T"/> のタスクが無ければ例外。</summary>
		public void InsertBefore<T>(IBuildTask task) where T : IBuildTask
		{
			Tasks.Insert(IndexOf<T>(), task);
		}

		/// <summary><typeparamref name="T"/> のタスクが無ければ例外。</summary>
		public void InsertAfter<T>(IBuildTask task) where T : IBuildTask
		{
			Tasks.Insert(IndexOf<T>() + 1, task);
		}

		int IndexOf<T>() where T : IBuildTask
		{
			var index = Tasks.FindIndex(task => task is T);
			return index >= 0 ? index : throw new InvalidOperationException("No build task: " + typeof(T).Name);
		}
	}

	/// <summary>バンドルを焼き、パッケージごとの目録を書き出す。目録の形式は Documentation~/catalog-format.md。</summary>
	public static class AssetchelBuilder
	{
		public const string LayoutFileName = "layout.txt";

		/// <summary>出力先に残している世代の記録。1 行に 1 世代で、古い順。</summary>
		public const string BuildsFileName = "assetchel_builds.txt";

		internal const string PartialSuffix = "~partial";
		const string VersionExtension = ".version";
		const string BuildIdFormat = "yyyyMMdd-HHmmss";
		public const string BuiltinShaderBundleName = "builtin_shaders";

		/// <summary>焼く前に呼ぶ。既定の組み替え（組み込みシェーダーを集める）の後に、登録した順に呼ぶ。</summary>
		public static event Action<AssetchelBuildTasks> ConfiguringTasks;

		static string ProjectRoot => Directory.GetParent(Application.dataPath).FullName;

		/// <summary>全セットを今のビルドターゲットで焼く。</summary>
		public static void BuildAll()
		{
			var settings = RequireSettings();
			foreach (var set in settings.BuildSets)
			{
				Build(settings, set, EditorUserBuildSettings.activeBuildTarget);
			}
		}

		public static AssetchelBuildResult Build(string set, AssetchelBuildOptions options = null)
		{
			return Build(RequireSettings(), set, EditorUserBuildSettings.activeBuildTarget, options);
		}

		public static string OutputFor(AssetchelSettings settings, string set, BuildTarget target)
		{
			return Path.Combine(ProjectRoot, settings.OutputRoot, target.ToString(), set);
		}

		internal static string ResolveOutput(AssetchelSettings settings, string set, BuildTarget target, AssetchelBuildOptions options)
		{
			var output = options?.Output != null ? Path.GetFullPath(Path.Combine(ProjectRoot, options.Output)) : OutputFor(settings, set, target);
			// 末尾の区切りの有無で、同じ出力先が別の場所に見えないようにする
			var root = Path.GetPathRoot(output) ?? "";
			var trimmed = output.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return trimmed.Length > root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length ? trimmed : output;
		}

		/// <summary>絶対パスか、プロジェクト直下からの相対。</summary>
		static string FullPath(string path)
		{
			return Path.GetFullPath(Path.Combine(ProjectRoot, path));
		}

		static AssetchelSettings RequireSettings()
		{
			return AssetchelSettings.Find()
				?? throw new InvalidOperationException("AssetchelSettings not found. Create one from Assets/Create/Assetchel/Settings.");
		}

		public static AssetchelBuildResult Build(AssetchelSettings settings, string set, BuildTarget target, AssetchelBuildOptions options = null)
		{
			if (Array.IndexOf(settings.BuildSets, set) < 0)
			{
				throw new ArgumentException("Unknown set: " + set, nameof(set));
			}
			var watch = Stopwatch.StartNew();
			var packages = PackageGraph.From(settings);
			var plan = AssetchelBuildPlan.Create(settings, set);
			if (plan.Bundles.Count == 0)
			{
				throw new InvalidOperationException("No assets in the set: " + set);
			}
			var plannedRaws = PlanRaws(settings, set, packages);
			AssetchelBuildPlan.CheckKeys(AssetchelBuildPlan.KeyedItems(plan.Explicit.Concat(plan.Resources))
				.Concat(plannedRaws.Select(r => new KeyedItem(r.Package, r.Key, r.Variants, r.Path, true))), set);
			foreach (var warning in plan.Warnings)
			{
				Debug.LogWarning("Assetchel: " + warning);
			}
			var output = ResolveOutput(settings, set, target, options);
			var historyCount = Math.Max(0, options?.HistoryCount ?? settings.HistoryCount);

			var staging = Path.Combine(ProjectRoot, "Temp", "AssetchelStaging", target.ToString(), set);
			if (Directory.Exists(staging))
			{
				Retry(staging, () => Directory.Delete(staging, true));
			}
			Directory.CreateDirectory(staging);
			var results = BuildBundles(CreateTasks(settings, set, target), plan, staging);
			// タスクが足したバンドル（組み込みシェーダーなど）は計画に無い
			foreach (var name in results.BundleInfos.Keys.Where(name => !plan.Bundles.ContainsKey(name)))
			{
				plan.GetOrAdd(name, "build task: " + name);
			}
			var dependencies = Closures(results);
			AssignPackages(plan, name => dependencies[name], packages);

			// 途中で失敗しても出力先を変えないよう、別のフォルダーに書き終えてから置く
			var building = Path.Combine(ProjectRoot, "Temp", "AssetchelBuilding", target.ToString(), set);
			if (Directory.Exists(building))
			{
				Retry(building, () => Directory.Delete(building, true));
			}
			Directory.CreateDirectory(building);
			var published = new Dictionary<string, BundleData>(StringComparer.Ordinal);
			string id;
			string[] changed;
			try
			{
				var cryptos = new Dictionary<string, IAssetchelCrypto>(StringComparer.Ordinal);
				IAssetchelCrypto Crypto(string package)
				{
					if (!cryptos.TryGetValue(package, out var crypto))
					{
						cryptos[package] = crypto = CreateCrypto(settings, package);
					}
					return crypto;
				}

				foreach (var bundle in plan.Bundles.Values.OrderBy(b => b.Name, StringComparer.Ordinal))
				{
					var encryption = bundle.Explicit ? bundle.Rule.Data.Encryption : AssetchelEncryption.Default;
					bundle.Encrypted = encryption == AssetchelEncryption.On || encryption == AssetchelEncryption.Default && settings.Encrypt;
					var source = Path.Combine(staging, bundle.Name);
					var (_, hash, bytes) = Publish(source, bundle.Name, CatalogData.BundleExtension, building,
						bundle.Encrypted ? Crypto(bundle.Package) : null, AssetchelHash.OfFile);
					published.Add(bundle.Name, new BundleData
					{
						Name = bundle.Name,
						Hash = hash,
						Bytes = bytes,
						Scene = bundle.Scene,
						Encrypted = bundle.Encrypted,
						Crc = results.BundleInfos[bundle.Name].Crc,
					});
				}

				var raws = PublishRaws(plannedRaws, building, Crypto);
				foreach (var package in packages.Names)
				{
					WriteCatalog(set, package, plan, published, dependencies, raws, packages, building);
				}
				WriteLayout(plan, building);
				WriteFilesList(building);

				// Editor が開いたままだと、Windows では版のファイルを書き換えることも、古い世代のファイルを消すこともできない
				AssetchelEditor.CloseBundlesUnder(output);
				var previous = PreviousOutput.Read(output);
				var builds = ReadBuilds(output);
				id = NewBuildId(builds);
				Place(output, building, builds.Append(new AssetchelBuildRecord(id, CurrentVersions(building))).ToArray());
				changed = Directory.GetFiles(building)
					.Select(Path.GetFileName)
					.Where(name => name != LayoutFileName && name != CatalogRegistry.FilesListName)
					.Where(name => previous.IsChanged(name, Path.Combine(output, name)))
					.OrderBy(name => name, StringComparer.Ordinal)
					.ToArray();
			}
			catch
			{
				TryDeleteDirectory(building);
				throw;
			}
			TryDeleteDirectory(building);

			var result = new AssetchelBuildResult
			{
				Set = set,
				OutputPath = output,
				BundleCount = published.Count,
				TotalBytes = published.Values.Sum(b => b.Bytes),
				Packages = packages.Names.ToArray(),
				BuildId = id,
				ChangedFiles = changed,
			};
			// 出力はもう置き終えているので、古い世代を消せなくてもビルドは失敗にしない
			Compact(output, historyCount);

			watch.Stop();
			result.Seconds = watch.Elapsed.TotalSeconds;
			Debug.Log($"Assetchel: built [{set}] {result.BundleCount} bundles / {result.TotalBytes / 1048576.0:F1} MB / "
				+ $"{result.Seconds:F1} s / packages {string.Join(", ", result.Packages)} / changed {result.ChangedFiles.Length} files\n  {output}");
			return result;
		}

		internal static AssetchelBuildTasks CreateTasks(AssetchelSettings settings, string set, BuildTarget target)
		{
			var tasks = new AssetchelBuildTasks(settings, set, target);
			tasks.Tasks.AddRange(DefaultBuildTasks.Create(DefaultBuildTasks.Preset.AssetBundleCompatible));
			AddBuiltinShaders(tasks);
			ConfiguringTasks?.Invoke(tasks);
			return tasks;
		}

		/// <summary>
		/// SBP の AssetBundleBuiltInShaderExtraction と同じタスクを同じ所に足す。CreateBuiltInShadersBundle は、
		/// 組み込みのものが 1 つも無いと配置の情報が作られずに例外で止まるので使わない。
		/// </summary>
		static void AddBuiltinShaders(AssetchelBuildTasks tasks)
		{
			if (!tasks.Settings.BuiltinShaders)
			{
				return;
			}
			tasks.InsertBefore<PostDependencyCallback>(new CreateBuiltInBundle(BuiltinShaderBundleName));
			tasks.InsertAfter<GenerateBundlePacking>(new UpdateBundleObjectLayout());
		}

		static IBundleBuildResults BuildBundles(AssetchelBuildTasks tasks, AssetchelBuildPlan plan, string staging)
		{
			var settings = tasks.Settings;
			var target = tasks.Target;
			var builds = plan.Bundles.Values
				.OrderBy(b => b.Name, StringComparer.Ordinal)
				.Select(b => new AssetBundleBuild { assetBundleName = b.Name, assetNames = b.Assets.ToArray() })
				.ToArray();
			var parameters = new BundleBuildParameters(target, BuildPipeline.GetBuildTargetGroup(target), staging)
			{
				BundleCompression = settings.Compression switch
				{
					AssetchelCompression.LZMA => BuildCompression.LZMA,
					AssetchelCompression.Uncompressed => BuildCompression.Uncompressed,
					_ => BuildCompression.LZ4,
				},
			};
			var code = ContentPipeline.BuildAssetBundles(parameters, new BundleBuildContent(builds), out var results, tasks.Tasks);
			if (code < ReturnCode.Success)
			{
				throw new InvalidOperationException("Bundle build failed: " + code);
			}
			return results;
		}

		static Dictionary<string, string[]> Closures(IBundleBuildResults results)
		{
			var closures = new Dictionary<string, string[]>(StringComparer.Ordinal);
			foreach (var name in results.BundleInfos.Keys)
			{
				var found = new SortedSet<string>(StringComparer.Ordinal);
				var stack = new Stack<string>(results.BundleInfos[name].Dependencies ?? Array.Empty<string>());
				while (stack.Count > 0)
				{
					var next = stack.Pop();
					if (next == name || !found.Add(next))
					{
						continue;
					}
					foreach (var dependency in results.BundleInfos[next].Dependencies ?? Array.Empty<string>())
					{
						stack.Push(dependency);
					}
				}
				closures.Add(name, found.ToArray());
			}
			return closures;
		}

		/// <summary>自動バンドルとシェーダーのバンドルは、参照するパッケージのうち、ほかの全部が依存しているものに入れる。</summary>
		internal static void AssignPackages(AssetchelBuildPlan plan, Func<string, string[]> dependenciesOf, PackageGraph packages)
		{
			var referrers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
			foreach (var bundle in plan.Bundles.Values.Where(b => b.Explicit))
			{
				var package = bundle.Rule.Data.Package;
				if (!packages.Contains(package))
				{
					throw new InvalidOperationException($"Unknown package: {package} ({bundle.Rule.Origin} / {bundle.Rule.Folder})");
				}
				bundle.Package = package;
				foreach (var dependency in dependenciesOf(bundle.Name))
				{
					if (plan.Bundles[dependency].Explicit)
					{
						continue;
					}
					if (!referrers.TryGetValue(dependency, out var set))
					{
						referrers[dependency] = set = new HashSet<string>(StringComparer.Ordinal);
					}
					set.Add(package);
				}
			}

			foreach (var bundle in plan.Bundles.Values.Where(b => !b.Explicit))
			{
				if (!referrers.TryGetValue(bundle.Name, out var set) || set.Count == 0)
				{
					throw new InvalidOperationException("An auto bundle is not referenced by any package: " + bundle.Name);
				}
				var common = set.FirstOrDefault(candidate => set.All(other => other == candidate || packages.DependsOn(other, candidate)));
				bundle.Package = common ?? throw new InvalidOperationException(
					$"No common package for {bundle.Name}: referenced from {string.Join(", ", set)}. "
					+ "Place it with a rule or add a package dependency.");
			}

			foreach (var bundle in plan.Bundles.Values)
			{
				foreach (var dependency in dependenciesOf(bundle.Name))
				{
					var target = plan.Bundles[dependency].Package;
					if (target != bundle.Package && !packages.DependsOn(bundle.Package, target))
					{
						throw new InvalidOperationException(
							$"Bundle depends on a package it does not depend on: {bundle.Package}/{bundle.Name} -> {target}/{dependency}");
					}
				}
			}
		}

		/// <summary>ハッシュは暗号化した後の中身から取る。</summary>
		static (string FileName, string Hash, long Bytes) Publish(
			string source, string name, string extension, string output, IAssetchelCrypto crypto, Func<string, string> hashOf)
		{
			var path = source;
			string temporary = null;
			try
			{
				if (crypto != null)
				{
					temporary = Path.Combine(ProjectRoot, "Temp", "AssetchelStaging", "encrypt.tmp");
					using (var input = File.OpenRead(source))
					using (var target = File.Create(temporary))
					{
						crypto.Encrypt(input, target);
					}
					path = temporary;
				}
				var hash = hashOf(path);
				var fileName = CatalogData.FileNameOf(name, hash, extension);
				File.Copy(path, Path.Combine(output, fileName), true);
				var bytes = new FileInfo(path).Length;
				return (fileName, hash, bytes);
			}
			finally
			{
				if (temporary != null && File.Exists(temporary))
				{
					File.Delete(temporary);
				}
			}
		}

		internal sealed class PlannedRaw
		{
			public string Package;

			/// <summary>絶対パス。</summary>
			public string File;

			/// <summary>プロジェクト直下からの相対パス。</summary>
			public string Path;
			public string Key;
			public string[] Variants;
			public bool Encrypted;
		}

		/// <summary>ファイルは書かない。焼き始める前に規則の誤りで止めるため、書くのとは分ける。</summary>
		internal static List<PlannedRaw> PlanRaws(AssetchelSettings settings, string set, PackageGraph packages)
		{
			var raws = new List<PlannedRaw>();
			foreach (var rule in settings.Raws ?? Array.Empty<AssetchelRawRule>())
			{
				if (rule.BuildSets != null && rule.BuildSets.Length > 0 && Array.IndexOf(rule.BuildSets, set) < 0)
				{
					continue;
				}
				if (!packages.Contains(rule.Package))
				{
					throw new InvalidOperationException($"Unknown package: {rule.Package} (raw data {rule.Folder})");
				}
				if (rule.Key == AssetchelKeyMode.None)
				{
					throw new InvalidOperationException("Raw data needs a key. Set Key to FileName or RelativePath: " + rule.Folder);
				}
				var folder = string.IsNullOrEmpty(rule.Folder) ? null : Path.Combine(ProjectRoot, rule.Folder);
				if (folder == null || !Directory.Exists(folder))
				{
					throw new DirectoryNotFoundException("Raw data folder not found: " + rule.Folder);
				}
				var encrypted = rule.Encryption == AssetchelEncryption.On || rule.Encryption == AssetchelEncryption.Default && settings.Encrypt;
				foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
				{
					// .gitkeep や .DS_Store のように、置いた覚えの無いものが配信に混ざらないようにする
					if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal))
					{
						continue;
					}
					var path = rule.Folder.TrimEnd('/') + "/" + Path.GetRelativePath(folder, file).Replace('\\', '/');
					var (key, variants) = AssetchelBuildPlan.MakeKey(settings, rule.Key, null, rule.Folder.TrimEnd('/'), path);
					raws.Add(new PlannedRaw
					{
						Package = rule.Package,
						File = file,
						Path = path,
						Key = key,
						Variants = variants,
						Encrypted = encrypted,
					});
				}
			}
			return raws;
		}

		static List<(string Package, RawData Data)> PublishRaws(List<PlannedRaw> planned, string output, Func<string, IAssetchelCrypto> crypto)
		{
			var raws = new List<(string, RawData)>();
			foreach (var raw in planned)
			{
				var (fileName, hash, bytes) = Publish(raw.File, AssetchelBuildPlan.Sanitize(raw.Key), Path.GetExtension(raw.File), output,
					raw.Encrypted ? crypto(raw.Package) : null, AssetchelMd5.OfFile);
				raws.Add((raw.Package, new RawData
				{
					Key = raw.Key,
					FileName = fileName,
					Hash = hash,
					Bytes = bytes,
					Encrypted = raw.Encrypted,
					Variants = raw.Variants,
				}));
			}
			return raws;
		}

		static void WriteCatalog(
			string set,
			string package,
			AssetchelBuildPlan plan,
			Dictionary<string, BundleData> published,
			Dictionary<string, string[]> dependencies,
			List<(string Package, RawData Data)> raws,
			PackageGraph packages,
			string output)
		{
			var bundles = plan.Bundles.Values
				.Where(b => b.Package == package)
				.OrderBy(b => b.Name, StringComparer.Ordinal)
				.Select(b => published[b.Name])
				.ToArray();

			var used = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
			foreach (var dependency in packages.DirectDependencies(package))
			{
				used[dependency] = new SortedDictionary<string, string>(StringComparer.Ordinal);
			}
			foreach (var bundle in bundles)
			{
				foreach (var dependency in dependencies[bundle.Name])
				{
					var owner = plan.Bundles[dependency].Package;
					if (owner == package)
					{
						continue;
					}
					if (!used.TryGetValue(owner, out var names))
					{
						used[owner] = names = new SortedDictionary<string, string>(StringComparer.Ordinal);
					}
					names[dependency] = published[dependency].Hash;
				}
			}

			// 番号の振り方は目録の形式で決めている。このパッケージのものの後に、DependsOn の並びで続ける
			var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
			foreach (var bundle in bundles)
			{
				numbers.Add(bundle.Name, numbers.Count);
			}
			foreach (var names in used.Values)
			{
				foreach (var name in names.Keys)
				{
					numbers.Add(name, numbers.Count);
				}
			}
			var sets = new List<DependencySetData>();
			var setNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
			foreach (var bundle in bundles)
			{
				var members = dependencies[bundle.Name].Select(name => numbers[name]).ToArray();
				if (members.Length == 0)
				{
					bundle.DependencySet = -1;
					continue;
				}
				var setKey = string.Join(",", members);
				if (!setNumbers.TryGetValue(setKey, out var number))
				{
					setNumbers.Add(setKey, number = sets.Count);
					sets.Add(new DependencySetData { Bundles = members });
				}
				bundle.DependencySet = number;
			}

			var data = new CatalogData
			{
				Format = CatalogData.CurrentFormat,
				Package = package,
				Set = set,
				UnityVersion = Application.unityVersion,
				Bundles = bundles,
				DependencySets = sets.ToArray(),
				Entries = plan.Explicit
					.Where(a => a.Key != null && plan.Bundles[a.Bundle].Package == package)
					.OrderBy(a => a.Key, StringComparer.Ordinal)
					.ThenBy(a => string.Join(",", a.Variants), StringComparer.Ordinal)
					.Select(a => new EntryData
					{
						Key = a.Key,
						Guid = AssetDatabase.AssetPathToGUID(a.Path),
						AssetName = a.Path,
						Type = AssetDatabase.GetMainAssetTypeAtPath(a.Path)?.Name,
						Bundle = numbers[a.Bundle],
						Variants = a.Variants,
					})
					.ToArray(),
				Raws = raws.Where(r => r.Package == package).Select(r => r.Data).ToArray(),
				DependsOn = used.Select(pair => new DependencyData
				{
					Package = pair.Key,
					Bundles = pair.Value.Select(b => new BundleRefData { Name = b.Key, Hash = b.Value }).ToArray(),
				}).ToArray(),
			};
			var json = JsonUtility.ToJson(data, true);
			var hash = AssetchelHash.OfText(json);
			File.WriteAllText(Path.Combine(output, CatalogRegistry.CatalogFileName(package, hash)), json, new UTF8Encoding(false));
			File.WriteAllText(Path.Combine(output, package + ".version"), hash, new UTF8Encoding(false));
		}

		static void WriteLayout(AssetchelBuildPlan plan, string output)
		{
			var text = new StringBuilder();
			text.Append("# asset\trule\tbundle\tpackage\tkey\n");
			foreach (var asset in plan.Explicit.OrderBy(a => a.Path, StringComparer.Ordinal))
			{
				text.Append(asset.Path).Append('\t').Append(asset.Rule.Folder).Append('\t').Append(asset.Bundle).Append('\t')
					.Append(plan.Bundles[asset.Bundle].Package).Append('\t').Append(asset.Key ?? "")
					.Append(asset.Variants.Length > 0 ? " [" + string.Join(",", asset.Variants) + "]" : "").Append('\n');
			}
			foreach (var pair in plan.Dependencies.OrderBy(p => p.Key, StringComparer.Ordinal))
			{
				text.Append(pair.Key).Append("\t(dependency)\t").Append(pair.Value).Append('\t')
					.Append(plan.Bundles[pair.Value].Package).Append('\t').Append('\n');
			}
			foreach (var asset in plan.Resources.OrderBy(a => a.Path, StringComparer.Ordinal))
			{
				text.Append(asset.Path).Append('\t').Append(asset.Rule.Folder).Append('\t').Append('\t')
					.Append(AssetchelBuildPlan.ResourcesPackage).Append('\t').Append(asset.Key ?? "")
					.Append(asset.Variants.Length > 0 ? " [" + string.Join(",", asset.Variants) + "]" : "").Append('\n');
			}
			File.WriteAllText(Path.Combine(output, LayoutFileName), text.ToString(), new UTF8Encoding(false));
		}

		/// <summary>同梱の置き場を列挙できない端末（Android の StreamingAssets は APK の中）が、何が同梱されているかを知るのに使う。</summary>
		static void WriteFilesList(string output)
		{
			var names = Directory.GetFiles(output)
				.Select(Path.GetFileName)
				.Where(name => name != CatalogRegistry.FilesListName && name != LayoutFileName)
				.OrderBy(name => name, StringComparer.Ordinal);
			File.WriteAllText(Path.Combine(output, CatalogRegistry.FilesListName), string.Join("\n", names) + "\n", new UTF8Encoding(false));
		}

		/// <summary>名前にハッシュを含まないファイル。ほかのファイルは、名前が同じなら中身も同じ。</summary>
		static bool HasFixedName(string name)
		{
			return name.EndsWith(VersionExtension, StringComparison.Ordinal) || name == LayoutFileName || name == CatalogRegistry.FilesListName
				|| name == BuildsFileName;
		}

		/// <summary>
		/// 書き終えたものを出力先に置く。前の世代のファイルは残し、無いものを書き足してから、世代の記録、版のファイル、一覧の順に書き換える。
		/// 失敗したら、書き足したものを消し、書き換えたものを戻す。
		/// </summary>
		static void Place(string output, string building, AssetchelBuildRecord[] builds)
		{
			Directory.CreateDirectory(output);
			var names = Directory.GetFiles(building).Select(Path.GetFileName).ToArray();
			var writes = new List<(string Name, byte[] Bytes)> { (BuildsFileName, EncodeBuilds(builds)) };
			writes.AddRange(names
				.Where(name => name.EndsWith(VersionExtension, StringComparison.Ordinal))
				.OrderBy(name => name, StringComparer.Ordinal)
				.Concat(new[] { LayoutFileName, CatalogRegistry.FilesListName }.Where(names.Contains))
				.Select(name => (name, File.ReadAllBytes(Path.Combine(building, name)))));
			// 設定から外したパッケージの版のファイルは消す。その目録とファイルは、世代を消すときに消える
			writes.AddRange(CurrentVersions(output).Keys
				.Select(package => package + VersionExtension)
				.Where(name => !names.Contains(name))
				.Select(name => (name, (byte[])null)));
			var added = new List<string>();
			var rewritten = new List<(string Path, byte[] Before)>();
			try
			{
				foreach (var name in names.Where(name => !HasFixedName(name)).OrderBy(name => name, StringComparer.Ordinal))
				{
					var source = Path.Combine(building, name);
					var target = Path.Combine(output, name);
					var exists = File.Exists(target);
					// 大きさが違うのは、書きかけで残ったもの。正しい中身に直すだけで、失敗しても戻さない
					if (exists && new FileInfo(target).Length == new FileInfo(source).Length)
					{
						continue;
					}
					Put(target, temporary => File.Copy(source, temporary, true));
					if (!exists)
					{
						added.Add(target);
					}
				}
				Rewrite(output, writes, rewritten);
			}
			catch
			{
				Restore(added, rewritten);
				throw;
			}
		}

		/// <summary>中身が null のものは消す。書き換えたものは、戻せるよう前の中身を <paramref name="rewritten"/> に足す。</summary>
		static void Rewrite(string output, IEnumerable<(string Name, byte[] Bytes)> writes, List<(string Path, byte[] Before)> rewritten)
		{
			foreach (var (name, after) in writes)
			{
				var target = Path.Combine(output, name);
				var before = File.Exists(target) ? File.ReadAllBytes(target) : null;
				if (after == null)
				{
					if (before != null)
					{
						Retry(target, () => File.Delete(target));
						rewritten.Add((target, before));
					}
					continue;
				}
				if (before != null && before.SequenceEqual(after))
				{
					continue;
				}
				Put(target, temporary => File.WriteAllBytes(temporary, after));
				rewritten.Add((target, before));
			}
		}

		/// <summary>書きかけのファイルを出力先に残さないよう、隣に書いてから置き換える。</summary>
		static void Put(string target, Action<string> write)
		{
			var temporary = target + PartialSuffix;
			try
			{
				Retry(temporary, () => write(temporary));
				if (File.Exists(target))
				{
					Retry(target, () => File.Replace(temporary, target, null));
				}
				else
				{
					Retry(target, () => File.Move(temporary, target));
				}
			}
			finally
			{
				TryDeleteFile(temporary);
			}
		}

		/// <summary>元の例外を隠さないよう、戻せなくても投げない。</summary>
		static void Restore(List<string> added, List<(string Path, byte[] Before)> rewritten)
		{
			for (var i = rewritten.Count - 1; i >= 0; i--)
			{
				var (path, before) = rewritten[i];
				try
				{
					if (before == null)
					{
						Retry(path, () => File.Delete(path));
					}
					else
					{
						Put(path, temporary => File.WriteAllBytes(temporary, before));
					}
				}
				catch (Exception exception)
				{
					Debug.LogError($"Assetchel: cannot restore {path}: {exception.Message}");
				}
			}
			foreach (var path in added)
			{
				TryDeleteFile(path);
			}
		}

		/// <summary>出力先に残している世代。古い順。</summary>
		public static AssetchelBuildRecord[] ReadBuilds(string output)
		{
			output = FullPath(output);
			var path = Path.Combine(output, BuildsFileName);
			if (File.Exists(path))
			{
				return File.ReadAllLines(path).Where(line => line.Length > 0).Select(line => ParseBuild(path, line)).ToArray();
			}
			// 記録の無い出力（前の形式）は、今の版を 1 つの世代とみなす
			var versions = CurrentVersions(output);
			if (versions.Count == 0)
			{
				return Array.Empty<AssetchelBuildRecord>();
			}
			var stamp = Directory.GetFiles(output, "*" + VersionExtension).Max(File.GetLastWriteTimeUtc);
			return new[] { new AssetchelBuildRecord(stamp.ToString(BuildIdFormat), versions) };
		}

		static AssetchelBuildRecord ParseBuild(string path, string line)
		{
			var cells = line.Split('\t');
			var versions = new SortedDictionary<string, string>(StringComparer.Ordinal);
			foreach (var cell in cells.Skip(1))
			{
				var separator = cell.IndexOf('=');
				if (separator <= 0 || versions.ContainsKey(cell.Substring(0, separator)))
				{
					throw new FormatException($"Invalid line in {path}: {line}");
				}
				versions.Add(cell.Substring(0, separator), cell.Substring(separator + 1));
			}
			return new AssetchelBuildRecord(cells[0], versions);
		}

		static byte[] EncodeBuilds(IEnumerable<AssetchelBuildRecord> builds)
		{
			var text = new StringBuilder();
			foreach (var build in builds)
			{
				text.Append(build.Id);
				foreach (var pair in build.Versions)
				{
					text.Append('\t').Append(pair.Key).Append('=').Append(pair.Value);
				}
				text.Append('\n');
			}
			return new UTF8Encoding(false).GetBytes(text.ToString());
		}

		static string NewBuildId(AssetchelBuildRecord[] builds)
		{
			var stamp = DateTime.UtcNow.ToString(BuildIdFormat);
			var id = stamp;
			for (var i = 1; builds.Any(build => build.Id == id); i++)
			{
				id = stamp + "-" + i;
			}
			return id;
		}

		/// <summary>版のファイルが指す目録のハッシュ。</summary>
		static SortedDictionary<string, string> CurrentVersions(string folder)
		{
			var versions = new SortedDictionary<string, string>(StringComparer.Ordinal);
			if (Directory.Exists(folder))
			{
				foreach (var path in Directory.GetFiles(folder, "*" + VersionExtension))
				{
					versions.Add(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path).Trim());
				}
			}
			return versions;
		}

		/// <summary>目録と、目録が指すファイルの名前を足す。読めない目録があれば false。</summary>
		static bool AddFilesOf(string output, IReadOnlyDictionary<string, string> versions, HashSet<string> files)
		{
			var readable = true;
			foreach (var pair in versions)
			{
				var catalog = CatalogRegistry.CatalogFileName(pair.Key, pair.Value);
				files.Add(catalog);
				try
				{
					var data = CatalogData.Parse(File.ReadAllText(Path.Combine(output, catalog)));
					files.UnionWith(data.Bundles.Select(bundle => CatalogData.FileNameOf(bundle.Name, bundle.Hash, CatalogData.BundleExtension)));
					files.UnionWith(data.Raws.Select(raw => raw.FileName));
				}
				catch (Exception exception) when (exception is IOException || exception is FormatException || exception is ArgumentException)
				{
					Debug.LogWarning($"Assetchel: cannot read the catalog {catalog}: {exception.Message}");
					readable = false;
				}
			}
			return readable;
		}

		/// <summary>世代が使うファイルの一覧（同梱の置き場に書くもの）。</summary>
		static string[] FilesOf(string output, IReadOnlyDictionary<string, string> versions)
		{
			var files = new HashSet<string>(StringComparer.Ordinal);
			if (!AddFilesOf(output, versions, files))
			{
				throw new InvalidOperationException("Cannot read the catalogs of the build in " + output);
			}
			files.UnionWith(versions.Keys.Select(package => package + VersionExtension));
			return files.OrderBy(name => name, StringComparer.Ordinal).ToArray();
		}

		static byte[] EncodeFilesList(IEnumerable<string> names)
		{
			return new UTF8Encoding(false).GetBytes(string.Join("\n", names) + "\n");
		}

		/// <summary>今の世代のほかに <paramref name="historyCount"/> 個の世代を残し、それより古い世代と、書きかけで残ったファイルを消す。</summary>
		public static void Compact(string output, int historyCount)
		{
			output = FullPath(output);
			if (!Directory.Exists(output))
			{
				return;
			}
			AssetchelEditor.CloseBundlesUnder(output);
			var builds = ReadBuilds(output);
			var count = Math.Max(0, historyCount) + 1;
			if (builds.Length > count)
			{
				var removed = builds.Take(builds.Length - count).ToArray();
				var kept = builds.Skip(builds.Length - count).ToArray();
				Put(Path.Combine(output, BuildsFileName), temporary => File.WriteAllBytes(temporary, EncodeBuilds(kept)));
				Forget(output, removed, kept);
			}
			foreach (var path in Directory.GetFiles(output, "*" + PartialSuffix))
			{
				TryDeleteFile(path);
			}
		}

		/// <summary>
		/// 世代を消す。今の世代を消したときは、版のファイルと一覧を一つ前の世代に戻し、<c>layout.txt</c> を消す（焼かないと作れない）。
		/// </summary>
		public static void RemoveBuild(string output, string id)
		{
			output = FullPath(output);
			var builds = ReadBuilds(output);
			var index = Array.FindIndex(builds, build => build.Id == id);
			if (index < 0)
			{
				throw new ArgumentException($"Unknown build: {id} in {output}", nameof(id));
			}
			if (builds.Length == 1)
			{
				throw new InvalidOperationException("Cannot remove the only build: " + id);
			}
			AssetchelEditor.CloseBundlesUnder(output);
			var kept = builds.Where((_, i) => i != index).ToArray();
			var writes = new List<(string Name, byte[] Bytes)>();
			if (index == builds.Length - 1)
			{
				var current = kept[kept.Length - 1].Versions;
				writes.AddRange(current.Select(pair => (pair.Key + VersionExtension, new UTF8Encoding(false).GetBytes(pair.Value))));
				writes.AddRange(CurrentVersions(output).Keys
					.Where(package => !current.ContainsKey(package))
					.Select(package => (package + VersionExtension, (byte[])null)));
				writes.Add((CatalogRegistry.FilesListName, EncodeFilesList(FilesOf(output, current))));
				writes.Add((LayoutFileName, null));
			}
			writes.Add((BuildsFileName, EncodeBuilds(kept)));
			var rewritten = new List<(string Path, byte[] Before)>();
			try
			{
				Rewrite(output, writes, rewritten);
			}
			catch
			{
				Restore(new List<string>(), rewritten);
				throw;
			}
			Forget(output, new[] { builds[index] }, kept);
		}

		/// <summary>
		/// 消した世代だけが使っていたファイルを消す。残す世代と今の版の目録が指すものは消さない。どの世代も指さないファイルには触らない。
		/// 消せなかったものは警告して残す。
		/// </summary>
		static void Forget(string output, AssetchelBuildRecord[] removed, AssetchelBuildRecord[] kept)
		{
			var keep = new HashSet<string>(StringComparer.Ordinal);
			var readable = AddFilesOf(output, CurrentVersions(output), keep);
			foreach (var build in kept)
			{
				readable &= AddFilesOf(output, build.Versions, keep);
			}
			if (!readable)
			{
				Debug.LogWarning("Assetchel: some catalogs of the kept builds cannot be read, so no files were deleted: " + output);
				return;
			}
			var drop = new HashSet<string>(StringComparer.Ordinal);
			foreach (var build in removed)
			{
				AddFilesOf(output, build.Versions, drop);
			}
			// 目録は最後に消す。途中で止まっても、残った目録から何を消すかが分かる
			foreach (var name in drop.Where(name => !keep.Contains(name)).OrderBy(name => name.EndsWith(".json", StringComparison.Ordinal) ? 1 : 0))
			{
				TryDeleteFile(Path.Combine(output, name));
			}
		}

		/// <summary>
		/// 今の世代のファイルだけを、同梱の置き場（StreamingAssets など）に写す。前に写したもののうち、今の世代に無いものは消す。
		/// </summary>
		public static void ExportCurrent(string output, string destination)
		{
			output = FullPath(output);
			destination = FullPath(destination);
			if (string.Equals(output.TrimEnd('/', '\\'), destination.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
			{
				throw new ArgumentException("The destination is the output itself: " + destination, nameof(destination));
			}
			var versions = CurrentVersions(output);
			if (versions.Count == 0)
			{
				throw new InvalidOperationException("No build in " + output);
			}
			var names = FilesOf(output, versions);
			foreach (var name in names.Where(name => !File.Exists(Path.Combine(output, name))))
			{
				throw new FileNotFoundException("A file of the current build is missing: " + name, Path.Combine(output, name));
			}

			Directory.CreateDirectory(destination);
			var list = Path.Combine(destination, CatalogRegistry.FilesListName);
			var exported = File.Exists(list) ? File.ReadAllLines(list).Where(line => line.Length > 0).ToArray() : Array.Empty<string>();
			foreach (var name in names.OrderBy(name => HasFixedName(name) ? 1 : 0).ThenBy(name => name, StringComparer.Ordinal))
			{
				var source = Path.Combine(output, name);
				var target = Path.Combine(destination, name);
				if (!HasFixedName(name) && File.Exists(target) && new FileInfo(target).Length == new FileInfo(source).Length)
				{
					continue;
				}
				Put(target, temporary => File.Copy(source, temporary, true));
			}
			Put(list, temporary => File.WriteAllBytes(temporary, EncodeFilesList(names)));
			foreach (var name in exported.Except(names, StringComparer.Ordinal))
			{
				TryDeleteFile(Path.Combine(destination, name));
				TryDeleteFile(Path.Combine(destination, name + ".meta"));
			}
		}

		static readonly int[] RetryDelays = { 100, 200, 400, 800, 1600 };

		/// <summary>ほかのプロセスが少しの間ファイルを開いていることがあるので、待ってやり直す。</summary>
		static void Retry(string path, Action action)
		{
			for (var attempt = 0; ; attempt++)
			{
				try
				{
					action();
					return;
				}
				catch (Exception exception) when (attempt < RetryDelays.Length && IsBusy(exception))
				{
					Debug.LogWarning($"Assetchel: retrying in {RetryDelays[attempt]} ms: {path}: {exception.Message}");
					Thread.Sleep(RetryDelays[attempt]);
				}
			}
		}

		static bool IsBusy(Exception exception)
		{
			return exception is UnauthorizedAccessException
				|| exception is IOException && !(exception is FileNotFoundException || exception is DirectoryNotFoundException || exception is PathTooLongException);
		}

		/// <summary>元の例外を隠さないよう、消せなくても投げない。</summary>
		static void TryDeleteDirectory(string path)
		{
			try
			{
				if (Directory.Exists(path))
				{
					Retry(path, () => Directory.Delete(path, true));
				}
			}
			catch (Exception exception)
			{
				Debug.LogWarning($"Assetchel: cannot delete {path}: {exception.Message}");
			}
		}

		static void TryDeleteFile(string path)
		{
			try
			{
				if (File.Exists(path))
				{
					Retry(path, () => File.Delete(path));
				}
			}
			catch (Exception exception)
			{
				Debug.LogWarning($"Assetchel: cannot delete {path}: {exception.Message}");
			}
		}

		/// <summary>差分を作るのに要る、置く前の出力。</summary>
		sealed class PreviousOutput
		{
			readonly HashSet<string> m_Names = new HashSet<string>(StringComparer.Ordinal);
			readonly Dictionary<string, string> m_Versions = new Dictionary<string, string>(StringComparer.Ordinal);

			public static PreviousOutput Read(string output)
			{
				var previous = new PreviousOutput();
				if (Directory.Exists(output))
				{
					foreach (var path in Directory.GetFiles(output))
					{
						var name = Path.GetFileName(path);
						previous.m_Names.Add(name);
						if (name.EndsWith(VersionExtension, StringComparison.Ordinal))
						{
							previous.m_Versions.Add(name, File.ReadAllText(path));
						}
					}
				}
				return previous;
			}

			/// <summary>ハッシュを名前に含むものは名前で比べる。版のファイルは名前が変わらないので中身で比べる。</summary>
			public bool IsChanged(string name, string path)
			{
				return !m_Names.Contains(name) || m_Versions.TryGetValue(name, out var before) && before != File.ReadAllText(path);
			}
		}

		internal static IAssetchelCrypto CreateCrypto(AssetchelSettings settings, string package)
		{
			var definition = settings.Packages.FirstOrDefault(p => p.Name == package);
			var typeName = !string.IsNullOrEmpty(definition?.Crypto) ? definition.Crypto : settings.Crypto;
			var type = Type.GetType(typeName ?? "");
			if (type == null || !typeof(IAssetchelCrypto).IsAssignableFrom(type))
			{
				throw new InvalidOperationException($"Crypto type not found for package '{package}': {typeName}");
			}
			try
			{
				return (IAssetchelCrypto)Activator.CreateInstance(type);
			}
			catch (MissingMethodException exception)
			{
				throw new InvalidOperationException($"Crypto type has no parameterless constructor for package '{package}': {typeName}", exception);
			}
		}

		internal sealed class PackageGraph
		{
			readonly Dictionary<string, string[]> m_Direct = new Dictionary<string, string[]>(StringComparer.Ordinal);

			public IEnumerable<string> Names => m_Direct.Keys;

			public static PackageGraph From(AssetchelSettings settings)
			{
				var graph = new PackageGraph();
				foreach (var package in settings.Packages)
				{
					if (string.IsNullOrEmpty(package.Name) || graph.m_Direct.ContainsKey(package.Name))
					{
						throw new InvalidOperationException("Package name is empty or duplicated: " + package.Name);
					}
					graph.m_Direct.Add(package.Name, package.DependsOn ?? Array.Empty<string>());
				}
				foreach (var pair in graph.m_Direct)
				{
					foreach (var dependency in pair.Value)
					{
						if (!graph.m_Direct.ContainsKey(dependency))
						{
							throw new InvalidOperationException($"Depends on an unknown package: {pair.Key} -> {dependency}");
						}
					}
					if (graph.DependsOn(pair.Key, pair.Key))
					{
						throw new InvalidOperationException("Circular package dependency: " + pair.Key);
					}
				}
				return graph;
			}

			public bool Contains(string package) => package != null && m_Direct.ContainsKey(package);

			public IEnumerable<string> DirectDependencies(string package) => m_Direct[package];

			/// <summary>間接の依存も見る。</summary>
			public bool DependsOn(string from, string to)
			{
				var visited = new HashSet<string>(StringComparer.Ordinal);
				var stack = new Stack<string>(m_Direct[from]);
				while (stack.Count > 0)
				{
					var next = stack.Pop();
					if (next == to)
					{
						return true;
					}
					if (visited.Add(next))
					{
						foreach (var dependency in m_Direct[next])
						{
							stack.Push(dependency);
						}
					}
				}
				return false;
			}
		}
	}
}