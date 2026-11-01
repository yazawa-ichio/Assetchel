using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Assetchel.Logger;
using UnityEngine;

namespace Assetchel
{
	internal sealed partial class AssetchelRuntime
	{
		/// <summary>表に足す前の形で持ち、適用するまで差し替えない。</summary>
		readonly Dictionary<string, PreparedPackage> m_PendingUpdates = new Dictionary<string, PreparedPackage>(StringComparer.Ordinal);

		/// <summary>更新の適用とパッケージの削除で増える。ファイルの状態を持ち続けるもの（一括ダウンロード）が、古くなったと知るのに使う。</summary>
		public int PackagesVersion { get; private set; }

		/// <summary>連結の前に呼ぶ。</summary>
		public void SetPackageRoot(string package, string localRoot, string remoteBaseUrl, HashSet<string> localFiles, IAssetchelCrypto crypto)
		{
			m_PackageRoots[package] = new PackageRoot
			{
				LocalRoot = localRoot,
				RemoteBaseUrl = remoteBaseUrl,
				LocalFiles = localFiles ?? new HashSet<string>(StringComparer.Ordinal),
				Crypto = crypto,
			};
		}

		public string RemoteBaseUrlFor(string package) => RemoteFor(package);

		public void ForgetPackageRoot(string package)
		{
			m_PackageRoots.Remove(package);
		}

		public PackageInfo AddPackage(CatalogData data, string catalogHash)
		{
			return AddPackage(CatalogRegistry.Prepare(data, catalogHash));
		}

		public PackageInfo AddPackage(PreparedPackage prepared)
		{
			var package = m_Registry.Commit(prepared);
			CreateStates(package);
			Log.Info("add package {0} (catalog {1}, bundles {2})", package.Name, package.CatalogHash, package.Bundles.Count);
			return package;
		}

		void CreateStates(PackageInfo package)
		{
			foreach (var info in package.Bundles)
			{
				while (m_Bundles.Count <= info.Index)
				{
					m_Bundles.Add(null);
				}
				var fileName = info.FileName;
				var status = InitialStatus(package.Name, fileName, out var builtin);
				// 暗号化していないバンドルは、URL の置き場からでも Unity がそのまま開ける
				var copyFrom = CopyFromFor(package.Name, builtin && info.Encrypted, fileName, ref builtin, ref status);
				m_Bundles[info.Index] = new BundleState
				{
					Info = info,
					Bytes = info.Bytes,
					Encrypted = info.Encrypted,
					Package = package.Name,
					Builtin = builtin,
					CopyFrom = copyFrom,
					Status = WebMode ? BundleStatus.Missing : status,
				};
			}
			foreach (var info in package.Raws)
			{
				var status = InitialStatus(package.Name, info.FileName, out var builtin);
				var copyFrom = CopyFromFor(package.Name, builtin, info.FileName, ref builtin, ref status);
				m_Raws[info] = new RawState
				{
					Info = info,
					Bytes = info.Bytes,
					Encrypted = info.Encrypted,
					Package = package.Name,
					Builtin = builtin,
					CopyFrom = copyFrom,
					Status = WebMode ? BundleStatus.Missing : status,
				};
			}
		}

		/// <summary>
		/// 同梱の置き場が URL で写す設定なら、写す元を返す。そのファイルは取得した置き場のものとして扱う。
		/// </summary>
		string CopyFromFor(string package, bool needsFile, string fileName, ref bool builtin, ref BundleStatus status)
		{
			if (!needsFile || WebMode || Tuning.BuiltinUrlFiles != AssetBuiltinUrlFiles.CopyToCache || string.IsNullOrEmpty(m_Setup.CacheRoot)
				|| !m_PackageRoots.TryGetValue(package, out var root) || !BuiltinUrl.IsUrl(root.LocalRoot))
			{
				return null;
			}
			builtin = false;
			status = m_CachedFiles.Contains(fileName) ? BundleStatus.Local : BundleStatus.Missing;
			return root.LocalRoot;
		}

