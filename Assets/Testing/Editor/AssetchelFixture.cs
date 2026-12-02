using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Assetchel.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Assetchel.Testing.Editor
{
	/// <summary>
	/// Assetchel のテストに使う素材・設定・規則を作って焼く。
	/// </summary>
	/// <remarks>
	/// 素材（テクスチャ、モデル、音、プレハブ、シーンなど）は全部ここで作り、リポジトリには入れない。
	/// 置き場は <see cref="Root"/> と <see cref="RawFolder"/>。テストの前に <see cref="EnsureDevelopment"/> が呼ばれ、
	/// 無ければ作り、焼いたものが無いか古ければ焼き直す。何度実行しても同じ結果になる。
	/// <para>
	/// 規則は、全体設定に書いたものと、フォルダに置いた規則アセットの両方を使う。パッケージは本体（base）と
	/// DLC 2 つ（dlc_sound / dlc_fx）。読み分けは locale（フォルダ名で見分ける）。
	/// </para>
	/// </remarks>
	public static class AssetchelFixture
	{
		public const string Root = "Assets/Testing/Fixture";
		public const string SettingsPath = Root + "/AssetchelSettings.asset";
		public const string TexturesFolder = Root + "/Textures";
		public const string ModelsFolder = Root + "/Models";
		public const string DataFolder = Root + "/Data";
		public const string AudioFolder = Root + "/Audio";
		public const string SharedFolder = Root + "/Shared";
		public const string VehiclesFolder = Root + "/Prefabs/Vehicles";
		public const string SiegeEnginesFolder = Root + "/Prefabs/SiegeEngines";
		public const string EffectsFolder = Root + "/Prefabs/FX";
		public const string LocalizedFolder = Root + "/Localized";
		public const string ScenesFolder = Root + "/Scenes";
		public const string ScenePath = ScenesFolder + "/AssetchelTest.unity";
		public const string GraphFolder = Root + "/Graph";

		/// <summary>Resources から読む規則を置くフォルダ。中の Resources フォルダに素材を置く。</summary>
		public const string BootFolder = Root + "/Boot";

		/// <summary>生データの置き場（プロジェクト直下からの相対）。</summary>
		public const string RawFolder = "RawContent";

		/// <summary>作るものを変えたら上げる。違えば作り直す。</summary>
		const int Version = 2;

		static string VersionPath => Root + "/fixture.version";

		const int TextureSize = 128;

		/// <summary>素材・設定・規則を作り直す。</summary>
		public static void Create()
		{
			if (Directory.Exists(Root))
			{
				AssetDatabase.DeleteAsset(Root);
			}
			Directory.CreateDirectory(Root);

			CreateTextures();
			CreateModels();
			CreateData();
			CreateAudio();
			CreateRawFiles();
			AssetDatabase.Refresh();

			CreatePrefabs();
			CreateLocalizedTexts();
			CreateScene();
			CreateGraphSamples();
			CreateBootResources();
			CreateSettings();
			AssetDatabase.SaveAssets();
			File.WriteAllText(VersionPath, Version.ToString(CultureInfo.InvariantCulture));
			AssetDatabase.Refresh();
			Debug.Log("Assetchel のテストの素材と設定を作りました: " + Root);
		}

		/// <summary>
		/// 素材が無いか古ければ作り、テスト用の development と development-v2 が無いか、入力（素材・設定・ビルドのコード）より
		/// 古ければ焼き直す。焼けなければ例外。テストの前に呼ぶ。
		/// </summary>
		public static void EnsureDevelopment()
		{
			if (!IsCreated())
			{
				Create();
			}
			WriteProjectRoot();
			var settings = AssetDatabase.LoadAssetAtPath<AssetchelSettings>(SettingsPath)
				?? throw new InvalidOperationException("The test settings are not found: " + SettingsPath);
			var output = AssetchelBuilder.OutputFor(settings, "development", BuildTarget.StandaloneWindows64);
			if (IsFresh(output))
			{
				return;
			}
			Debug.Log("Assetchel のテスト用の出力が無いか古いので焼きます: " + output);
			BuildDevelopment();
			File.WriteAllText(StampPath(output), DateTime.UtcNow.ToString("o"));
			if (!IsFresh(output))
			{
				throw new InvalidOperationException("The test build output was not created: " + output);
			}
		}

		/// <summary>Player で流すテストのために、プロジェクトの場所を Resources に書く。</summary>
		static void WriteProjectRoot()
		{
			var path = $"{Root}/Resources/{TestPaths.ProjectRootResource}.txt";
			var root = Directory.GetParent(Application.dataPath).FullName;
			// 書き直すと素材が新しくなったと見なして焼き直すので、変わったときだけ書く
			if (File.Exists(path) && File.ReadAllText(path) == root)
			{
				return;
			}
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllText(path, root);
			AssetDatabase.ImportAsset(path);
		}

		static bool IsCreated()
		{
			return File.Exists(VersionPath)
				&& File.ReadAllText(VersionPath).Trim() == Version.ToString(CultureInfo.InvariantCulture)
				&& File.Exists(SettingsPath);
		}

		/// <summary>焼き終えた印。BuildDevelopment は最後に素材を書き戻すので、出力の時刻ではなくこれで比べる。</summary>
		static string StampPath(string output) => output + ".fixture";

		static bool IsFresh(string output)
		{
			var stamp = StampPath(output);
			if (!File.Exists(Path.Combine(output, "base.version"))
				|| !File.Exists(Path.Combine(Path.GetDirectoryName(output), "development-v2", "base.version"))
				|| !File.Exists(stamp))
			{
				return false;
			}
			var inputs = new List<string>(Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
			{
				"Packages/jp.yazawa-ichio.assetchel/Runtime/Catalog.cs",
				"Assets/Testing/Editor/AssetchelFixture.cs",
			};
			inputs.AddRange(Directory.GetFiles("Packages/jp.yazawa-ichio.assetchel/Editor", "*.cs", SearchOption.AllDirectories));
			var newest = inputs.Where(File.Exists).Max(File.GetLastWriteTimeUtc);
			return newest <= File.GetLastWriteTimeUtc(stamp);
		}

		/// <summary>
		/// development を焼く。同じ出力先へ v2（英語のあいさつだけを変える）→ v1 の順に焼く。v2 は更新のテスト用に
		/// development-v2 へ書き出してから世代ごと消すので、development には v1 のファイルだけが残る。
		/// </summary>
		public static void BuildDevelopment()
		{
			var settings = AssetchelSettings.Find();
			var output = AssetchelBuilder.OutputFor(settings, "development", EditorUserBuildSettings.activeBuildTarget);
			if (Directory.Exists(output))
			{
				Directory.Delete(output, true);
			}
			var english = LocalizedFolder + "/en/greeting.txt";
			AssetchelBuildResult v2;
			try
			{
				WriteText(english, "Hello v2");
				AssetDatabase.Refresh();
				v2 = AssetchelBuilder.Build("development");
				var v2Path = Path.Combine(Path.GetDirectoryName(output), "development-v2");
				if (Directory.Exists(v2Path))
				{
					Directory.Delete(v2Path, true);
				}
				AssetchelBuilder.ExportCurrent(output, v2Path);
			}
			finally
			{
				WriteText(english, "Hello");
				AssetDatabase.Refresh();
			}
			var v1 = AssetchelBuilder.Build("development");
			Debug.Log("Changed files from v2 to v1: " + string.Join(", ", v1.ChangedFiles));
			AssetchelBuilder.RemoveBuild(output, v2.BuildId);
			Debug.Log("Built development (v1) and development-v2: " + output);
		}

		// ---- 素材 ----

		static void CreateTextures()
		{
			WriteBytes(TexturesFolder + "/checker.png", Png((x, y) => ((x / 16 + y / 16) & 1) == 0 ? Color.white : Color.black));
			WriteBytes(TexturesFolder + "/gradient.png", Png((x, y) => new Color(x / (float)TextureSize, y / (float)TextureSize, 0.5f)));
			var random = new System.Random(1);
			WriteBytes(TexturesFolder + "/noise.png", Png((x, y) =>
			{
				var value = (float)random.NextDouble();
				return new Color(value, value, value);
			}));
			WriteBytes(SharedFolder + "/paint.png", Png((x, y) => new Color(0.8f, 0.3f, 0.2f)));
		}

		static byte[] Png(Func<int, int, Color> color)
		{
			var texture = new Texture2D(TextureSize, TextureSize, TextureFormat.RGBA32, false);
			try
			{
				var pixels = new Color[TextureSize * TextureSize];
				for (var y = 0; y < TextureSize; y++)
				{
					for (var x = 0; x < TextureSize; x++)
					{
						pixels[y * TextureSize + x] = color(x, y);
					}
				}
				texture.SetPixels(pixels);
				return texture.EncodeToPNG();
			}
			finally
			{
				Object.DestroyImmediate(texture);
			}
		}

		static void CreateModels()
		{
			WriteText(ModelsFolder + "/cube.obj", CubeObj());
			WriteText(ModelsFolder + "/sphere.obj", SphereObj(24, 16));
		}

		static string CubeObj()
		{
			var text = new StringBuilder("o cube\n");
			foreach (var (x, y, z) in new[] { (-1, -1, -1), (1, -1, -1), (1, 1, -1), (-1, 1, -1), (-1, -1, 1), (1, -1, 1), (1, 1, 1), (-1, 1, 1) })
			{
				text.Append($"v {x * 0.5f:0.0###} {y * 0.5f:0.0###} {z * 0.5f:0.0###}\n");
			}
			foreach (var face in new[] { "1 4 3 2", "5 6 7 8", "1 2 6 5", "4 8 7 3", "1 5 8 4", "2 3 7 6" })
			{
				text.Append("f ").Append(face).Append('\n');
			}
			return text.ToString();
		}

		static string SphereObj(int segments, int rings)
		{
			var text = new StringBuilder("o sphere\n");
			for (var ring = 0; ring <= rings; ring++)
			{
				var theta = Math.PI * ring / rings;
				for (var segment = 0; segment <= segments; segment++)
				{
					var phi = 2 * Math.PI * segment / segments;
					var x = Math.Sin(theta) * Math.Cos(phi) * 0.5;
					var y = Math.Cos(theta) * 0.5;
					var z = Math.Sin(theta) * Math.Sin(phi) * 0.5;
					text.Append(string.Format(CultureInfo.InvariantCulture, "v {0:0.######} {1:0.######} {2:0.######}\n", x, y, z));
					text.Append(string.Format(CultureInfo.InvariantCulture, "vt {0:0.######} {1:0.######}\n",
						segment / (double)segments, 1 - ring / (double)rings));
				}
			}
			var row = segments + 1;
			for (var ring = 0; ring < rings; ring++)
			{
				for (var segment = 0; segment < segments; segment++)
				{
					var a = ring * row + segment + 1;
					var b = a + row;
					text.Append($"f {a}/{a} {b}/{b} {b + 1}/{b + 1} {a + 1}/{a + 1}\n");
				}
			}
			return text.ToString();
		}

		static void CreateData()
		{
			WriteText(DataFolder + "/sample.json", "{\"name\":\"sample\",\"values\":[1,2,3]}");
			// 規則の正規表現（.json だけ）で外れるもの
			WriteText(DataFolder + "/sample.csv", "name,value\nsample,1\n");
		}

		static void CreateAudio()
		{
			WriteBytes(AudioFolder + "/tone_440_1s.wav", Wav(440, 1, 22050));
		}

		/// <summary>正弦波の WAV（16 bit、モノラル）。</summary>
		static byte[] Wav(double frequency, double seconds, int sampleRate)
		{
			var samples = (int)(sampleRate * seconds);
			using var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream);
			writer.Write(Encoding.ASCII.GetBytes("RIFF"));
			writer.Write(36 + samples * 2);
			writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
			writer.Write(16);
			writer.Write((short)1);
			writer.Write((short)1);
			writer.Write(sampleRate);
			writer.Write(sampleRate * 2);
			writer.Write((short)2);
			writer.Write((short)16);
			writer.Write(Encoding.ASCII.GetBytes("data"));
			writer.Write(samples * 2);
			for (var i = 0; i < samples; i++)
			{
				writer.Write((short)(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * short.MaxValue * 0.5));
			}
			writer.Flush();
			return stream.ToArray();
		}

		/// <summary>生データ。中身は問わないので、決まった乱数の列と、素材の写しを置く。</summary>
		static void CreateRawFiles()
		{
			WriteBytes(RawFolder + "/rings.png", File.ReadAllBytes(TexturesFolder + "/checker.png"));
			WriteText(RawFolder + "/sphere.obj", SphereObj(64, 48));
			var clip = new byte[48 * 1024];
			new System.Random(2).NextBytes(clip);
			WriteBytes(RawFolder + "/clip.bin", clip);
		}

		/// <summary>
		/// プレハブ。共有の素材（マテリアル・シェーダー・テクスチャ）は規則の外に置き、自動のバンドルとシェーダーのバンドルに入れる。
		/// DLC（dlc_fx）のプレハブも同じ素材を使い、本体に依存させる。
		/// </summary>
		static void CreatePrefabs()
		{
			WriteText(SharedFolder + "/TestUnlit.shader", UnlitShader);
			AssetDatabase.Refresh();
			var material = new Material(AssetDatabase.LoadAssetAtPath<Shader>(SharedFolder + "/TestUnlit.shader"))
			{
				mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(SharedFolder + "/paint.png"),
			};
			AssetDatabase.CreateAsset(material, SharedFolder + "/Paint.mat");

			var cube = MeshIn(ModelsFolder + "/cube.obj");
			var sphere = MeshIn(ModelsFolder + "/sphere.obj");
			Directory.CreateDirectory(VehiclesFolder);
			Directory.CreateDirectory(SiegeEnginesFolder);
			Directory.CreateDirectory(EffectsFolder);
			SavePrefab(VehiclesFolder + "/Cart.prefab", material, cube, sphere);
			SavePrefab(VehiclesFolder + "/Wagon.prefab", material, cube, cube, sphere);
			SavePrefab(SiegeEnginesFolder + "/Catapult.prefab", material, cube, sphere);
			SavePrefab(SiegeEnginesFolder + "/Ballista.prefab", material, cube);
			SavePrefab(EffectsFolder + "/Spark.prefab", material, sphere);
		}

		const string UnlitShader = @"Shader ""Assetchel/Test Unlit""
{
	Properties
	{
		_MainTex (""Texture"", 2D) = ""white"" {}
	}
	SubShader
	{
		Pass
		{
			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#include ""UnityCG.cginc""

			sampler2D _MainTex;

			struct v2f
			{
				float4 position : SV_POSITION;
				float2 uv : TEXCOORD0;
			};

			v2f vert(appdata_base v)
			{
				v2f o;
				o.position = UnityObjectToClipPos(v.vertex);
				o.uv = v.texcoord.xy;
				return o;
			}

			fixed4 frag(v2f i) : SV_Target
			{
				return tex2D(_MainTex, i.uv);
			}
			ENDCG
		}
	}
}
";

		static Mesh MeshIn(string path)
		{
			return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().FirstOrDefault()
				?? throw new InvalidOperationException("No mesh in the model: " + path);
		}

		static void SavePrefab(string path, Material material, params Mesh[] parts)
		{
			var root = new GameObject(Path.GetFileNameWithoutExtension(path));
			try
			{
				for (var i = 0; i < parts.Length; i++)
				{
					var part = new GameObject("Part" + i);
					part.transform.SetParent(root.transform, false);
					part.transform.localPosition = new Vector3(i, 0, 0);
					part.AddComponent<MeshFilter>().sharedMesh = parts[i];
					part.AddComponent<MeshRenderer>().sharedMaterial = material;
				}
				PrefabUtility.SaveAsPrefabAsset(root, path);
			}
			finally
			{
				Object.DestroyImmediate(root);
			}
		}

		static void CreateLocalizedTexts()
		{
			WriteText(LocalizedFolder + "/ja/greeting.txt", "こんにちは");
			WriteText(LocalizedFolder + "/en/greeting.txt", "Hello");
			AssetDatabase.Refresh();

			// フォルダに置く規則。言語ごとに別のバンドルにする
			var rule = ScriptableObject.CreateInstance<AssetchelPackRule>();
			rule.Rule = new AssetchelPackRuleData
			{
				Grouping = AssetchelGrouping.Subfolder,
				Key = AssetchelKeyMode.FileName,
			};
			AssetDatabase.CreateAsset(rule, LocalizedFolder + "/AssetchelPackRule.asset");
		}

		/// <summary>
		/// Resources から読むもの。起動直後に出す画面を想定して、テクスチャ、プレハブ、言語で読み分けるテキストを置く。
		/// バンドルのアセットには依存させない（依存させると Player とバンドルの両方に入る）。
		/// </summary>
		static void CreateBootResources()
		{
			WriteBytes(BootFolder + "/Resources/boot_logo.png", Png((x, y) => new Color(0.1f, 0.4f, 0.9f)));
			WriteText(BootFolder + "/Resources/ja/boot_message.txt", "起動できませんでした");
			WriteText(BootFolder + "/Resources/en/boot_message.txt", "Failed to start");
			AssetDatabase.Refresh();
			var root = new GameObject("BootDialog");
			try
			{
				new GameObject("Body").transform.SetParent(root.transform, false);
				PrefabUtility.SaveAsPrefabAsset(root, BootFolder + "/Resources/BootDialog.prefab");
			}
			finally
			{
				Object.DestroyImmediate(root);
			}
		}

		static void CreateScene()
		{
			Directory.CreateDirectory(ScenesFolder);
			var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(VehiclesFolder + "/Cart.prefab");
			// 保存していないシーンがあると足して作れないので、入れ替えて作り、終わったら元に戻すか空のシーンにする。
			// 作ったシーンを開いたままにすると、シーンを読むテストが中身を取り違える
			var setup = EditorSceneManager.GetSceneManagerSetup().Where(s => !string.IsNullOrEmpty(s.path)).ToArray();
			var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
			try
			{
				PrefabUtility.InstantiatePrefab(prefab, scene);
				new GameObject("AssetchelSceneMarker");
				if (!EditorSceneManager.SaveScene(scene, ScenePath))
				{
					throw new InvalidOperationException("Cannot save the scene: " + ScenePath);
				}
			}
			finally
			{
				if (setup.Length > 0)
				{
					EditorSceneManager.RestoreSceneManagerSetup(setup);
				}
				else
				{
					EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
				}
			}
		}

		/// <summary>AssetGraph のテスト用。a → b → a と循環し、b はキーであいさつを指す。</summary>
		static void CreateGraphSamples()
		{
			Directory.CreateDirectory(GraphFolder);
			AssetDatabase.Refresh();
			var a = ScriptableObject.CreateInstance<GraphSample>();
			var b = ScriptableObject.CreateInstance<GraphSample>();
			AssetDatabase.CreateAsset(a, GraphFolder + "/graph_a.asset");
			AssetDatabase.CreateAsset(b, GraphFolder + "/graph_b.asset");
			a.Next = new[] { new AssetRef<GraphSample>("graph_b", GuidOf(b)) };
			a.TextKeys = Array.Empty<string>();
			b.Next = new[] { new AssetRef<GraphSample>("graph_a", GuidOf(a)) };
			b.TextKeys = new[] { "greeting" };
			EditorUtility.SetDirty(a);
			EditorUtility.SetDirty(b);
		}

		static string GuidOf(Object asset)
		{
			return AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset));
		}

		static void CreateSettings()
		{
			var settings = ScriptableObject.CreateInstance<AssetchelSettings>();
			AssetDatabase.CreateAsset(settings, SettingsPath);
			// テストが出力を読みに行くので、既定の Library の下ではなくプロジェクト直下に置く
			settings.OutputRoot = "AssetchelBuild";
			settings.BuildSets = new[] { "development", "release", "demo" };
			settings.Variants = new[]
			{
				new AssetchelVariant { Name = "locale", Values = new[] { "ja", "en" }, Detection = AssetchelVariantDetection.FolderName },
			};
			settings.AutoBundle = AssetchelAutoBundle.Individual;
			settings.ShaderBundle = true;
			settings.BuiltinShaders = true;
			settings.Encrypt = false;
			settings.Crypto = typeof(TestCrypto).AssemblyQualifiedName;
			settings.Packages = new[]
			{
				new AssetchelPackageDefinition { Name = "base" },
				new AssetchelPackageDefinition { Name = "dlc_sound", DependsOn = new[] { "base" } },
				new AssetchelPackageDefinition { Name = "dlc_fx", DependsOn = new[] { "base" } },
			};
			settings.Raws = new[]
			{
				new AssetchelRawRule { Folder = RawFolder, Key = AssetchelKeyMode.FileName, Encryption = AssetchelEncryption.On },
			};
			settings.Rules = new[]
			{
				Rule(TexturesFolder, AssetchelGrouping.Asset, AssetchelKeyMode.FileName, encryption: AssetchelEncryption.On),
				Rule(ModelsFolder, AssetchelGrouping.Folder, AssetchelKeyMode.FileName),
				Rule(DataFolder, AssetchelGrouping.Folder, AssetchelKeyMode.FileName,
					patterns: new[] { @"\.json$" }, sets: new[] { "development" }),
				Rule(AudioFolder, AssetchelGrouping.Folder, AssetchelKeyMode.FileName,
					patterns: new[] { @"\.wav$" }, package: "dlc_sound"),
				Rule(VehiclesFolder, AssetchelGrouping.Asset, AssetchelKeyMode.RelativePath),
				Rule(SiegeEnginesFolder, AssetchelGrouping.Folder, AssetchelKeyMode.RelativePath),
				Rule(EffectsFolder, AssetchelGrouping.Asset, AssetchelKeyMode.RelativePath, package: "dlc_fx"),
				Rule(ScenesFolder, AssetchelGrouping.Asset, AssetchelKeyMode.FileName),
				Rule(GraphFolder, AssetchelGrouping.Asset, AssetchelKeyMode.FileName),
				Rule(BootFolder, AssetchelGrouping.Folder, AssetchelKeyMode.FileName, storage: AssetchelStorage.Resources),
			};
			EditorUtility.SetDirty(settings);
		}

		static AssetchelFolderRule Rule(
			string folder,
			AssetchelGrouping grouping,
			AssetchelKeyMode key,
			string[] patterns = null,
			string[] sets = null,
			string package = "base",
			AssetchelEncryption encryption = AssetchelEncryption.Default,
			AssetchelStorage storage = AssetchelStorage.Bundle)
		{
			var asset = AssetDatabase.LoadAssetAtPath<DefaultAsset>(folder)
				?? throw new InvalidOperationException("No folder: " + folder);
			return new AssetchelFolderRule
			{
				Folder = asset,
				Rule = new AssetchelPackRuleData
				{
					Grouping = grouping,
					Key = key,
					Patterns = patterns ?? Array.Empty<string>(),
					BuildSets = sets ?? Array.Empty<string>(),
					Package = package,
					Encryption = encryption,
					Storage = storage,
				},
			};
		}

		static void WriteText(string path, string text)
		{
			WriteBytes(path, new UTF8Encoding(false).GetBytes(text));
		}

		static void WriteBytes(string path, byte[] bytes)
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
			{
				File.WriteAllBytes(path, bytes);
			}
		}
	}
}