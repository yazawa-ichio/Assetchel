using System;
using System.IO;
using System.Linq;
using Assetchel;
using Assetchel.Editor;
using Assetchel.Testing;
using Assetchel.Testing.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Assetchel.Tests
{
	/// <summary>
	/// Resources の規則の計画と検査、一覧、Play モード外の読み込み、インスペクタの警告を通す。
	/// </summary>
	[PrebuildSetup(typeof(AssetchelEditorTests.EnsureFixture))]
	public sealed class AssetchelResourcesEditorTests
	{
		const string TempRoot = "Assets/AssetchelResourcesTemp";

		AssetchelSettings m_Settings;
		IAssetchelEditorHook m_SavedHook;
		Func<ResourceRegistry> m_SavedResources;

		[SetUp]
		public void SetUp()
		{
			m_Settings = AssetchelSettings.Find();
			Assert.That(m_Settings, Is.Not.Null, "AssetchelSettings not found");
			m_SavedHook = AssetLoader.EditorHook;
			m_SavedResources = AssetLoader.EditorResources;
		}

		[TearDown]
		public void TearDown()
		{
			AssetLoader.Shutdown();
			AssetLoader.ResetResources();
			AssetLoader.EditorHook = m_SavedHook;
			AssetLoader.EditorResources = m_SavedResources;
			if (AssetDatabase.IsValidFolder(TempRoot))
			{
				AssetDatabase.DeleteAsset(TempRoot);
			}
		}

		static string JaMessage => AssetchelFixture.BootFolder + "/Resources/ja/boot_message.txt";

		[Test]
		public void PlanKeepsResourcesOutOfBundles()
		{
			var plan = AssetchelBuildPlan.Create(m_Settings, "development");
			var resources = plan.Resources.ToDictionary(a => a.Path, a => a);
			Assert.That(resources[AssetchelFixture.BootFolder + "/Resources/boot_logo.png"].ResourcePath, Is.EqualTo("boot_logo"));
			Assert.That(resources[AssetchelFixture.BootFolder + "/Resources/BootDialog.prefab"].Key, Is.EqualTo("BootDialog"));
			var message = resources[JaMessage];
			Assert.That(message.Key, Is.EqualTo("boot_message"));
			Assert.That(message.ResourcePath, Is.EqualTo("ja/boot_message"));
			Assert.That(message.Variants, Is.EqualTo(new[] { "locale=ja" }));

			var bundled = plan.Bundles.Values.SelectMany(b => b.Assets).Concat(plan.Dependencies.Keys).ToArray();
			Assert.That(bundled.Where(path => path.StartsWith(AssetchelFixture.BootFolder + "/", StringComparison.Ordinal)), Is.Empty,
				"A Resources asset is in a bundle");
			Assert.That(plan.Warnings, Is.Empty);
		}

		[Test]
		public void ResourcesListComesFromTheRules()
		{
			var data = AssetchelResourcesList.Collect(m_Settings);
			Assert.That(data.Format, Is.EqualTo(ResourceListData.CurrentFormat));
			Assert.That(data.Entries.Select(e => e.Key + ":" + e.Path), Is.EqualTo(new[]
			{
				"BootDialog:BootDialog",
				"boot_logo:boot_logo",
				"boot_message:en/boot_message",
				"boot_message:ja/boot_message",
			}));
			Assert.That(data.Entries.Single(e => e.Key == "boot_logo").Type, Is.EqualTo(nameof(Texture2D)));

			// 書いた一覧を実行時の形式で読み直せる
			var registry = new ResourceRegistry(ResourceListData.Parse(JsonUtility.ToJson(data)));
			var variants = new System.Collections.Generic.Dictionary<string, string> { ["locale"] = "en" };
			Assert.That(registry.TryResolve("boot_message", variants, out var entry), Is.True);
			Assert.That(entry.Path, Is.EqualTo("en/boot_message"));
		}

		[Test]
		public void InvalidResourcesRulesFailThePlan()
		{
			WriteAsset(TempRoot + "/Boot/Resources/temp_note.txt", "note");
			WriteAsset(TempRoot + "/Loose/temp_loose.txt", "loose");
			AssetDatabase.Refresh();

			string Fail(string folder, Action<AssetchelPackRuleData> change)
			{
				var settings = Settings(ResourcesRule(TempRoot + "/" + folder, change));
				try
				{
					return Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CreateExplicit(settings, null)).Message;
				}
				finally
				{
					Object.DestroyImmediate(settings);
				}
			}

			Assert.That(Fail("Boot", rule => rule.Grouping = AssetchelGrouping.Asset), Does.Contain("Grouping must be Folder"));
			Assert.That(Fail("Boot", rule => rule.BuildSets = new[] { "development" }), Does.Contain("BuildSets must be empty"));
			Assert.That(Fail("Boot", rule => rule.Package = "dlc"), Does.Contain("Package must be base"));
			Assert.That(Fail("Boot", rule => rule.Encryption = AssetchelEncryption.On), Does.Contain("Encryption must be Default"));
			Assert.That(Fail("Boot", rule => rule.Key = AssetchelKeyMode.None), Does.Contain("Key must not be None"));
			Assert.That(Fail("Loose", _ => { }), Does.Contain("Not in a Resources folder"));
		}

		[Test]
		public void ResourcesKeysCannotOverlapOtherKeys()
		{
			WriteAsset(TempRoot + "/Boot/Resources/temp_same.txt", "resources");
			WriteAsset(TempRoot + "/Bundled/temp_same.txt", "bundle");
			AssetDatabase.Refresh();
			var settings = Settings(ResourcesRule(TempRoot + "/Boot"), BundleRule(TempRoot + "/Bundled"));
			try
			{
				var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CreateExplicit(settings, null));
				Assert.That(error.Message, Does.Contain("Key conflicts with another package: temp_same"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
			}
		}

		[Test]
		public void ResourcesPathsOfTheSameTypeMustBeUnique()
		{
			WriteAsset(TempRoot + "/Boot/Resources/temp_twin.txt", "keyed");
			WriteAsset(TempRoot + "/Other/Resources/temp_twin.txt", "not keyed");
			AssetDatabase.Refresh();
			var settings = Settings(ResourcesRule(TempRoot + "/Boot"));
			try
			{
				var error = Assert.Throws<InvalidOperationException>(() => AssetchelBuildPlan.CreateExplicit(settings, null));
				Assert.That(error.Message, Does.Contain("Resources path conflict"));
			}
			finally
			{
				Object.DestroyImmediate(settings);
			}
		}

		[Test]
		public void CopiesInThePlayerAndBundlesAreWarned()
		{
			// バンドルから Resources の中への依存と、Resources からバンドルのアセットへの依存
			WriteBytes(TempRoot + "/Shared/Resources/temp_shared.png", Png(Color.red));
			WriteBytes(TempRoot + "/Bundled/temp_bundled.png", Png(Color.green));
			AssetDatabase.Refresh();
			CreateMaterial(TempRoot + "/Bundled/temp_uses_shared.mat", TempRoot + "/Shared/Resources/temp_shared.png");
			CreateMaterial(TempRoot + "/Boot/Resources/temp_uses_bundled.mat", TempRoot + "/Bundled/temp_bundled.png");
			var settings = Settings(ResourcesRule(TempRoot + "/Boot"), BundleRule(TempRoot + "/Bundled"));
			try
			{
				var plan = AssetchelBuildPlan.Create(settings, "development");
				Assert.That(plan.Warnings.Any(w => w.StartsWith(TempRoot + "/Shared/Resources/temp_shared.png is in a Resources folder", StringComparison.Ordinal)),
					Is.True, string.Join("\n", plan.Warnings));
				Assert.That(plan.Warnings.Any(w => w.StartsWith(TempRoot + "/Bundled/temp_bundled.png is used by the Resources asset", StringComparison.Ordinal)),
					Is.True, string.Join("\n", plan.Warnings));
			}
			finally
			{
				Object.DestroyImmediate(settings);
			}
		}

		[Test]
		public void LoadsResourcesOutsidePlayMode()
		{
			AssetLoader.SetVariant("locale", "ja");
			AssetLoader.InitializeResources();
			var scope = new AssetScope();
			var task = AssetLoader.LoadAsync<TextAsset>("boot_message", scope);
			Assert.That(task.IsCompletedSuccessfully, Is.True, "Not completed synchronously outside Play mode");
			Assert.That(task.Result.text, Is.EqualTo("起動できませんでした"));
			Assert.That(AssetLoader.LoadResource<Texture2D>("boot_logo", scope), Is.Not.Null);

			// 終了しても読み分けと Resources は残る
			AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = Development(m_Settings), Crypto = new TestCrypto() });
			AssetLoader.Shutdown();
			Assert.That(AssetLoader.LoadResource<TextAsset>("boot_message", scope).text, Is.EqualTo("起動できませんでした"));
			scope.Dispose();
		}

		[Test]
		public void CatalogKeysCannotUseResourcesKeys()
		{
			AssetLoader.EditorResources = () => new ResourceRegistry(new ResourceListData
			{
				Format = ResourceListData.CurrentFormat,
				Entries = new[] { new ResourceEntryData { Key = "checker", Path = "checker" } },
			});
			var error = Assert.Throws<InvalidOperationException>(() =>
				AssetLoader.Initialize(new AssetchelSetup { BuiltinRoot = Development(m_Settings), Crypto = new TestCrypto() }));
			Assert.That(error.Message, Does.Contain("Key conflicts with a Resources key: checker"));
		}

		[Test]
		public void StaleResourcesListFailsWithItsOwnError()
		{
			AssetLoader.EditorResources = () => new ResourceRegistry(new ResourceListData
			{
				Format = ResourceListData.CurrentFormat,
				Entries = new[] { new ResourceEntryData { Key = "gone", Path = "assetchel_no_such_resource" } },
			});
			AssetLoader.InitializeResources();
			AssetchelError reported = null;
			void OnError(AssetchelError error) => reported = error;
			AssetLoader.Error += OnError;
			try
			{
				var scope = new AssetScope();
				var task = AssetLoader.LoadAsync<TextAsset>("gone", scope);
				Assert.That(task.IsFaulted, Is.True);
				Assert.Throws<AssetchelResourceMissingException>(() => task.GetAwaiter().GetResult());
				Assert.That(reported?.Kind, Is.EqualTo(AssetchelErrorKind.LoadAsset));
				scope.Dispose();
			}
			finally
			{
				AssetLoader.Error -= OnError;
			}
		}

		[Test]
		public void DrawerWarnsWhenAResourcesFieldPointsToABundle()
		{
			var holder = ScriptableObject.CreateInstance<AssetRefHolder>();
			try
			{
				var serialized = new SerializedObject(holder);
				var property = serialized.FindProperty(nameof(AssetRefHolder.BootText));
				var line = EditorGUIUtility.singleLineHeight;

				float HeightFor(string key, string guid)
				{
					property.FindPropertyRelative("m_Key").stringValue = key;
					property.FindPropertyRelative("m_EditorGuid").stringValue = guid;
					serialized.ApplyModifiedPropertiesWithoutUndo();
					return EditorGUI.GetPropertyHeight(property, GUIContent.none, true);
				}

				var greeting = AssetchelFixture.LocalizedFolder + "/ja/greeting.txt";
				Assert.That(HeightFor("boot_message", AssetDatabase.AssetPathToGUID(JaMessage)), Is.EqualTo(line).Within(0.5f), "Warned for a Resources entry");
				Assert.That(HeightFor("greeting", AssetDatabase.AssetPathToGUID(greeting)), Is.GreaterThan(line * 1.5f), "No warning for a bundle entry");
				Assert.That(HeightFor("greeting", ""), Is.GreaterThan(line * 1.5f), "No warning for a bundle key");
			}
			finally
			{
				Object.DestroyImmediate(holder);
			}
		}

		static string Development(AssetchelSettings settings)
		{
			var root = AssetchelBuilder.OutputFor(settings, "development", BuildTarget.StandaloneWindows64);
			if (!File.Exists(Path.Combine(root, "base.version")))
			{
				Assert.Fail("Built output not found: " + root);
			}
			return root;
		}

		/// <summary>規則アセットはプロジェクト全体から集まるので、素材のあいさつ（ja / en）が重ならないよう読み分けを合わせる。</summary>
		static AssetchelSettings Settings(params AssetchelFolderRule[] rules)
		{
			var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
			settings.Variants = new[]
			{
				new AssetchelVariant { Name = "locale", Values = new[] { "ja", "en" }, Detection = AssetchelVariantDetection.FolderName },
			};
			settings.Rules = rules;
			return settings;
		}

		static AssetchelFolderRule ResourcesRule(string folder, Action<AssetchelPackRuleData> change = null)
		{
			var rule = new AssetchelPackRuleData { Storage = AssetchelStorage.Resources, Key = AssetchelKeyMode.FileName };
			change?.Invoke(rule);
			return new AssetchelFolderRule { Folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(folder), Rule = rule };
		}

		static AssetchelFolderRule BundleRule(string folder)
		{
			return new AssetchelFolderRule
			{
				Folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(folder),
				Rule = new AssetchelPackRuleData { Key = AssetchelKeyMode.FileName },
			};
		}

		static void WriteAsset(string path, string text)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, text);
		}

		static void WriteBytes(string path, byte[] bytes)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllBytes(path, bytes);
		}

		static byte[] Png(Color color)
		{
			var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
			try
			{
				texture.SetPixels(Enumerable.Repeat(color, 16).ToArray());
				return texture.EncodeToPNG();
			}
			finally
			{
				Object.DestroyImmediate(texture);
			}
		}

		static void CreateMaterial(string path, string texture)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			AssetDatabase.Refresh();
			var material = new Material(Shader.Find("Unlit/Texture"))
			{
				mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(texture),
			};
			AssetDatabase.CreateAsset(material, path);
		}
	}
}