		/// <summary>
		/// 依存されているか、そのパッケージから読んだものが残っていれば失敗。閉じ待ちはその場で閉じる。
		/// </summary>
		public void RemovePackage(string name)
		{
			if (!m_Registry.TryGetPackage(name, out var package))
			{
				throw new InvalidOperationException("Package is not added: " + name);
			}
			if (m_Registry.IsDependedOn(name))
			{
				throw new InvalidOperationException("Cannot remove a package that other packages depend on: " + name);
			}
			RequireUnused(PackageFiles(package), "Cannot remove the package");
			Retire(package);
			m_Registry.Remove(package);
			m_PackageRoots.Remove(name);
			PackagesVersion++;
			Log.Info("remove package {0}", name);
		}

		/// <summary>
		/// 閉じ待ちはその場で閉じる。手元に来るのを待たれているファイル（一括ダウンロード、生データ）も使用中とする。
		/// </summary>
		void RequireUnused(IEnumerable<FileState> files, string what)
		{
			var targets = new HashSet<FileState>(files);
			var used = targets
				.Where(f => f.LocalWaiters.Count > 0
					|| f is BundleState b && (b.RefCount > 0 || b.Status == BundleStatus.Opening || b.Waiting.Count > 0))
				.Select(f => f.Label)
				.ToArray();
			if (used.Length > 0)
			{
				throw new InvalidOperationException($"{what}. Files are still in use: {string.Join(", ", used.Take(5))}");
			}
			UnloadUnused(targets.Contains);
		}

		/// <summary>取得中のものは打ち切る。<paramref name="carried"/> に入れたものは残す。</summary>
		void Retire(PackageInfo package, ICollection<BundleState> carried = null)
		{
			foreach (var info in package.Bundles)
			{
				var bundle = m_Bundles[info.Index];
				if (bundle == null)
				{
					continue;
				}
				if (carried != null && carried.Contains(bundle))
				{
					m_Bundles[info.Index] = null;
					continue;
				}
				bundle.Download?.Abort();
				m_DownloadStage.RemovePending(bundle);
				m_RetryWait.Remove(bundle);
				RemoveCloseWait(bundle);
				m_Bundles[info.Index] = null;
			}
			foreach (var info in package.Raws)
			{
				if (m_Raws.Remove(info, out var raw))
				{
					raw.Download?.Abort();
					m_DownloadStage.RemovePending(raw);
					m_RetryWait.Remove(raw);
				}
			}
		}

		public void StageUpdate(PreparedPackage update)
		{
			m_PendingUpdates[update.Package.Name] = update;
			Log.Info("stage update {0} (catalog {1})", update.Package.Name, update.Package.CatalogHash);
		}

		public long UpdateDownloadBytes(PreparedPackage update)
		{
			var package = update.Package;
			long bytes = 0;
			foreach (var bundle in package.Bundles)
			{
				if (!IsFileLocal(package.Name, bundle.FileName))
				{
					bytes += bundle.Bytes;
				}
			}
			foreach (var raw in package.Raws)
			{
				if (!IsFileLocal(package.Name, raw.FileName))
				{
					bytes += raw.Bytes;
				}
			}
			return bytes;
		}

		bool IsFileLocal(string package, string fileName)
		{
			return InitialStatus(package, fileName, out _) == BundleStatus.Local;
		}

