using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Assetchel.Editor
{
	/// <summary>
	/// Player のビルドの前に Resources の一覧を作って <see cref="Folder"/> に置き、ビルドの後に消す。
	/// Editor では一覧を作らず、規則から求めたものを <see cref="AssetLoader"/> に渡す。
	/// </summary>
	internal sealed class AssetchelResourcesList : IPreprocessBuildWithReport, IPostprocessBuildWithReport
	{
		/// <summary>一覧を置くフォルダー。Assetchel が作って消すので、ほかのものを置かない。</summary>
		public const string Folder = "Assets/AssetchelGenerated";

		public const string ResourcesFolder = Folder + "/Resources";
		public const string FilePath = ResourcesFolder + "/" + ResourceRegistry.ListPath + ".json";

		static ResourceRegistry s_Current;

		public int callbackOrder => 0;

		public void OnPreprocessBuild(BuildReport report)
		{
			Delete();
			ResourceListData data;
			try
			{
				data = Collect(AssetchelSettings.Find());
			}
			catch (InvalidOperationException error)
			{
				throw new BuildFailedException("Assetchel: cannot make the Resources list. " + error.Message);
			}
			if (data != null)
			{
				Write(data);
				Debug.Log($"Assetchel: wrote the Resources list ({data.Entries.Length} entries) for the player build: {FilePath}");
			}
		}

		public void OnPostprocessBuild(BuildReport report)
		{
			Delete();
		}

		[InitializeOnLoadMethod]
		static void Install()
		{
			AssetLoader.EditorResources = Current;
			// ビルドが途中で止まると後処理が呼ばれず、一覧が残ることがある
			EditorApplication.delayCall += () =>
			{
				if (!BuildPipeline.isBuildingPlayer)
				{
					Delete();
				}
			};
		}

		/// <summary>規則に Resources のものが無ければ null。規則の誤りは例外。</summary>
		internal static ResourceListData Collect(AssetchelSettings settings)
		{
			if (settings == null || !AssetchelBuildPlan.HasResourcesRules(settings))
			{
				return null;
			}
			return ToData(AssetchelBuildPlan.CreateExplicit(settings, null).Resources);
		}

		internal static ResourceListData ToData(IEnumerable<PlannedAsset> resources)
		{
			return new ResourceListData
			{
				Format = ResourceListData.CurrentFormat,
				Entries = resources
					.Where(a => a.Key != null)
					.OrderBy(a => a.Key, StringComparer.Ordinal)
					.ThenBy(a => string.Join(",", a.Variants), StringComparer.Ordinal)
					.Select(a => new ResourceEntryData
					{
						Key = a.Key,
						Guid = AssetDatabase.AssetPathToGUID(a.Path),
						Path = a.ResourcePath,
						Type = AssetDatabase.GetMainAssetTypeAtPath(a.Path)?.Name,
						Variants = a.Variants,
					})
					.ToArray(),
			};
		}

		/// <summary>
		/// Editor の <see cref="AssetLoader"/> が使う表。プロジェクトが変わるまで覚えておく。
		/// Resources の規則が無いときは、規則の誤りがあっても空にする（今までの読み込みを止めない。誤りはビルドで知らせる）。
		/// </summary>
		static ResourceRegistry Current()
		{
			if (s_Current != null)
			{
				return s_Current;
			}
			var settings = AssetchelSettings.Find();
			bool hasRules;
			try
			{
				hasRules = settings != null && AssetchelBuildPlan.HasResourcesRules(settings);
			}
			catch (InvalidOperationException)
			{
				hasRules = false;
			}
			s_Current = hasRules ? new ResourceRegistry(Collect(settings)) : ResourceRegistry.Empty;
			return s_Current;
		}

		internal static void Invalidate()
		{
			s_Current = null;
		}

		static void Write(ResourceListData data)
		{
			foreach (var (parent, name) in new[] { ("Assets", "AssetchelGenerated"), (Folder, "Resources") })
			{
				if (!AssetDatabase.IsValidFolder(parent + "/" + name))
				{
					AssetDatabase.CreateFolder(parent, name);
				}
			}
			File.WriteAllText(FilePath, JsonUtility.ToJson(data, true), new UTF8Encoding(false));
			AssetDatabase.ImportAsset(FilePath, ImportAssetOptions.ForceSynchronousImport);
		}

		internal static void Delete()
		{
			if (File.Exists(FilePath))
			{
				AssetDatabase.DeleteAsset(FilePath);
			}
			foreach (var folder in new[] { ResourcesFolder, Folder })
			{
				if (AssetDatabase.IsValidFolder(folder) && Directory.GetFileSystemEntries(folder).Length == 0)
				{
					AssetDatabase.DeleteAsset(folder);
				}
			}
		}
	}
}