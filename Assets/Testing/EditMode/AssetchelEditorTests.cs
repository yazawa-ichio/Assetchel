using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Assetchel.Testing;
using Assetchel.Testing.Editor;
using Assetchel;
using Assetchel.Editor;
using Assetchel.Graph;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Assetchel.Tests
{
	/// <summary>
	/// Editor の読み元（プロジェクト / 焼いたもの）、<see cref="AssetchelEditor"/>、インスペクタ、一覧、ビルドの世代、
	/// Play モード外の AssetGraph を通す。
	/// </summary>
	/// <remarks>
	/// 素材と焼いたものは、テストの前に <see cref="AssetchelFixture.EnsureDevelopment"/> が作る。
	/// プロジェクトに無いアセットは用意しにくいので、焼いたものから読む経路は「常に焼いたものから読む」パッケージで通す。
	/// </remarks>
	[PrebuildSetup(typeof(EnsureFixture))]
	public sealed class AssetchelEditorTests
	{
		/// <summary>テストの前に、テスト用の素材と出力が無いか古ければ作る。</summary>
		public sealed class EnsureFixture : IPrebuildSetup
		{
			public void Setup()
			{
				AssetchelFixture.EnsureDevelopment();
			}
		}

		[Serializable]
		sealed class CatalogView
		{
			public EntryView[] Entries = Array.Empty<EntryView>();
		}

		[Serializable]
		sealed class EntryView
		{
			public string Key;
			public string Type;
			public string[] Variants = Array.Empty<string>();
		}

		AssetchelSettings m_Settings;
		IAssetchelEditorHook m_SavedHook;

		static string Development(AssetchelSettings settings)
		{
			var root = AssetchelBuilder.OutputFor(settings, "development", BuildTarget.StandaloneWindows64);
			if (!File.Exists(Path.Combine(root, "base.version")))
			{
				Assert.Fail("Built output not found: " + root);
			}
			return root;
		}

		static string FirstKey(string root, string package, string type)
		{
			var hash = File.ReadAllText(Path.Combine(root, package + ".version")).Trim();
			var catalog = JsonUtility.FromJson<CatalogView>(File.ReadAllText(Path.Combine(root, package + "_" + hash + ".json")));
			return catalog.Entries.First(e => e.Type == type && e.Variants.Length == 0).Key;
		}

		static string Guid(string path) => AssetDatabase.AssetPathToGUID(path);

		static string JaGreeting => AssetchelFixture.LocalizedFolder + "/ja/greeting.txt";

		/// <summary>
		/// プロジェクトのアセットそのものか。バンドルから読んだものも AssetDatabase.Contains は true を返すので、実体で比べる。
		/// </summary>
		static bool IsProjectAsset(Object asset)
		{
			var path = AssetDatabase.GetAssetPath(asset);
			return !string.IsNullOrEmpty(path) && AssetDatabase.LoadAssetAtPath(path, asset.GetType()) == asset;
		}

		[SetUp]
		public void SetUp()
		{
			m_Settings = AssetchelSettings.Find();
			Assert.That(m_Settings, Is.Not.Null, "AssetchelSettings not found");
			AssetchelEditor.Shutdown();
			m_SavedHook = AssetLoader.EditorHook;
			UseBuiltPackages();
		}

		[TearDown]
		public void TearDown()
		{
			AssetchelEditor.Shutdown();
			AssetchelEditor.SetVariant("locale", null);
			AssetLoader.Shutdown();
			AssetLoader.ResetResources();
			AssetLoader.EditorHook = m_SavedHook;
		}

		sealed class BuiltPackagesHook : IAssetchelEditorHook
		{
			public string[] Packages;

			public bool UseAssetDatabaseInPlayMode => true;
			public bool ReadsBuilt(string package) => Array.IndexOf(Packages, package) >= 0;
		}

		/// <summary>焼いたものから読むパッケージを差し替える。初期化の前に呼ぶ。</summary>
		static void UseBuiltPackages(params string[] packages)
		{
			AssetLoader.EditorHook = new BuiltPackagesHook { Packages = packages };
		}

		void UseBuilt(params string[] builtPackages)
		{
			UseBuiltPackages(builtPackages);
			AssetchelEditor.Initialize(new AssetchelSetup
			{
				BuiltinRoot = Development(m_Settings),
				Crypto = new TestCrypto(),
			});
		}

		[Test]
		public void LoadsFromProjectByRuleKey()
		{
			var key = FirstKey(Development(m_Settings), "base", "Texture2D");
			var texture = AssetchelEditor.Load<Texture2D>(key);
			Assert.That(IsProjectAsset(texture), Is.True, "Not loaded from the project");
			Assert.That(AssetchelEditor.OpenBundleCount, Is.Zero);
		}

		[Test]
		public void FollowsVariantAndResolvesStaleKeyByGuid()
		{
			Assert.Throws<AssetKeyNotFoundException>(() => AssetchelEditor.Load<TextAsset>("greeting"), "Selected without a variant");
			AssetchelEditor.SetVariant("locale", "ja");
			Assert.That(AssetchelEditor.Load<TextAsset>("greeting").text, Is.EqualTo("こんにちは"));

			AssetchelEditor.SetVariant("locale", "en");
			Assert.That(AssetchelEditor.Load(new AssetRef<TextAsset>("greeting")).text, Is.EqualTo("Hello"));

			// キーが古くても、Editor が持つ GUID から引き直す
			Assert.That(AssetchelEditor.Load(new AssetRef<TextAsset>("old_greeting", Guid(JaGreeting))).text, Is.EqualTo("Hello"));
			Assert.Throws<AssetKeyNotFoundException>(() => AssetchelEditor.Load<TextAsset>("no_such_key"));
		}

		[Test]
		public void ReadsBuiltBundlesForPackagesThatAlwaysUseBuilt()
		{
			var root = Development(m_Settings);
			UseBuilt("base");
			var textureKey = FirstKey(root, "base", "Texture2D");
			var prefabKey = FirstKey(root, "base", "GameObject");

			var texture = AssetchelEditor.Load<Texture2D>(textureKey);
			Assert.That(IsProjectAsset(texture), Is.False, "Not loaded from the built bundle");
			Assert.That(texture.width, Is.GreaterThan(0), "Cannot read the encrypted bundle");

			var prefab = AssetchelEditor.Load<GameObject>(prefabKey);
			Assert.That(IsProjectAsset(prefab), Is.False);
			var materials = prefab.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).ToArray();
			Assert.That(materials, Is.Not.Empty);
			Assert.That(materials, Has.All.Not.Null, "Dependency bundles are not open");
			Assert.That(AssetchelEditor.OpenBundleCount, Is.GreaterThan(1));

			AssetchelEditor.UnloadAll();
			Assert.That(AssetchelEditor.OpenBundleCount, Is.Zero);
			Assert.That(texture == null, Is.True, "Loaded assets survived closing");
		}

		[Test]
		public void ReadsOnlyTheBuiltPackageFromBuilt()
		{
			var root = Development(m_Settings);
			UseBuilt("dlc_sound");
			AssetchelEditor.AddPackage("dlc_sound", AssetPackageSource.Local(root));
			var clip = AssetchelEditor.Load<AudioClip>(FirstKey(root, "dlc_sound", "AudioClip"));
			Assert.That(IsProjectAsset(clip), Is.False, "dlc_sound is not loaded from the built bundle");
			var texture = AssetchelEditor.Load<Texture2D>(FirstKey(root, "base", "Texture2D"));
			Assert.That(IsProjectAsset(texture), Is.True, "base is not loaded from the project");
		}

		[Test]
		public void BuiltPackageNeedsItsDependencies()
		{
			var error = Assert.Throws<InvalidOperationException>(() => AssetchelEditor.Initialize(new AssetchelSetup
			{
				Package = "dlc_sound",
				BuiltinRoot = Development(m_Settings),
				Crypto = new TestCrypto(),
			}));
			StringAssert.Contains("base", error.Message);
		}

		[UnityTest]
		public IEnumerator RefusesInPlayMode()
		{
			var key = FirstKey(Development(m_Settings), "base", "Texture2D");
			yield return new EnterPlayMode();
			Assert.Throws<InvalidOperationException>(() => AssetchelEditor.Load<Texture2D>(key));
			yield return new ExitPlayMode();
		}

		[Test]
		public void RuntimeOutsidePlayModeReadsProjectOrBuilt()
		{
			var root = Development(m_Settings);
			var key = FirstKey(root, "base", "Texture2D");
			var scope = new AssetScope();

			AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = root, Crypto = new TestCrypto() });
			var fromProject = AssetLoader.LoadAsync<Texture2D>(key, scope);
			Assert.That(fromProject.IsCompletedSuccessfully, Is.True, "Not completed synchronously outside Play mode");
			Assert.That(IsProjectAsset(fromProject.Result), Is.True);
			AssetLoader.Shutdown();

			UseBuiltPackages("base");
			AssetLoader.Initialize(new AssetchelSetup
			{
				BuiltinRoot = root,
				Crypto = new TestCrypto(),
			});
			var fromBuilt = AssetLoader.LoadAsync<Texture2D>(key, scope);
			Assert.That(fromBuilt.IsCompletedSuccessfully, Is.True, "Not completed synchronously outside Play mode");
			var texture = fromBuilt.Result;
			Assert.That(IsProjectAsset(texture), Is.False, "Not loaded from the built bundle");
			Assert.That(AssetchelEditor.OpenBundleCount, Is.GreaterThan(0));
			Assert.That(AssetLoader.LeaseCount, Is.Zero, "Counted outside Play mode");

			AssetLoader.Shutdown();
			Assert.That(AssetchelEditor.OpenBundleCount, Is.Zero, "Not closed by Shutdown");
			Assert.That(texture == null, Is.True);
			scope.Dispose();
		}

		[Test]
		public void EditorAndRuntimeShareOpenBundles()
		{
			var root = Development(m_Settings);
			var key = FirstKey(root, "base", "Texture2D");
			UseBuilt("base");
			var editorTexture = AssetchelEditor.Load<Texture2D>(key);

			// 同じバンドルは 2 つ開けないので共有する。実行時を止めても、Editor が使う分は閉じない
			UseBuiltPackages("base");
			AssetLoader.Initialize(new AssetchelSetup
			{
				BuiltinRoot = root,
				Crypto = new TestCrypto(),
			});
			var scope = new AssetScope();
			var runtimeTexture = AssetLoader.LoadAsync<Texture2D>(key, scope);
			Assert.That(runtimeTexture.IsCompletedSuccessfully, Is.True);
			AssetLoader.Shutdown();
			Assert.That(editorTexture != null, Is.True, "Closed a bundle the Editor still uses");
			scope.Dispose();
		}

		[Test]
		public void DrawerWarnsForNonEntriesAndStaleKeys()
		{
			var holder = ScriptableObject.CreateInstance<AssetRefHolder>();
			try
			{
				var serialized = new SerializedObject(holder);
				var property = serialized.FindProperty(nameof(AssetRefHolder.Text));
				var line = EditorGUIUtility.singleLineHeight;

				float HeightFor(string key, string guid)
				{
					property.FindPropertyRelative("m_Key").stringValue = key;
					property.FindPropertyRelative("m_EditorGuid").stringValue = guid;
					serialized.ApplyModifiedPropertiesWithoutUndo();
					return EditorGUI.GetPropertyHeight(property, GUIContent.none, true);
				}

				Assert.That(HeightFor("greeting", Guid(JaGreeting)), Is.EqualTo(line).Within(0.5f), "Warned for a public entry");
				Assert.That(HeightFor("", Guid(AssetchelFixture.SettingsPath)), Is.GreaterThan(line * 1.5f), "No warning for a non-entry");
				Assert.That(HeightFor("old_greeting", Guid(JaGreeting)), Is.GreaterThan(line * 1.5f), "No warning for a stale key");
			}
			finally
			{
				Object.DestroyImmediate(holder);
			}
		}

		[Test]
		public void LayoutMatchesBuiltPackages()
		{
			var root = Development(m_Settings);
			var rows = AssetchelLayoutWindow.Collect(m_Settings, "development", out var problem);
			Assert.That(problem, Is.Null);

			var built = File.ReadAllLines(Path.Combine(root, AssetchelBuilder.LayoutFileName))
				.Where(line => !line.StartsWith("#", StringComparison.Ordinal) && line.Length > 0)
				.Select(line => line.Split('\t'))
				.ToDictionary(cells => cells[0], cells => (Bundle: cells[2], Package: cells[3]));
			Assert.That(rows.Count, Is.EqualTo(built.Count));
			var mismatched = rows
				.Where(r => !built.TryGetValue(r.Asset, out var b) || b.Bundle != r.Bundle || b.Package != r.Package)
				.Select(r => $"{r.Asset}: {r.Bundle}/{r.Package}")
				.ToArray();
			Assert.That(mismatched, Is.Empty, "Layout differs from the build");
		}

		[Test]
		public void FixtureKeepsOnlyTheFilesOfTheCurrentBuild()
		{
			// BuildDevelopment は v2（英語のあいさつだけを変えたもの）→ v1 の順に同じ出力先へ焼き、v2 を書き出してから v2 の世代を消す
			var root = Development(m_Settings);
			Assert.That(AssetchelBuilder.ReadBuilds(root).Length, Is.EqualTo(1));
			var v1 = Listed(root);
			Assert.That(Names(root), Is.EquivalentTo(v1.Append(AssetchelBuilder.LayoutFileName).Append(FilesListName).Append(AssetchelBuilder.BuildsFileName)));

			var v2 = Path.Combine(Path.GetDirectoryName(root), "development-v2");
			var v2Hash = File.ReadAllText(Path.Combine(v2, "base.version")).Trim();
			Assert.That(Listed(v2).Except(v1), Is.EquivalentTo(new[]
			{
				"base_" + v2Hash + ".json",
				Directory.GetFiles(v2, "assets_testing_fixture_localized__en_*.bundle").Select(Path.GetFileName).Single(),
			}), "v2 should differ only in the changed bundle and the base catalog");
		}

		[Test]
		public void ReferencesCompareByKey()
		{
			var a = new AssetRef<Texture2D>("tex", "guid-a");
			var b = new AssetRef<Texture2D>("tex", "guid-b");
			Assert.That(a == b, Is.True, "Compared by GUID");
			Assert.That(a.Equals(new AssetRef<Texture2D>("other")), Is.False);
			Assert.That(new AssetRef<Texture2D>(null) == new AssetRef<Texture2D>(""), Is.True);
			Assert.That(default(AssetRef<Texture2D>) == new AssetRef<Texture2D>(""), Is.True);
			Assert.That(new HashSet<AssetRef<Texture2D>> { a, b }.Count, Is.EqualTo(1));

			var scenes = new Dictionary<SceneRef, int> { [new SceneRef("scene", "guid-a")] = 1 };
			Assert.That(scenes.ContainsKey(new SceneRef("scene", "guid-b")), Is.True);
			Assert.That(new SceneRef("scene") != new SceneRef("other"), Is.True);
			Assert.That(default(SceneRef) == new SceneRef(""), Is.True);
		}

		[Test]
		public void RulePatternsMatchRelativePathsAndSkipIgnoredExtensions()
		{
			var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
			try
			{
				settings.IgnoreExtensions = new[] { ".lighting" };
				var rule = new RuleSource
				{
					Folder = "Assets/Game",
					Origin = "test",
					Data = new AssetchelPackRuleData
					{
						Patterns = new[] { @"^ui/.*\.png$", "", @"\.wav$" },
						IgnoreExtensions = new[] { ".TMP" },
					},
				};
				var patterns = new Dictionary<RuleSource, System.Text.RegularExpressions.Regex>();
				bool Target(string path) => AssetchelBuildPlan.IsTarget(settings, rule, path, patterns);
				Assert.That(Target("Assets/Game/ui/icon.png"), Is.True);
				Assert.That(Target("Assets/Game/sound/hit.wav"), Is.True);
				Assert.That(Target("Assets/Game/model/icon.png"), Is.False, "Matched outside ui/");
				Assert.That(Target("Assets/Game/ui/icon.PNG"), Is.False, "Patterns should be case sensitive");
				Assert.That(Target("Assets/Game/ui/scene.lighting"), Is.False, "Ignored by the settings");
				Assert.That(Target("Assets/Game/sound/a.wav.tmp"), Is.False, "Ignored by the rule");

				rule.Data.Patterns = new[] { @"\.png$", "([" };
				patterns.Clear();
				var error = Assert.Throws<InvalidOperationException>(() => Target("Assets/Game/ui/icon.png"));
				Assert.That(error.Message, Does.Contain("line 2"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
			}
		}

		[Test]
		public void BuiltinShaderTaskGoesThroughTheTaskHook()
		{
			var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
			void RemoveBuiltinShaders(AssetchelBuildTasks tasks) =>
				tasks.Tasks.RemoveAll(task => task is UnityEditor.Build.Pipeline.Tasks.CreateBuiltInBundle);
			try
			{
				bool HasBuiltinShaders() => AssetchelBuilder.CreateTasks(settings, "development", BuildTarget.StandaloneWindows64).Tasks
					.Any(task => task is UnityEditor.Build.Pipeline.Tasks.CreateBuiltInBundle);
				Assert.That(settings.BuiltinShaders, Is.True, "Built-in shaders should be collected by default");
				Assert.That(HasBuiltinShaders(), Is.True);
				settings.BuiltinShaders = false;
				Assert.That(HasBuiltinShaders(), Is.False);

				// 口で組み替えられる
				settings.BuiltinShaders = true;
				AssetchelBuilder.ConfiguringTasks += RemoveBuiltinShaders;
				Assert.That(HasBuiltinShaders(), Is.False, "The hook could not remove the task");
			}
			finally
			{
				AssetchelBuilder.ConfiguringTasks -= RemoveBuiltinShaders;
				Object.DestroyImmediate(settings);
			}
		}

		[Test]
		public void LinkedShadersShareABundle()
		{
			var source = new Dictionary<string, string>
			{
				["Assets/A/a.shader"] = "Shader \"Game/A\" { SubShader { UsePass \"Game/B/MAIN\" } Fallback \"Game/C\" }",
				["Assets/B/b.shader"] = "Shader \"Game/B\" { SubShader { Pass { Name \"MAIN\" } } Fallback Off }",
				["Assets/B/c.shader"] = "Shader \"Game/C\" { Dependency \"BaseMapShader\" = \"Game/D\" }",
				["Assets/D/d.shader"] = "Shader \"Game/D\" { Fallback \"Hidden/InternalErrorShader\" }",
				["Assets/E/e.shader"] = "Shader \"Game/E\" { }",
			};
			string NameOf(string path) => "Game/" + Path.GetFileNameWithoutExtension(path).ToUpperInvariant();
			string GroupOf(string path) => path.StartsWith("Assets/A/") ? "shaders_a" : path.StartsWith("Assets/E/") ? "shaders_e" : "shaders";
			var bundles = AssetchelBuildPlan.GroupShaders(source.Keys.ToList(), NameOf, path => source[path], GroupOf);

			// A は B（UsePass）と C（Fallback）に、C は D（Dependency）につながる。またいだので、名前の順で最初の shaders にまとめる
			Assert.That(new[] { "Assets/A/a.shader", "Assets/B/b.shader", "Assets/B/c.shader", "Assets/D/d.shader" }.Select(p => bundles[p]),
				Is.All.EqualTo("shaders"));
			// つながりの無いものは、分け方のとおり
			Assert.That(bundles["Assets/E/e.shader"], Is.EqualTo("shaders_e"));
		}

		[Test]
		public void ConflictingBundleNamesFailThePlan()
		{
			// 英数字以外は落ちるので、日本語だけが違うフォルダは同じ名前になる
			const string root = "Assets/AssetchelNameConflict";
			try
			{
				foreach (var folder in new[] { root + "/武器", root + "/防具" })
				{
					Directory.CreateDirectory(folder);
					File.WriteAllText(folder + "/item.txt", folder);
				}
				AssetDatabase.Refresh();
				var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
				try
				{
					settings.Rules = new[]
					{
						new AssetchelFolderRule
						{
							Folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(root),
							Rule = new AssetchelPackRuleData { Grouping = AssetchelGrouping.Subfolder },
						},
					};
					var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CreateExplicit(settings, null));
					Assert.That(error.Message, Does.Contain("Bundle name conflict"));
				}
				finally
				{
					Object.DestroyImmediate(settings);
				}
			}
			finally
			{
				AssetDatabase.DeleteAsset(root);
			}
		}

		[Test]
		public void GraphLoadsOutsidePlayMode()
		{
			var root = Development(m_Settings);
			AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = root, Crypto = new TestCrypto() });
			AssetLoader.SetVariant("locale", "ja");
			var scope = new AssetScope();
			var rootRef = new AssetRef<GraphSample>("graph_a");
			var expanded = 0;
			using (AssetGraph.Register<TextAsset>((text, loader) => expanded++))
			{
				var task = AssetGraph.LoadAsync(rootRef, scope);
				Assert.That(task.IsCompletedSuccessfully, Is.True, "Not completed synchronously outside Play mode");
				var holder = task.Result;

				var a = holder.Resolve(rootRef);
				var b = holder.Resolve(a.Next[0]);
				Assert.That(holder.Resolve(b.Next[0]), Is.SameAs(a), "Cycle did not stop");
				Assert.That(holder.Resolve<TextAsset>("greeting").text, Is.EqualTo("こんにちは"));
				Assert.That(holder.Count, Is.EqualTo(3));
			}
			Assert.That(expanded, Is.EqualTo(1), "External registration was not called");

			var failed = AssetGraph.LoadAsync<TextAsset>("no_such_key", scope);
			Assert.That(failed.IsFaulted, Is.True);
			Assert.Throws<AssetKeyNotFoundException>(() => failed.GetAwaiter().GetResult());
			scope.Dispose();
		}

		/// <summary>暗号化の途中で失敗させる。ビルドは設定の型名から作るので公開する。</summary>
		public sealed class ThrowingCrypto : IAssetchelCrypto
		{
			public void Encrypt(Stream source, Stream destination) => throw new IOException(nameof(ThrowingCrypto));
			public Stream OpenRead(Stream encrypted) => throw new NotSupportedException();
		}

		/// <summary>規則アセットはプロジェクト全体から集まるので、素材のあいさつ（ja / en）が重ならないよう読み分けを合わせる。</summary>
		static AssetchelSettings TemporarySettings(params AssetchelFolderRule[] rules)
		{
			var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
			settings.Variants = new[]
			{
				new AssetchelVariant { Name = "locale", Values = new[] { "ja", "en" }, Detection = AssetchelVariantDetection.FolderName },
			};
			settings.Packages = new[]
			{
				new AssetchelPackageDefinition { Name = "base" },
				new AssetchelPackageDefinition { Name = "dlc", DependsOn = new[] { "base" } },
			};
			settings.Rules = rules;
			return settings;
		}

		static AssetchelFolderRule FolderRule(string folder, AssetchelGrouping grouping, string package = "base", string[] sets = null)
		{
			return new AssetchelFolderRule
			{
				Folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(folder),
				Rule = new AssetchelPackRuleData
				{
					Grouping = grouping,
					Key = AssetchelKeyMode.FileName,
					Package = package,
					BuildSets = sets ?? Array.Empty<string>(),
				},
			};
		}

		static void WriteAsset(string path, string text)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, text);
		}

		static string[] Snapshot(string folder)
		{
			return Directory.GetFiles(folder)
				.Select(file => Path.GetFileName(file) + ":" + new FileInfo(file).Length)
				.OrderBy(name => name, StringComparer.Ordinal)
				.ToArray();
		}

		/// <summary>世代の記録は焼くたびに変わるので除く。</summary>
		static string[] SnapshotWithoutBuilds(string folder)
		{
			return Snapshot(folder).Where(entry => !entry.StartsWith(AssetchelBuilder.BuildsFileName + ":", StringComparison.Ordinal)).ToArray();
		}

		const string FilesListName = "assetchel_files.txt";

		/// <summary>今の世代のファイル。</summary>
		static string[] Listed(string folder)
		{
			return File.ReadAllLines(Path.Combine(folder, FilesListName)).Where(line => line.Length > 0).ToArray();
		}

		static string[] Names(string folder)
		{
			return Directory.GetFiles(folder).Select(Path.GetFileName).ToArray();
		}

		static string BuildingFolder(BuildTarget target)
		{
			return Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Temp", "AssetchelBuilding", target.ToString(), "development");
		}

		[Test]
		public void FailedBuildKeepsThePreviousOutput()
		{
			const string work = "Temp/AssetchelFailedBuild";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				AssetchelBuilder.Build(settings, "development", target, options);
				var before = Snapshot(output);
				var beforeFiles = SnapshotWithoutBuilds(output);
				var raws = settings.Raws;

				// 焼く前に止まるもの
				settings.Raws = new[] { new AssetchelRawRule { Folder = work + "/NoSuchFolder" } };
				Assert.Throws<DirectoryNotFoundException>(() => AssetchelBuilder.Build(settings, "development", target, options));
				WriteAsset(work + "/Raw/checker.bin", "checker");
				settings.Raws = new[] { new AssetchelRawRule { Folder = work + "/Raw", Package = "dlc_sound" } };
				var conflict = Assert.Throws<InvalidOperationException>(() => AssetchelBuilder.Build(settings, "development", target, options));
				Assert.That(conflict.Message, Does.Contain("Key conflicts with another package"), "A raw key overlapping an entry of another package");

				// 書いている途中で止まるもの
				settings.Raws = raws;
				settings.Crypto = typeof(ThrowingCrypto).AssemblyQualifiedName;
				var error = Assert.Throws<IOException>(() => AssetchelBuilder.Build(settings, "development", target, options));
				Assert.That(error.Message, Is.EqualTo(nameof(ThrowingCrypto)));

				Assert.That(Snapshot(output), Is.EqualTo(before), "The previous output was changed");
				Assert.That(AssetchelBuilder.ReadBuilds(output).Length, Is.EqualTo(1), "A failed build was recorded");
				Assert.That(Directory.Exists(BuildingFolder(target)), Is.False, "The partial output was left");

				settings.Crypto = m_Settings.Crypto;
				var result = AssetchelBuilder.Build(settings, "development", target, options);
				Assert.That(result.ChangedFiles, Is.Empty, "Compared against a broken output");
				Assert.That(AssetchelBuilder.ReadBuilds(output).Select(b => b.Id).Last(), Is.EqualTo(result.BuildId));
				Assert.That(SnapshotWithoutBuilds(output), Is.EqualTo(beforeFiles));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void OldBuildsAreRemovedBeyondTheHistoryCount()
		{
			const string work = "Temp/AssetchelCompact";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 1 };
			var settings = Object.Instantiate(m_Settings);
			var fixedNames = new[] { AssetchelBuilder.LayoutFileName, FilesListName, AssetchelBuilder.BuildsFileName };
			try
			{
				AssetchelBuilder.Build(settings, "development", target, options);
				var a = Listed(output);
				// 暗号化を切り替えると、版のファイルの指す先がすべて変わる
				settings.Encrypt = !settings.Encrypt;
				var b = AssetchelBuilder.Build(settings, "development", target, options);
				var bFiles = Listed(output);
				Assert.That(b.ChangedFiles, Is.Not.Empty);
				Assert.That(b.ChangedFiles, Is.SubsetOf(bFiles));
				File.WriteAllText(Path.Combine(output, "README.md"), "not a build file");
				File.WriteAllText(Path.Combine(output, "left" + AssetchelBuilder.PartialSuffix), "");

				settings.Encrypt = !settings.Encrypt;
				var c = AssetchelBuilder.Build(settings, "development", target, options);
				Assert.That(AssetchelBuilder.ReadBuilds(output).Select(r => r.Id), Is.EqualTo(new[] { b.BuildId, c.BuildId }));
				Assert.That(Names(output), Is.EquivalentTo(a.Union(bFiles).Union(fixedNames).Append("README.md")));

				options.HistoryCount = 0;
				var d = AssetchelBuilder.Build(settings, "development", target, options);
				Assert.That(AssetchelBuilder.ReadBuilds(output).Select(r => r.Id), Is.EqualTo(new[] { d.BuildId }));
				Assert.That(Names(output), Is.EquivalentTo(a.Union(fixedNames).Append("README.md")), "Files of the removed builds are left");
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void RemovingTheCurrentBuildGoesBackToThePreviousOne()
		{
			const string work = "Temp/AssetchelRemoveCurrent";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				var a = AssetchelBuilder.Build(settings, "development", target, options);
				var aFiles = Listed(output);
				var aVersions = Directory.GetFiles(output, "*.version").ToDictionary(Path.GetFileName, File.ReadAllText);
				var aList = File.ReadAllText(Path.Combine(output, FilesListName));
				settings.Encrypt = !settings.Encrypt;
				var b = AssetchelBuilder.Build(settings, "development", target, options);

				Assert.Throws<ArgumentException>(() => AssetchelBuilder.RemoveBuild(output, "no-such-build"));
				AssetchelBuilder.RemoveBuild(output, b.BuildId);

				Assert.That(AssetchelBuilder.ReadBuilds(output).Select(r => r.Id), Is.EqualTo(new[] { a.BuildId }));
				Assert.That(Directory.GetFiles(output, "*.version").ToDictionary(Path.GetFileName, File.ReadAllText), Is.EquivalentTo(aVersions));
				Assert.That(File.ReadAllText(Path.Combine(output, FilesListName)), Is.EqualTo(aList));
				Assert.That(Names(output), Is.EquivalentTo(aFiles.Append(FilesListName).Append(AssetchelBuilder.BuildsFileName)),
					"Files of the removed build are left, or the layout of the removed build is kept");

				var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuilder.RemoveBuild(output, a.BuildId));
				Assert.That(error.Message, Does.Contain("only build"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void RemovingAnOlderBuildKeepsTheCurrentOne()
		{
			const string work = "Temp/AssetchelRemoveOlder";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				var a = AssetchelBuilder.Build(settings, "development", target, options);
				settings.Encrypt = !settings.Encrypt;
				var b = AssetchelBuilder.Build(settings, "development", target, options);
				settings.Encrypt = !settings.Encrypt;
				var c = AssetchelBuilder.Build(settings, "development", target, options);
				var current = SnapshotWithoutBuilds(output);
				var cFiles = Listed(output);

				// a と c は同じファイルを使うので、a を消しても何も消えない
				AssetchelBuilder.RemoveBuild(output, a.BuildId);
				Assert.That(AssetchelBuilder.ReadBuilds(output).Select(r => r.Id), Is.EqualTo(new[] { b.BuildId, c.BuildId }));
				Assert.That(SnapshotWithoutBuilds(output), Is.EqualTo(current));

				AssetchelBuilder.RemoveBuild(output, b.BuildId);
				Assert.That(Names(output), Is.EquivalentTo(cFiles
					.Append(AssetchelBuilder.LayoutFileName).Append(FilesListName).Append(AssetchelBuilder.BuildsFileName)));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void ExportCopiesOnlyTheCurrentBuild()
		{
			const string work = "Temp/AssetchelExport";
			var output = Path.GetFullPath(work + "/development");
			var destination = Path.GetFullPath(work + "/StreamingAssets");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				AssetchelBuilder.Build(settings, "development", target, options);
				var a = Listed(output);
				Directory.CreateDirectory(destination);
				File.WriteAllText(Path.Combine(destination, "other.txt"), "not exported");

				settings.Encrypt = !settings.Encrypt;
				AssetchelBuilder.Build(settings, "development", target, options);
				var b = Listed(output);
				AssetchelBuilder.ExportCurrent(output, destination);
				Assert.That(Listed(destination), Is.EqualTo(b));
				Assert.That(Names(destination), Is.EquivalentTo(b.Append(FilesListName).Append("other.txt")));

				// 前に書き出したもので、今の世代に無いものは消える
				settings.Encrypt = !settings.Encrypt;
				AssetchelBuilder.Build(settings, "development", target, options);
				AssetchelBuilder.ExportCurrent(output, destination);
				Assert.That(Names(destination), Is.EquivalentTo(a.Append(FilesListName).Append("other.txt")));

				Assert.Throws<ArgumentException>(() => AssetchelBuilder.ExportCurrent(output, output + "/"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		static void RequireFileLocks()
		{
			if (Application.platform != RuntimePlatform.WindowsEditor)
			{
				Assert.Ignore("Only Windows refuses to replace or delete a file that another process holds open");
			}
		}

		/// <summary>配信のサーバーなど、ほかのプロセスがファイルを開いている形。</summary>
		static FileStream Hold(string path)
		{
			return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		}

		[Test]
		public void BuildGoesOnWhileUnchangedFilesAreOpen()
		{
			RequireFileLocks();
			const string work = "Temp/AssetchelOpenFiles";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			try
			{
				AssetchelBuilder.Build(m_Settings, "development", target, options);
				var before = SnapshotWithoutBuilds(output);
				using (Hold(Directory.GetFiles(output, "*.bundle")[0]))
				{
					AssetchelBuilder.Build(m_Settings, "development", target, options);
					Assert.That(SnapshotWithoutBuilds(output), Is.EqualTo(before));
					Assert.That(AssetchelBuilder.ReadBuilds(output).Length, Is.EqualTo(2));
				}
			}
			finally
			{
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void BuildRestoresTheOutputWhenAFileCannotBeReplaced()
		{
			RequireFileLocks();
			const string work = "Temp/AssetchelRestore";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				AssetchelBuilder.Build(settings, "development", target, options);
				AssetchelBuilder.Build(settings, "development", target, options);
				var before = Snapshot(output);

				// バンドルの名前が変わり、世代の記録と版のファイルもすべて書き換わる。最後に書き換える版のファイルを開いておく
				settings.Encrypt = !settings.Encrypt;
				var versions = Directory.GetFiles(output, "*.version").OrderBy(path => path, StringComparer.Ordinal).ToArray();
				using (Hold(versions[versions.Length - 1]))
				{
					Assert.That(() => AssetchelBuilder.Build(settings, "development", target, options),
						Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
				}

				Assert.That(Snapshot(output), Is.EqualTo(before), "The previous output was changed");
				Assert.That(AssetchelBuilder.ReadBuilds(output).Length, Is.EqualTo(2), "A failed build was recorded");
				Assert.That(Directory.Exists(BuildingFolder(target)), Is.False, "The partial output was left");

				var result = AssetchelBuilder.Build(settings, "development", target, options);
				Assert.That(result.ChangedFiles, Is.Not.Empty);
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void BuildWaitsForAFileOpenForAMoment()
		{
			RequireFileLocks();
			const string work = "Temp/AssetchelRetry";
			var output = Path.GetFullPath(work + "/development");
			var target = EditorUserBuildSettings.activeBuildTarget;
			var options = new AssetchelBuildOptions { Output = output, HistoryCount = 3 };
			var settings = Object.Instantiate(m_Settings);
			try
			{
				AssetchelBuilder.Build(settings, "development", target, options);
				settings.Encrypt = !settings.Encrypt;
				var stream = Hold(Directory.GetFiles(output, "*.version")[0]);
				// 1 回目の失敗を見てから閉じる
				Application.LogCallback release = (message, _, _) =>
				{
					if (message.StartsWith("Assetchel: retrying", StringComparison.Ordinal))
					{
						stream.Dispose();
					}
				};
				Application.logMessageReceived += release;
				try
				{
					LogAssert.Expect(LogType.Warning, new Regex("^Assetchel: retrying"));
					AssetchelBuilder.Build(settings, "development", target, options);
				}
				finally
				{
					Application.logMessageReceived -= release;
					stream.Dispose();
				}
				Assert.That(AssetchelBuilder.ReadBuilds(output).Length, Is.EqualTo(2));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(work))
				{
					Directory.Delete(work, true);
				}
			}
		}

		[Test]
		public void OutputDropsTrailingSeparators()
		{
			string Resolve(string output) => AssetchelBuilder.ResolveOutput(m_Settings, "development", BuildTarget.StandaloneWindows64,
				new AssetchelBuildOptions { Output = output });
			var expected = Resolve("Temp/AssetchelOutput");
			Assert.That(expected, Does.Not.EndWith("/").And.Not.EndWith("\\"));
			var outputs = new List<string> { "Temp/AssetchelOutput/", "Temp/AssetchelOutput//" };
			if (Path.DirectorySeparatorChar == '\\')
			{
				outputs.Add("Temp\\AssetchelOutput\\");
			}
			foreach (var output in outputs)
			{
				Assert.That(Resolve(output), Is.EqualTo(expected), output);
			}
		}

		[Test]
		public void ClosesOnlyBundlesUnderTheFolder()
		{
			var root = Development(m_Settings);
			var key = FirstKey(root, "base", "Texture2D");
			UseBuilt("base");
			var texture = AssetchelEditor.Load<Texture2D>(key);
			var opened = AssetchelEditor.OpenBundleCount;
			Assert.That(opened, Is.GreaterThan(0));

			// 名前の先頭が同じだけのもの（development-v2 など）は別のフォルダー
			Assert.That(AssetchelEditor.CloseBundlesUnder(root.Substring(0, root.Length - 1)), Is.Zero);
			Assert.That(AssetchelEditor.CloseBundlesUnder(root + "-v2"), Is.Zero);
			Assert.That(AssetchelEditor.OpenBundleCount, Is.EqualTo(opened));

			Assert.That(AssetchelEditor.CloseBundlesUnder(root + Path.DirectorySeparatorChar), Is.EqualTo(opened));
			Assert.That(AssetchelEditor.OpenBundleCount, Is.Zero);
			Assert.That(texture == null, Is.True, "Loaded assets survived closing");
			Assert.That(AssetchelEditor.Load<Texture2D>(key) != null, Is.True, "Cannot open again after closing");
		}

		[Test]
		public void IndexAllowsTheSameKeyInDifferentSets()
		{
			const string root = "Assets/AssetchelSetKeys";
			try
			{
				WriteAsset(root + "/Dev/assetchel_set_key.txt", "dev");
				WriteAsset(root + "/Rel/assetchel_set_key.txt", "rel");
				AssetDatabase.Refresh();
				var settings = TemporarySettings(
					FolderRule(root + "/Dev", AssetchelGrouping.Folder, sets: new[] { "development" }),
					FolderRule(root + "/Rel", AssetchelGrouping.Folder, sets: new[] { "release" }));
				try
				{
					var index = AssetchelEditorIndex.Create(settings, null);
					Assert.That(index.TryGetProject("assetchel_set_key", new Dictionary<string, string>(), out var asset), Is.True);
					Assert.That(asset.Path, Is.EqualTo(root + "/Dev/assetchel_set_key.txt"), "Not the first rule by folder name");
					Assert.That(AssetchelBuildPlan.CreateExplicit(settings, "release").Explicit.Count(a => a.Key == "assetchel_set_key"), Is.EqualTo(1));

					settings.Rules[1].Rule.BuildSets = new[] { "release", "development" };
					var error = Assert.Throws<InvalidOperationException>(() => AssetchelEditorIndex.Create(settings, null));
					Assert.That(error.Message, Does.Contain("Duplicate key").And.Contain("development"));
				}
				finally
				{
					Object.DestroyImmediate(settings);
				}
			}
			finally
			{
				AssetDatabase.DeleteAsset(root);
			}
		}

		[Test]
		public void DrawerShowsAnErrorWhenTheIndexCannotBeBuilt()
		{
			const string root = "Assets/AssetchelBrokenIndex";
			var holder = ScriptableObject.CreateInstance<AssetRefHolder>();
			try
			{
				WriteAsset(root + "/A/assetchel_broken.txt", "a");
				WriteAsset(root + "/B/assetchel_broken.txt", "b");
				AssetDatabase.Refresh();
				var rule = ScriptableObject.CreateInstance<AssetchelPackRule>();
				rule.Rule = new AssetchelPackRuleData { Key = AssetchelKeyMode.FileName };
				AssetDatabase.CreateAsset(rule, root + "/AssetchelPackRule.asset");
				AssetchelEditor.Invalidate();
				Assert.Throws<InvalidOperationException>(() => { _ = AssetchelEditor.Index; }, "Built the index with a duplicate key");

				var property = new SerializedObject(holder).FindProperty(nameof(AssetRefHolder.Text));
				var height = EditorGUI.GetPropertyHeight(property, GUIContent.none, true);
				Assert.That(height, Is.GreaterThan(EditorGUIUtility.singleLineHeight * 1.5f), "No error for an empty reference");
			}
			finally
			{
				Object.DestroyImmediate(holder);
				AssetDatabase.DeleteAsset(root);
				AssetchelEditor.Invalidate();
			}
		}

		[Test]
		public void KeyChecksMatchTheRuntime()
		{
			KeyedItem Entry(string package, string key, params string[] variants) => new KeyedItem(package, key, variants, package + "/" + key, false);
			KeyedItem Raw(string package, string key, params string[] variants) => new KeyedItem(package, key, variants, package + "/raw/" + key, true);
			string Error(params KeyedItem[] items) =>
				Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CheckKeys(items, "development")).Message;

			Assert.DoesNotThrow(() => AssetchelBuildPlan.CheckKeys(new[] { Entry("base", "a", "locale=ja"), Entry("base", "a", "locale=en") }, "development"));
			Assert.DoesNotThrow(() => AssetchelBuildPlan.CheckKeys(new[] { Entry("base", "a"), Raw("base", "a") }, "development"),
				"Entries and raws of a package are looked up separately");
			Assert.That(Error(Raw("base", "r", "locale=ja"), Raw("base", "r", "locale=ja")), Does.Contain("Duplicate key"));
			Assert.That(Error(Entry("base", "a", "locale=ja"), Entry("dlc", "a", "locale=en")), Does.Contain("Key conflicts with another package"));
			Assert.That(Error(Entry("base", "a"), Raw("dlc", "a")), Does.Contain("Key conflicts with another package"));
		}

		[Test]
		public void RawRulesSkipHiddenFilesAndNeedAKey()
		{
			const string folder = "Temp/AssetchelRawRules";
			var settings = TemporarySettings();
			try
			{
				Directory.CreateDirectory(folder + "/sub");
				File.WriteAllText(folder + "/data.bin", "data");
				File.WriteAllText(folder + "/.gitkeep", "");
				File.WriteAllText(folder + "/sub/.DS_Store", "");
				settings.Raws = new[] { new AssetchelRawRule { Folder = folder, Key = AssetchelKeyMode.RelativePath } };
				var packages = AssetchelBuilder.PackageGraph.From(settings);
				Assert.That(AssetchelBuilder.PlanRaws(settings, "development", packages).Select(r => r.Key), Is.EqualTo(new[] { "data" }));

				settings.Raws[0].Key = AssetchelKeyMode.None;
				var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuilder.PlanRaws(settings, "development", packages));
				Assert.That(error.Message, Does.Contain("Raw data needs a key"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
				if (Directory.Exists(folder))
				{
					Directory.Delete(folder, true);
				}
			}
		}

		[Test]
		public void RulesSharingABundleFailThePlan()
		{
			// Asset でまとめた Items/Sword.txt と、Items/Sword フォルダーの規則は、どちらも元のパスが Items/Sword になる
			const string root = "Assets/AssetchelSharedBundle";
			try
			{
				WriteAsset(root + "/Items/Sword.txt", "sword");
				WriteAsset(root + "/Items/Sword/Blade.txt", "blade");
				AssetDatabase.Refresh();
				var settings = TemporarySettings(
					FolderRule(root + "/Items", AssetchelGrouping.Asset),
					FolderRule(root + "/Items/Sword", AssetchelGrouping.Folder, "dlc"));
				try
				{
					var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CreateExplicit(settings, "development"));
					Assert.That(error.Message, Does.Contain("Bundle name conflict").And.Contain(root + "/Items/Sword"));
				}
				finally
				{
					Object.DestroyImmediate(settings);
				}
			}
			finally
			{
				AssetDatabase.DeleteAsset(root);
			}
		}

		[Test]
		public void SpriteReferencesListTexturesWithSprites()
		{
			const string root = "Assets/AssetchelSprites";
			try
			{
				Directory.CreateDirectory(root);
				var source = new Texture2D(4, 4);
				try
				{
					var png = source.EncodeToPNG();
					File.WriteAllBytes(root + "/assetchel_sprite.png", png);
					File.WriteAllBytes(root + "/assetchel_plain.png", png);
				}
				finally
				{
					Object.DestroyImmediate(source);
				}
				AssetDatabase.Refresh();
				var sprite = (TextureImporter)AssetImporter.GetAtPath(root + "/assetchel_sprite.png");
				sprite.textureType = TextureImporterType.Sprite;
				sprite.spriteImportMode = SpriteImportMode.Single;
				sprite.SaveAndReimport();
				var plain = (TextureImporter)AssetImporter.GetAtPath(root + "/assetchel_plain.png");
				plain.textureType = TextureImporterType.Default;
				plain.SaveAndReimport();

				var settings = TemporarySettings(FolderRule(root, AssetchelGrouping.Asset));
				try
				{
					var entries = AssetchelEditorIndex.Create(settings, null).Entries;
					string[] Keys(Type type) => AssetRefDrawer.Candidates(entries, type)
						.Select(e => e.Key)
						.Where(k => k.StartsWith("assetchel_", StringComparison.Ordinal))
						.OrderBy(k => k, StringComparer.Ordinal)
						.ToArray();
					Assert.That(Keys(typeof(Sprite)), Is.EqualTo(new[] { "assetchel_sprite" }));
					Assert.That(Keys(typeof(Texture2D)), Is.EqualTo(new[] { "assetchel_plain", "assetchel_sprite" }));
				}
				finally
				{
					Object.DestroyImmediate(settings);
				}

				// 焼いた目録にしか無いものは型名しか分からない
				var built = new[]
				{
					new EditorEntry { Key = "built_texture", Guid = "built", Package = "dlc", Variants = Array.Empty<string>(), TypeName = nameof(Texture2D) },
				};
				Assert.That(AssetRefDrawer.Candidates(built, typeof(Sprite)), Has.Count.EqualTo(1));
				Assert.That(AssetRefDrawer.Candidates(built, typeof(AudioClip)), Is.Empty);
			}
			finally
			{
				AssetDatabase.DeleteAsset(root);
			}
		}

		[Test]
		public void CryptoErrorsNameTheCause()
		{
			var settings = TemporarySettings();
			try
			{
				string Error() => Assert.Throws<InvalidOperationException>(() => AssetchelBuilder.CreateCrypto(settings, "base")).Message;
				settings.Crypto = "No.Such.Crypto";
				Assert.That(Error(), Does.Contain("Crypto type not found"));
				settings.Crypto = typeof(AesCtrCrypto).AssemblyQualifiedName;
				Assert.That(Error(), Does.Contain("no parameterless constructor"));
				settings.Crypto = typeof(TestCrypto).AssemblyQualifiedName;
				Assert.That(AssetchelBuilder.CreateCrypto(settings, "base"), Is.InstanceOf<TestCrypto>());
			}
			finally
			{
				Object.DestroyImmediate(settings);
			}
		}
	}
}