		/// <summary>
		/// 中身が変わるバンドルが使われていれば失敗。適用しないパッケージが、変わるバンドルに依存していても失敗。
		/// </summary>
		public void ApplyUpdates(IReadOnlyList<string> names)
		{
			var updates = new Dictionary<string, PreparedPackage>(StringComparer.Ordinal);
			foreach (var name in names)
			{
				if (!m_PendingUpdates.TryGetValue(name, out var update))
				{
					throw new InvalidOperationException("No staged update. Call CheckUpdateAsync first: " + name);
				}
				if (!m_Registry.TryGetPackage(name, out _))
				{
					throw new InvalidOperationException("Package is not added: " + name);
				}
				updates.Add(name, update);
			}

			foreach (var other in m_Registry.Packages)
			{
				if (updates.ContainsKey(other.Name))
				{
					continue;
				}
				foreach (var dependency in other.DependsOn)
				{
					if (!updates.TryGetValue(dependency.Package, out var update))
					{
						continue;
					}
					foreach (var used in dependency.Bundles)
					{
						if (!update.BundlesByName.TryGetValue(used.Name, out var next) || next.Hash != used.Hash)
						{
							throw new InvalidOperationException(
								$"{other.Name} uses a changed bundle of {dependency.Package}. Update {other.Name} together: {used.Name}");
						}
					}
				}
			}

			// 外した後に足し直せないと、パッケージが外れたまま戻せなくなるので、外す前に確かめる
			m_Registry.CheckReplace(updates.Values);

			// 変わらないバンドルは、開いたまま新しい目録へ引き継ぐ。生データは状態を作り直すので、待たれていれば使用中とする
			var changed = new List<FileState>();
			var carried = new Dictionary<string, BundleState>(StringComparer.Ordinal);
			foreach (var pair in updates)
			{
				m_Registry.TryGetPackage(pair.Key, out var current);
				foreach (var info in current.Bundles)
				{
					if (!pair.Value.BundlesByName.TryGetValue(info.Name, out var next) || next.Hash != info.Hash)
					{
						changed.Add(m_Bundles[info.Index]);
					}
					else
					{
						carried.Add(info.Name, m_Bundles[info.Index]);
					}
				}
				foreach (var info in current.Raws)
				{
					changed.Add(m_Raws[info]);
				}
			}
			RequireUnused(changed, "Cannot apply the update");

			// 依存される側から外し、依存する側から足し直すと順番が崩れるので、全部外してから依存の順に足す
			var removed = new List<PackageInfo>();
			foreach (var name in updates.Keys)
			{
				m_Registry.TryGetPackage(name, out var current);
				removed.Add(current);
			}
			foreach (var package in removed.OrderByDescending(p => DependencyDepth(p.DependsOn)))
			{
				Retire(package, carried.Values);
				m_Registry.Remove(package);
			}
			PackagesVersion++;
			var versions = new List<(string Package, string Hash)>();
			foreach (var pair in updates.OrderBy(p => DependencyDepth(p.Value.Package.DependsOn)))
			{
				var added = m_Registry.Commit(pair.Value);
				CreateStates(added);
				foreach (var info in added.Bundles)
				{
					if (carried.TryGetValue(info.Name, out var state))
					{
						state.Info = info;
						m_Bundles[info.Index] = state;
						RekeyCached(state, added);
					}
				}
				m_PendingUpdates.Remove(pair.Key);
				versions.Add((pair.Key, added.CatalogHash));
				Log.Info("apply update {0} (catalog {1})", pair.Key, added.CatalogHash);
			}
			Log.Debug("bundles kept open across the update {0}", carried.Count);
			if (!string.IsNullOrEmpty(m_Setup.CacheRoot))
			{
				// 表はもう切り替わっているので、書けなくても例外にはせず、この起動中は新しい版で続ける。
				// 記録を書けていれば次の起動で書き終え、書けていなければ次の起動は前の版で始まる
				try
				{
					CatalogRegistry.WriteVersions(m_Setup.CacheRoot, versions);
				}
				catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
				{
					RaiseError(AssetchelErrorKind.Storage, string.Join(", ", versions.Select(v => v.Package)), exception);
				}
			}

			// 更新しなかったパッケージの依存は、外した古いバンドルを指したままになっている
			foreach (var other in m_Registry.Packages)
			{
				if (!updates.ContainsKey(other.Name))
				{
					m_Registry.Relink(other);
				}
			}
		}

		/// <summary>引き継いだバンドルの読み込み済みの表を、新しい目録のエントリに付け替える。</summary>
		void RekeyCached(BundleState state, PackageInfo package)
		{
			var cached = state.Cached.ToArray();
			state.Cached.Clear();
			foreach (var (entry, type) in cached)
			{
				var next = package.Entries.FirstOrDefault(e => e.Key == entry.Key && e.Bundle == state.Info && e.Variants.SequenceEqual(entry.Variants));
				if (next != null)
				{
					RekeyCachedAsset((entry, type), (next, type));
					state.Cached.Add((next, type));
				}
				else
				{
					RemoveCached((entry, type));
				}
			}
		}

		int DependencyDepth(DependencyData[] dependsOn)
		{
			var depth = 0;
			foreach (var dependency in dependsOn)
			{
				if (m_Registry.TryGetPackage(dependency.Package, out var package))
				{
					depth = Math.Max(depth, DependencyDepth(package.DependsOn) + 1);
				}
				else
				{
					depth = Math.Max(depth, 1);
				}
			}
			return depth;
		}

		public long GetDownloadSize(string name)
		{
			if (!m_Registry.TryGetPackage(name, out var package))
			{
				throw new InvalidOperationException("Package is not added: " + name);
			}
			// 同梱から写すものは端末の中のことなので、取る大きさに数えない
			return PackageFiles(package)
				.Where(f => f.CopyFrom == null && (f.Status == BundleStatus.Missing || f.Status == BundleStatus.Downloading))
				.Sum(f => f.Bytes);
		}

		IEnumerable<FileState> PackageFiles(PackageInfo package)
		{
			foreach (var info in package.Bundles)
			{
				yield return m_Bundles[info.Index];
			}
			foreach (var info in package.Raws)
			{
				yield return m_Raws[info];
			}
		}

		public PredownloadContext CreatePredownload(IReadOnlyList<string> packages, IReadOnlyList<string> keys)
		{
			if (WebMode)
			{
				throw new NotSupportedException("WebMode keeps no local files, so files cannot be downloaded in advance");
			}
			var files = new List<FileState>();
			var seen = new HashSet<FileState>();
			void Add(FileState file)
			{
				if (!IsLocalStatus(file) && file.CopyFrom == null && seen.Add(file))
				{
					files.Add(file);
				}
			}
			foreach (var name in packages ?? Array.Empty<string>())
			{
				if (!m_Registry.TryGetPackage(name, out var package))
				{
					throw new InvalidOperationException("Package is not added: " + name);
				}
				foreach (var file in PackageFiles(package))
				{
					Add(file);
				}
			}
			foreach (var key in keys ?? Array.Empty<string>())
			{
				if (TryGetEntry(key, out var entry))
				{
					foreach (var state in StatesOf(entry.Bundle))
					{
						Add(state);
					}
				}
				else if (TryGetRaw(key, out var raw))
				{
					Add(raw);
				}
				else
				{
					throw new AssetKeyNotFoundException(key);
				}
			}
			return new PredownloadContext(this, files);
		}

		/// <summary>目録に無いファイルを消す。開いているバンドルと取得中のファイルは消さない。</summary>
		/// <returns>消した数。</returns>
		public int CleanCache()
		{
			var root = m_Setup.CacheRoot;
			if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
			{
				return 0;
			}
			var keep = new HashSet<string>(StringComparer.Ordinal) { CatalogRegistry.SwitchFileName, CatalogRegistry.AppFileName };
			foreach (var package in m_Registry.Packages)
			{
				keep.Add(package.Name + ".version");
				keep.Add(CatalogRegistry.CatalogFileName(package.Name, package.CatalogHash));
				foreach (var bundle in package.Bundles)
				{
					keep.Add(bundle.FileName);
				}
				foreach (var raw in package.Raws)
				{
					keep.Add(raw.FileName);
				}
			}
			foreach (var update in m_PendingUpdates)
			{
				keep.Add(CatalogRegistry.CatalogFileName(update.Key, update.Value.Package.CatalogHash));
			}
			foreach (var file in AllFiles())
			{
				if (file.Download != null && file.DownloadPart != null)
				{
					keep.Add(Path.GetFileName(file.DownloadPart));
				}
			}
			// パスを渡した生データは、目録から外れていても持ち主が手放すまで残す
			keep.UnionWith(m_HeldFiles.Keys);

			var removed = 0;
			foreach (var path in Directory.GetFiles(root))
			{
				var name = Path.GetFileName(path);
				if (keep.Contains(name))
				{
					continue;
				}
				try
				{
					File.Delete(path);
					m_CachedFiles.Remove(name);
					removed++;
				}
				catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
				{
					// 開いているファイルは消せない。次の機会に回す
				}
			}
			Log.Info("clean cache, removed {0} files", removed);
			return removed;
		}
	}
}